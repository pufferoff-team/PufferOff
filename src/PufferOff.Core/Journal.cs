using System.Text.Json;
using System.Text.Json.Serialization;

namespace PufferOff.Core;

public enum EntryState { Pending, Applied, NotApplied, Undone }

/// <summary>What one change replaced. Written to disk before the change is sent.</summary>
public sealed class JournalEntry
{
    public string ItemId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
    public string Value { get; set; } = "";
    public bool Reversible { get; set; } = true;
    public EntryState State { get; set; }
    public string Message { get; set; } = "";
    /// <summary>Values the driver needs to put things back.</summary>
    public Dictionary<string, string?> Before { get; set; } = [];
    [JsonIgnore] public Action? Save { get; set; }
    /// <summary>Drivers call this once Before is filled in and before they touch the TV.</summary>
    public void Commit() => Save?.Invoke();
}

public sealed class Run
{
    public string DeviceKey { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public Platform Platform { get; set; }
    public DateTime Started { get; set; }
    public List<JournalEntry> Entries { get; set; } = [];
    [JsonIgnore] public string Path { get; set; } = "";
    [JsonIgnore] public int Undoable => Entries.Count(e => e.Reversible && e.State is EntryState.Applied or EntryState.Pending && e.Reversible);
    public override string ToString() => $"{Started:yyyy-MM-dd HH:mm}  {Undoable} of {Entries.Count} can be undone";
}

public sealed class Journal(string root)
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static string DefaultRoot => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PufferOff", "undo");

    string Dir(string key) => System.IO.Path.Combine(root, string.Concat(key.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_')));

    public Run Start(DeviceInfo d)
    {
        var dir = Dir(d.Key);
        Directory.CreateDirectory(dir);
        var now = DateTime.Now;
        var path = System.IO.Path.Combine(dir, now.ToString("yyyyMMdd-HHmmss-fff") + ".json");
        return new Run { DeviceKey = d.Key, DeviceName = d.Name, Platform = d.Platform, Started = now, Path = path };
    }

    public JournalEntry Add(Run run, ChangeItem item)
    {
        var e = new JournalEntry { ItemId = item.Id, Kind = item.Kind, Label = item.Label, Value = item.Value, Reversible = item.Reversible };
        e.Save = () => Save(run);
        run.Entries.Add(e);
        return e;
    }

    public void Save(Run run)
    {
        var tmp = run.Path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create))
        {
            JsonSerializer.Serialize(fs, run, Json);
            fs.Flush(true);
        }
        File.Move(tmp, run.Path, true);
    }

    public List<Run> For(string deviceKey)
    {
        var list = new List<Run>();
        var dir = Dir(deviceKey);
        if (!Directory.Exists(dir)) return list;
        foreach (var f in Directory.GetFiles(dir, "*.json").OrderDescending())
        {
            Run? r;
            try { r = JsonSerializer.Deserialize<Run>(File.ReadAllText(f), Json); }
            catch (JsonException) { continue; }
            if (r is null || r.DeviceKey != deviceKey) continue;
            r.Path = f;
            foreach (var e in r.Entries) e.Save = () => Save(r);
            list.Add(r);
        }
        return list;
    }
}
