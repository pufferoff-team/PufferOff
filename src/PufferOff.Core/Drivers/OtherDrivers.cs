using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PufferOff.Core.Transport;

namespace PufferOff.Core.Drivers;

/// <summary>Pairing keys per TV, encrypted for this Windows user.</summary>
public sealed class SavedTvs(string file)
{
    readonly Dictionary<string, string> _d = Load(file);

    public static string DefaultFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PufferOff", "paired.dat");

    static Dictionary<string, string> Load(string file)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser)) ?? []; }
        catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or UnauthorizedAccessException) { return []; }
    }

    public string Get(string tv, string key) => _d.GetValueOrDefault($"{tv}|{key}", "");

    public void Set(string tv, string key, string value)
    {
        if (Get(tv, key) == value) return;
        _d[$"{tv}|{key}"] = value;
        Save();
    }

    public void Forget(string tv)
    {
        foreach (var k in _d.Keys.Where(k => k.StartsWith(tv + "|", StringComparison.Ordinal)).ToList()) _d.Remove(k);
        Save();
    }

    void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(_d), null, DataProtectionScope.CurrentUser));
    }
}

/// <summary>Platforms that accept no changes over the network: menu steps and a blocklist only.</summary>
public sealed class GuidedDriver(Platform platform, string address, Catalog catalog) : IDriver
{
    public DeviceInfo Device { get; } = new() { Platform = platform, Address = address, Name = Names.Of(platform), Key = $"{platform}-{address}".ToLowerInvariant() };
    string Vendor => platform.ToString().ToLowerInvariant();

    public async Task ConnectAsync(CancellationToken ct)
    {
        if (platform != Platform.Roku || address.Length == 0) return;
        var x = await Net.GetXmlAsync($"http://{Discovery.Host(address)}:8060/query/device-info", ct) ?? throw new TvException("The Roku did not answer on port 8060.");
        string V(string n) => x.Element(n)?.Value ?? "";
        Device.Maker = V("vendor-name");
        Device.Model = V("model-name");
        Device.Name = V("user-device-name") is { Length: > 0 } u ? u : "Roku " + Device.Model;
        Device.Os = $"Roku OS {V("software-version")}";
        Device.Key = "roku-" + (V("device-id") is { Length: > 0 } id ? id : address);
        Device.Facts.Add(new("Model", V("model-number")));
        Device.Facts.Add(new("Control by mobile apps", V("ecp-setting-mode")));
    }

    public Task<List<Probe>> ProbeAsync(bool active, CancellationToken ct)
    {
        var list = new List<Probe>
        {
            new("Identify over the network", platform == Platform.Roku && Device.Model.Length > 0 ? ProbeResult.Works : ProbeResult.NotTested, Device.Os),
            new("Change settings over the network", ProbeResult.Info, "Not tested: no known way on this platform. Use the menu steps"),
            new("DNS blocking", ProbeResult.Info, "Possible at the router. Use Export blocklist"),
        };
        if (platform == Platform.Vega)
            list.Add(new("Ad-free YouTube", ProbeResult.Info,
                "No on-device app can do it: Vega OS blocks sideloading, so TizenTube and SmartTube do not apply. The nearest option is iSponsorBlockTV, which runs on a separate PC, Raspberry Pi or Docker on the same network and pairs to the YouTube app with a TV code. It skips sponsor segments and skippable ads, not every ad. github.com/dmunozv04/iSponsorBlockTV"));
        return Task.FromResult(list);
    }

    public Task<List<ChangeItem>> PlanAsync(PlanOptions options, CancellationToken ct) => Task.FromResult(catalog.GuidedItems(Vendor).ToList());
    public Task<ItemResult> ApplyAsync(ChangeItem item, JournalEntry entry, PlanOptions options, CancellationToken ct) => Task.FromResult(new ItemResult(Outcome.NeedsUser, item.Technical));
    public Task<ItemResult> UndoAsync(JournalEntry entry, CancellationToken ct) => Task.FromResult(new ItemResult(Outcome.Skipped, "Change the menu setting back on the TV"));
    public Task<List<string>> VerifyAsync(IReadOnlyList<ChangeItem> done, CancellationToken ct) => Task.FromResult(new List<string>());
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Vizio SmartCast. The TV publishes its own settings tree after pairing, so this driver searches that tree for privacy
/// switches and only writes values the TV itself lists as choices.
/// </summary>
public sealed class VizioDriver(string address, Catalog catalog, IUi ui, SavedTvs saved) : IDriver
{
    public DeviceInfo Device { get; } = new() { Platform = Platform.Vizio, Address = address, Maker = "Vizio", Name = "Vizio TV", Key = "vizio-" + address };
    string Url(string p) => $"https://{Discovery.Host(address)}:7345{p}";
    string _token = "";
    sealed record Node(string Path, string Name, string Value, List<string> Choices);
    readonly List<Node> _nodes = [];

    static readonly (Regex Name, string Want, Category Cat)[] Wanted =
    [
        (new("viewing data|smart interactivity|\\bacr\\b", RegexOptions.IgnoreCase), "Off", Category.Acr),
        (new("limit ad", RegexOptions.IgnoreCase), "On", Category.Ads),
        (new("personali[sz]ed ad|interest.based", RegexOptions.IgnoreCase), "Off", Category.Ads),
    ];

    public async Task ConnectAsync(CancellationToken ct)
    {
        _token = saved.Get(address, "vizio");
        if (_token.Length == 0 || !await AuthOkAsync(ct)) await PairAsync(ct);
        await WalkAsync(ct);
    }

    async Task<(int Code, JsonElement? Body)> Send(HttpMethod m, string path, object? body, CancellationToken ct)
    {
        try { return await Net.SendJsonAsync(m, Url(path), body, _token.Length > 0 ? _token : null, ct); }
        catch (HttpRequestException ex) { throw new TvLostException("The Vizio TV did not answer: " + ex.Message, ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TvLostException("The Vizio TV did not answer in time"); }
    }

    static bool Ok(JsonElement? e) => e is { } x && x.TryGetProperty("STATUS", out var s) && s.Str("RESULT") == "SUCCESS";
    static string Status(JsonElement? e) => e is { } x && x.TryGetProperty("STATUS", out var s) ? s.Str("RESULT") + " " + s.Str("DETAIL") : "no answer";

    async Task<bool> AuthOkAsync(CancellationToken ct) => Ok((await Send(HttpMethod.Get, "/menu_native/dynamic/tv_settings", null, ct)).Body);

    async Task PairAsync(CancellationToken ct)
    {
        _token = "";
        var r = await Send(HttpMethod.Put, "/pairing/start", new { DEVICE_NAME = "PufferOff", DEVICE_ID = "pufferoff" }, ct);
        if (!Ok(r.Body)) throw new TvException("Pairing refused: " + Status(r.Body));
        var item = r.Body!.Value.GetProperty("ITEM");
        var pin = await ui.AskAsync("Vizio pairing", "Enter the PIN shown on the TV.");
        if (!int.TryParse(item.Str("PAIRING_REQ_TOKEN"), out var token) || !int.TryParse(item.Str("CHALLENGE_TYPE"), out var type)) throw new TvException("Unexpected pairing answer");
        if (string.IsNullOrWhiteSpace(pin))
        {
            await Send(HttpMethod.Put, "/pairing/cancel", new { DEVICE_ID = "pufferoff", CHALLENGE_TYPE = type, RESPONSE_VALUE = "1111", PAIRING_REQ_TOKEN = token }, ct);
            throw new TvException("Pairing cancelled");
        }
        r = await Send(HttpMethod.Put, "/pairing/pair", new { DEVICE_ID = "pufferoff", CHALLENGE_TYPE = type, RESPONSE_VALUE = pin.Trim(), PAIRING_REQ_TOKEN = token }, ct);
        if (!Ok(r.Body)) throw new TvException("Pairing failed: " + Status(r.Body));
        _token = r.Body!.Value.GetProperty("ITEM").Str("AUTH_TOKEN");
        saved.Set(address, "vizio", _token);
    }

    async Task WalkAsync(CancellationToken ct)
    {
        _nodes.Clear();
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue(("/menu_native/dynamic/tv_settings", 0));
        var seen = new HashSet<string>();
        while (queue.Count > 0 && seen.Count < 80)
        {
            var (path, depth) = queue.Dequeue();
            if (!seen.Add(path)) continue;
            var r = await Send(HttpMethod.Get, path, null, ct);
            if (!Ok(r.Body) || !r.Body!.Value.TryGetProperty("ITEMS", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var i in items.EnumerateArray())
            {
                var cname = i.Str("CNAME");
                if (!Regex.IsMatch(cname, @"^[\w.-]+$")) continue;
                var child = $"{path}/{cname}";
                if (i.Str("TYPE").StartsWith("T_MENU", StringComparison.Ordinal)) { if (depth < 3) queue.Enqueue((child, depth + 1)); continue; }
                var choices = i.TryGetProperty("ELEMENTS", out var el) && el.ValueKind == JsonValueKind.Array ? el.EnumerateArray().Select(x => x.ToString()).ToList() : [];
                _nodes.Add(new(child, i.Str("NAME"), i.Str("VALUE"), choices));
            }
        }
    }

    async Task<(string Value, long Hash, bool Found)> ReadAsync(string path, CancellationToken ct)
    {
        var r = await Send(HttpMethod.Get, path, null, ct);
        if (!Ok(r.Body) || !r.Body!.Value.TryGetProperty("ITEMS", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0) return ("", 0, false);
        return long.TryParse(items[0].Str("HASHVAL"), out var h) ? (items[0].Str("VALUE"), h, true) : ("", 0, false);
    }

    public Task<List<Probe>> ProbeAsync(bool active, CancellationToken ct) => Task.FromResult(new List<Probe>
    {
        new("Pair with the TV", ProbeResult.Works, "Paired"),
        new("Read the settings tree", _nodes.Count > 0 ? ProbeResult.Works : ProbeResult.Blocked, $"{_nodes.Count} settings"),
        new("Privacy switches in that tree", Matches().Any() ? ProbeResult.Works : ProbeResult.Blocked, Matches().Any() ? string.Join(", ", Matches().Select(m => m.Node.Name)) : "This firmware does not expose them. Use the menu steps"),
        new("DNS blocking", ProbeResult.Info, "Possible at the router. Use Export blocklist"),
    });

    IEnumerable<(Node Node, string Want, Category Cat)> Matches() =>
        from n in _nodes
        from w in Wanted
        where w.Name.IsMatch(n.Name) && n.Choices.Contains(w.Want)
        select (n, w.Want, w.Cat);

    public Task<List<ChangeItem>> PlanAsync(PlanOptions options, CancellationToken ct)
    {
        var items = Matches().Select(m => new ChangeItem
        {
            Id = "vizio:" + m.Node.Path, Kind = "vizio", Value = m.Node.Path + "=" + m.Want, Category = m.Cat, Label = $"{m.Node.Name}: {m.Want.ToLowerInvariant()}",
            Technical = $"{m.Node.Path.Replace("/menu_native/dynamic/", "")} = {m.Want}   (now: {m.Node.Value})", AlreadyDone = m.Node.Value == m.Want,
        }).DistinctBy(i => i.Id).ToList();
        items.AddRange(catalog.GuidedItems("vizio"));
        return Task.FromResult(items);
    }

    public async Task<ItemResult> ApplyAsync(ChangeItem item, JournalEntry entry, PlanOptions options, CancellationToken ct)
    {
        var cut = item.Value.LastIndexOf('=');
        var (path, want) = (item.Value[..cut], item.Value[(cut + 1)..]);
        var now = await ReadAsync(path, ct);
        if (!now.Found) return new(Outcome.Failed, "The TV no longer reports this setting");
        entry.Before[path] = now.Value;
        entry.Commit();
        return await SetAsync(path, want, now.Hash, ct);
    }

    async Task<ItemResult> SetAsync(string path, string value, long hash, CancellationToken ct)
    {
        var r = await Send(HttpMethod.Put, path, new { REQUEST = "MODIFY", HASHVAL = hash, VALUE = value }, ct);
        if (!Ok(r.Body)) return new(Outcome.Refused, Status(r.Body));
        return (await ReadAsync(path, ct)).Value == value ? new(Outcome.Done, "") : new(Outcome.Refused, "The TV kept the old value");
    }

    public async Task<ItemResult> UndoAsync(JournalEntry e, CancellationToken ct)
    {
        foreach (var b in e.Before)
        {
            if (!Regex.IsMatch(b.Key, @"^/menu_native/dynamic/tv_settings(/[\w.-]+)+$")) return new(Outcome.Failed, "Bad path in the undo record");
            var now = await ReadAsync(b.Key, ct);
            if (!now.Found) return new(Outcome.Failed, "The TV no longer reports this setting");
            var r = await SetAsync(b.Key, b.Value ?? "", now.Hash, ct);
            if (r.Outcome != Outcome.Done) return r;
        }
        return new(Outcome.Done, "");
    }

    public async Task<List<string>> VerifyAsync(IReadOnlyList<ChangeItem> done, CancellationToken ct)
    {
        var bad = new List<string>();
        foreach (var i in done)
        {
            var cut = i.Value.LastIndexOf('=');
            if ((await ReadAsync(i.Value[..cut], ct)).Value != i.Value[(cut + 1)..]) bad.Add(i.Id);
        }
        return bad;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
