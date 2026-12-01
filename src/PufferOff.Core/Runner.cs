namespace PufferOff.Core;

public sealed record RunLine(ChangeItem Item, ItemResult Result);

/// <summary>Runs ticked items one by one with a write-ahead undo record.</summary>
public static class Runner
{
    public static async Task<List<RunLine>> ApplyAsync(IDriver driver, IReadOnlyList<ChangeItem> items, PlanOptions options,
        Journal journal, IUi ui, IProgress<(int Done, int Total, string Label)>? progress, CancellationToken ct)
    {
        Validate(items);
        var run = journal.Start(driver.Device);
        var lines = new List<RunLine>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            progress?.Report((i, items.Count, item.Label));
            if (ct.IsCancellationRequested) { lines.Add(new(item, new(Outcome.Skipped, "Stopped by you"))); continue; }
            if (!item.Available) { lines.Add(new(item, new(Outcome.Skipped, item.WhyNot ?? "Not available"))); continue; }
            if (item.Guided) { lines.Add(new(item, new(Outcome.NeedsUser, item.Technical))); continue; }
            if (item.AlreadyDone) { lines.Add(new(item, new(Outcome.AlreadyDone, "Nothing to change"))); continue; }

            var entry = journal.Add(run, item);
            ItemResult r;
            try { r = await driver.ApplyAsync(item, entry, options, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The command may have reached the TV, so the entry stays Pending and undo will cover it.
                r = new(Outcome.Unverified, "Stopped while this change was being sent");
            }
            catch (TvLostException ex)
            {
                entry.Message = ex.Message;
                entry.Commit();
                lines.Add(new(item, new(Outcome.Failed, ex.Message)));
                ui.Log($"Connection lost: {ex.Message}. The remaining items were not touched.");
                for (var j = i + 1; j < items.Count; j++) lines.Add(new(items[j], new(Outcome.Skipped, "Connection lost")));
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { r = new(Outcome.Failed, ex.Message); }

            if (r.Outcome != Outcome.Unverified || !ct.IsCancellationRequested)
                entry.State = r.Outcome switch
                {
                    Outcome.Done or Outcome.Unverified => EntryState.Applied,
                    // A failure after the command went out may still have changed the TV.
                    Outcome.Failed => entry.Before.Count > 0 ? EntryState.Pending : EntryState.NotApplied,
                    _ => EntryState.NotApplied,
                };
            entry.Message = r.Message;
            entry.Commit();
            lines.Add(new(item, r));
            ui.Log($"{Names.Of(r.Outcome)}: {item.Label}{(r.Message.Length > 0 ? " - " + r.Message : "")}");
        }

        var done = lines.Where(l => l.Result.Outcome == Outcome.Done).Select(l => l.Item).ToList();
        if (done.Count > 0 && !ct.IsCancellationRequested)
        {
            try
            {
                var bad = (await driver.VerifyAsync(done, ct)).ToHashSet();
                for (var i = 0; i < lines.Count; i++)
                    if (bad.Contains(lines[i].Item.Id) && lines[i].Result.Outcome == Outcome.Done)
                    {
                        lines[i] = lines[i] with { Result = new(Outcome.Failed, "The TV accepted it, but reading back shows it did not stick") };
                        ui.Log($"Did not stick: {lines[i].Item.Label}");
                    }
            }
            catch (Exception ex) when (ex is TvException or IOException) { ui.Log("Could not read the TV back: " + ex.Message); }
        }
        progress?.Report((items.Count, items.Count, ""));
        return lines;
    }

    public static async Task<List<(JournalEntry Entry, ItemResult Result)>> UndoAsync(IDriver driver, IEnumerable<JournalEntry> entries, IUi ui, CancellationToken ct)
    {
        var results = new List<(JournalEntry, ItemResult)>();
        foreach (var e in entries.Reverse())
        {
            ct.ThrowIfCancellationRequested();
            if (e.State is not (EntryState.Applied or EntryState.Pending)) continue;
            ItemResult r;
            if (!e.Reversible) r = new(Outcome.Skipped, "Cannot be undone from the PC");
            else
            {
                try { r = await driver.UndoAsync(e, ct); }
                catch (TvLostException ex) { results.Add((e, new(Outcome.Failed, ex.Message))); ui.Log("Connection lost: " + ex.Message); break; }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { r = new(Outcome.Failed, ex.Message); }
            }
            if (r.Outcome is Outcome.Done or Outcome.AlreadyDone) { e.State = EntryState.Undone; e.Commit(); }
            results.Add((e, r));
            ui.Log($"Undo {Names.Of(r.Outcome).ToLowerInvariant()}: {e.Label}{(r.Message.Length > 0 ? " - " + r.Message : "")}");
        }
        return results;
    }

    static void Validate(IReadOnlyList<ChangeItem> items)
    {
        var clash = items.Where(i => i.Group != null).GroupBy(i => i.Group).FirstOrDefault(g => g.Count() > 1);
        if (clash != null) throw new TvException($"Pick only one of: {string.Join(", ", clash.Select(c => c.Label))}");
    }
}

public enum Preset { PrivacyOnly, PrivacyAndNetwork, Recommended, Nothing }

public static class Presets
{
    public static bool Ticks(Preset p, ChangeItem i)
    {
        if (!i.Available || i.AlreadyDone || i.OptInOnly || i.Risk != Risk.Safe || !i.Reversible) return false;
        var privacy = i.Category is Category.Ads or Category.Acr or Category.Telemetry;
        return p switch
        {
            Preset.PrivacyOnly => privacy,
            Preset.PrivacyAndNetwork => privacy || i.Category == Category.Network,
            Preset.Recommended => privacy || i.Category is Category.Network or Category.Preload,
            _ => false,
        };
    }
}

public static class BlocklistExport
{
    public static string Write(Catalog c, string vendor, string format, bool includeUpdates)
    {
        var hosts = c.BlockHosts(vendor, k => includeUpdates || k != "updates").ToList();
        var keep = c.Hosts.Where(h => h.Vendor == vendor && h.Category == "keep").Select(h => h.Host).ToList();
        var lines = format switch
        {
            "adguard" => hosts.Select(h => $"||{h}^").Concat(keep.Select(h => $"@@|{h}^")).Prepend("! PufferOff blocklist: " + vendor),
            "pihole" => hosts.Prepend("# PufferOff blocklist: " + vendor),
            _ => hosts.Select(h => "0.0.0.0 " + h).Prepend("# PufferOff blocklist: " + vendor),
        };
        return string.Join("\n", lines) + "\n";
    }
}
