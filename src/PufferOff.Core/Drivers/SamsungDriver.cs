using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using PufferOff.Core.Transport;

namespace PufferOff.Core.Drivers;

/// <summary>
/// Samsung Tizen. Retail sets have no shell and no way to disable system apps, so this driver first finds out
/// what this particular set accepts and only offers that.
/// </summary>
public sealed class SamsungDriver(string address, Catalog catalog, IUi ui, SavedTvs saved) : IDriver
{
    public DeviceInfo Device { get; } = new() { Platform = Platform.Samsung, Address = address, Maker = "Samsung" };
    const int SdbPort = 26101;
    const string PushDir = "/home/owner/share/tmp/sdk_tools";
    static readonly TimeSpan Quick = TimeSpan.FromSeconds(8);

    Sdb? _sdb;
    Dictionary<string, string> _cap = [];
    string _developerIp = "", _sdbError = "";
    bool _developerMode, _uninstallVerb, _restOk;
    List<(string Name, string Id)> _apps = [];

    /// <summary>Two-digit year prefix of the "model" field, for example 24_ABCD_HD. Only an estimate until the TV states its version.</summary>
    public static string TizenForYear(int yy) => yy switch
    {
        15 => "2.3", 16 => "2.4", 17 => "3.0", 18 => "4.0", 19 => "5.0", 20 => "5.5", 21 => "6.0", 22 => "6.5", 23 => "7.0", 24 => "8.0", 25 => "9.0", _ => "",
    };

    string Version => _cap.GetValueOrDefault("platform_version", "");

    public async Task ConnectAsync(CancellationToken ct)
    {
        await ReadRestAsync(ct);
        await OpenSdbAsync(ct);
        if (!_restOk && _sdb is null) throw new TvException((Discovery.OtherNetworkHint(address) is { } hint ? hint + " " : "") + $"No Samsung TV answered at {address}. Is it on and on the same network?");
    }

    async Task ReadRestAsync(CancellationToken ct)
    {
        // The two ports have been seen to disagree about Developer Mode, so ask both and prefer the one that says it is on.
        JsonElement? best = null;
        foreach (var url in new[] { $"http://{Discovery.Host(address)}:8001/api/v2/", $"https://{Discovery.Host(address)}:8002/api/v2/" })
        {
            var j = await Net.GetJsonAsync(url, ct);
            if (j?.ValueKind != JsonValueKind.Object || !j.Value.TryGetProperty("device", out var d)) continue;
            if (best is null || d.Str("developerMode") == "1") best = j;
        }
        _restOk = best != null;
        if (best is null) return;
        var dev = best.Value.GetProperty("device");
        _developerMode = dev.Str("developerMode") == "1";
        _developerIp = dev.Str("developerIP");
        Device.Model = dev.Str("modelName");
        Device.Name = best.Value.Str("name") is { Length: > 0 } n ? n : "Samsung " + Device.Model;
        Device.Key = "samsung-" + (dev.Str("wifiMac") is { Length: > 0 } m ? m : dev.Str("id") is { Length: > 0 } id ? id : address);
        Device.Facts.Clear();
        Device.Facts.Add(new("Model", Device.Model));
        Device.Facts.Add(new("Platform string", dev.Str("model")));
        Device.Facts.Add(new("Developer Mode", _developerMode ? $"on, Host PC IP {_developerIp}" : "off"));
        var yy = Regex.Match(dev.Str("model"), @"^(\d\d)_");
        var guess = yy.Success ? TizenForYear(int.Parse(yy.Groups[1].Value)) : "";
        Device.Os = Version.Length > 0 ? "Tizen " + Version : guess.Length > 0 ? $"Tizen {guess} (estimated from the model)" : "Tizen (version unknown)";
    }

    async Task OpenSdbAsync(CancellationToken ct)
    {
        _sdb?.Dispose();
        _sdb = null;
        try
        {
            _sdb = await Sdb.ConnectAsync(address, SdbPort, TimeSpan.FromSeconds(8), ct);
            try { _cap = await _sdb.CapabilityAsync(ct); }
            catch (Exception ex) when (ex is TvException or TimeoutException) { _sdbError = "capability: " + ex.Message; }
            if (Version.Length > 0) Device.Os = "Tizen " + Version;
            if (Device.Key.Length == 0) Device.Key = "samsung-" + address;
        }
        catch (TvException ex) { _sdbError = ex.Message; }
    }

    /// <summary>A stream that timed out leaves the link unusable, so each call that fails reopens it.</summary>
    async Task<(string? Out, string? Error)> ShellAsync(string cmd, TimeSpan timeout, CancellationToken ct)
    {
        if (_sdb is null) await OpenSdbAsync(ct);
        if (_sdb is null) return (null, _sdbError);
        try { return (Clean(await _sdb.ShellAsync(cmd, timeout, ct)), null); }
        catch (Exception ex) when (ex is TvException or TimeoutException)
        {
            if (ex is TvLostException or TimeoutException) { _sdb?.Dispose(); _sdb = null; }
            return (null, ex.Message);
        }
    }

    /// <summary>Samsung prefixes many replies with this harmless line.</summary>
    static string Clean(string s) => string.Join("\n", s.Replace("\r", "").Split('\n').Where(l => !l.Contains("Failed open device: Operation not permitted"))).Trim();

    public async Task<List<Probe>> ProbeAsync(bool active, CancellationToken ct)
    {
        var list = new List<Probe>();
        await ReadRestAsync(ct);
        list.Add(new("1. Network API (8001/8002)", _restOk ? ProbeResult.Works : ProbeResult.Blocked, _restOk ? $"{Device.Model}, {Device.Os}" : "No answer"));
        list.Add(new("2. Developer Mode", !_restOk ? ProbeResult.Uncertain : _developerMode ? ProbeResult.Works : ProbeResult.Blocked,
            _developerMode ? $"On. The Host PC IP in effect is {_developerIp}" : $"Off. First sign in to a Samsung Account on the TV — on Tizen 8 the Apps screen hides App Settings until you do. If the TV will not reach the internet to sign in, try a phone's mobile-data hotspot. Then: Apps > press 1 2 3 4 5 on the remote > On > enter this PC's IP ({Discovery.LocalAddressFor(address)}) > hold Power to restart the TV"));
        if (_sdb is null) await OpenSdbAsync(ct);
        list.Add(new("3. Debug link (26101)", _sdb != null ? ProbeResult.Works : ProbeResult.Blocked, _sdb != null ? "Connected. " + _sdb.Banner : _sdbError));
        if (_sdb is null)
        {
            list.Add(new("4-11. Everything that needs the debug link", ProbeResult.NotTested, "Developer Mode changes apply only after the TV restarts"));
        }
        else
        {
            list.Add(new("4. Exact Tizen version", Version.Length > 0 ? ProbeResult.Works : ProbeResult.Uncertain, Version.Length > 0 ? $"Tizen {Version}, {_cap.GetValueOrDefault("cpu_arch", "?")}" : _sdbError));
            string C(string k) => _cap.GetValueOrDefault(k, "not reported");
            list.Add(new("5. Root", C("rootonoff_support") == "enabled" || C("sdbd_rootperm") == "enabled" ? ProbeResult.Uncertain : ProbeResult.Blocked, $"rootonoff_support {C("rootonoff_support")}, sdbd_rootperm {C("sdbd_rootperm")}"));
            list.Add(new("6. Interactive shell", C("intershell_support") == "enabled" ? ProbeResult.Uncertain : ProbeResult.Blocked, $"intershell_support {C("intershell_support")}"));
            var duid = await ShellAsync("getduid", Quick, ct);
            list.Add(new("7. Read device ID (needed for certificates)", duid.Out is { Length: > 0 } ? ProbeResult.Works : ProbeResult.Blocked, duid.Out is { Length: > 0 } ? "Answered" : duid.Error ?? "Empty answer"));
            await ReadAppsAsync(ct);
            list.Add(new("8. List apps", _apps.Count > 0 ? ProbeResult.Works : ProbeResult.Blocked, _apps.Count > 0 ? $"{_apps.Count} apps" : _appsError));
            if (active)
            {
                // An ID that cannot exist: a real "not installed" style answer proves the command is there, without removing anything.
                var un = await ShellAsync("vd_appuninstall PufferOff0", Quick, ct);
                _uninstallVerb = un.Out is { Length: > 0 };
                list.Add(new("9. Uninstall command", _uninstallVerb ? ProbeResult.Works : ProbeResult.Blocked,
                    _uninstallVerb ? "The command answers: " + OneLine(un.Out!) + ". It works on apps you installed. Samsung may still refuse its own apps" : un.Error ?? "No output, so this firmware ignores it"));
            }
            else list.Add(new("9. Uninstall command", ProbeResult.NotTested, "Tick \"Include write tests\" to test this with a made-up app ID"));
            // Also a made-up ID, so nothing is launched.
            if (active)
            {
                var run = await ShellAsync("was_execute PufferOff0.None", Quick, ct);
                list.Add(new("10. Launch command", run.Out is { Length: > 0 } ? ProbeResult.Works : ProbeResult.Blocked, run.Out is { Length: > 0 } ? "The command answers: " + OneLine(run.Out) : run.Error ?? "No output"));
            }
            else list.Add(new("10. Launch command", ProbeResult.NotTested, "Tick \"Include write tests\" to test this with a made-up app ID"));
            if (_sdb is null) await OpenSdbAsync(ct);
            var pull = _sdb is null ? _sdbError : await _sdb.PullRefusalAsync("/etc/os-release", Quick, ct);
            list.Add(new("11. Read system files", pull is null ? ProbeResult.Works : ProbeResult.Blocked, pull is null ? "The TV sent /etc/os-release" : "The TV says: " + OneLine(pull)));
            // A half-finished transfer would confuse the next command.
            _sdb?.Dispose();
            _sdb = null;
            await OpenSdbAsync(ct);
        }
        await ProbeRemoteAsync(list, active, ct);
        list.Add(new("14. Turn off system services or adverts", ProbeResult.Info, "Not tested: no known command does this on retail sets. Use the menu steps and DNS blocking"));
        list.Add(TizenTubeVerdict());
        list.Add(new("16. Replace the Samsung home screen", ProbeResult.Info, "The stock settings only choose Smart Hub or last source. On a real Tizen 8 set the hidden home_appid/startup_appid keys were remapped to a custom launcher, survived a reboot, and were reversible. The write needs an unofficial code-execution step that can black-screen the TV, so PufferOff does not automate it. To do it yourself: use the Tizen homebrew community's tooling (see TizenBrew under Attributions for the code-execution environment) and first back up the db/appfw home_appid, startup_appid and booting_appid_backup values so it can be undone. At your own risk"));
        list.Add(new("17. DNS blocking", ProbeResult.Info, "Always possible at the router or in the TV's network settings. Use Export blocklist"));
        list.Add(await ClockRowAsync(ct));
        return list;
    }

    /// <summary>A wrong TV clock breaks TLS, so sign-ins and streaming fail — and on Tizen 8 that blocks reaching Developer Mode.</summary>
    async Task<Probe> ClockRowAsync(CancellationToken ct)
    {
        const string name = "18. Date and time";
        var r = await ShellAsync("date +%s", Quick, ct);
        if (r.Out is not { Length: > 0 } s || !long.TryParse(s.Trim(), out var epoch) || epoch < 100_000_000)
            return new(name, ProbeResult.Info,
                (_sdb is null ? "Needs the debug link to read the TV's clock. " : "Could not read the TV's clock. ")
                + "If Samsung Account sign-in, the App Store or TV Plus fail, check the TV's Time setting: an unset or out-of-date clock breaks secure connections");
        var tv = DateTimeOffset.FromUnixTimeSeconds(epoch);
        var skew = (tv - DateTimeOffset.UtcNow).Duration();
        var when = tv.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        if (skew <= TimeSpan.FromMinutes(15)) return new(name, ProbeResult.Works, $"The TV reads {when}, close to this PC's clock");
        var off = skew.TotalDays >= 1 ? $"{skew.TotalDays:0.#} days" : $"{skew.TotalHours:0.#} hours";
        return new(name, ProbeResult.Blocked,
            $"The TV reads {when}, about {off} off this PC. A wrong clock breaks secure connections, so Samsung Account sign-in, the App Store and TV Plus can fail — and because sign-in is what unlocks App Settings on Tizen 8, it can even block turning on Developer Mode. Fix it on the TV: Settings > General > System Manager > Time (set the clock to Auto)");
    }

    SamsungRemote? _remote;

    async Task ProbeRemoteAsync(List<Probe> list, bool active, CancellationToken ct)
    {
        // Stock YouTube and Netflix; reading their state launches nothing.
        var answered = new List<string>();
        foreach (var id in new[] { "111299001912", "3201907018807" })
            if (await Net.GetJsonAsync($"http://{Discovery.Host(address)}:8001/api/v2/applications/{id}", ct, 8) is { ValueKind: JsonValueKind.Object } j && j.Str("id").Length > 0) answered.Add(j.Str("name") is { Length: > 0 } n ? n : id);
        list.Add(new("12. App status and launch over the network", answered.Count > 0 ? ProbeResult.Works : ProbeResult.Blocked, answered.Count > 0 ? "Answered for " + string.Join(", ", answered) : "No answer for YouTube or Netflix"));
        if (!active) { list.Add(new("13. Remote control over the network", ProbeResult.NotTested, "Tick \"Include write tests\". The TV may show a permission prompt")); return; }
        ui.Log("If the TV shows a permission prompt for PufferOff, accept it (waiting up to 30 seconds).");
        _remote?.Dispose();
        (_remote, var why) = await SamsungRemote.ConnectAsync(address, saved.Get(address, "samsungtoken"), RemoteWait, ct);
        if (_remote?.Token is { Length: > 0 } t) saved.Set(address, "samsungtoken", t);
        list.Add(new("13. Remote control over the network", _remote != null ? ProbeResult.Works : ProbeResult.Blocked, _remote != null ? "Allowed. The menu steps can open Settings for you" : why));
    }

    public TimeSpan RemoteWait { get; init; } = TimeSpan.FromSeconds(30);

    public async Task<bool> OpenSettingsAsync(CancellationToken ct)
    {
        if (_remote is null) return false;
        try { await _remote.KeyAsync("KEY_MENU", ct); return true; }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or IOException) { _remote.Dispose(); _remote = null; return false; }
    }

    string _appsError = "";

    async Task ReadAppsAsync(CancellationToken ct)
    {
        var r = await ShellAsync("applist", TimeSpan.FromSeconds(15), ct);
        _appsError = r.Error ?? "Empty answer";
        _apps = ParseApps(r.Out ?? "");
    }

    public static List<(string Name, string Id)> ParseApps(string s) => Regex.Matches(s, @"'([^'\n]*)'\s+'([A-Za-z0-9._-]+)'")
        .Select(m => (m.Groups[1].Value, m.Groups[2].Value)).Where(a => a.Item2 != "AppID").DistinctBy(a => a.Item2).ToList();

    Probe TizenTubeVerdict()
    {
        const string name = "15. Ad-free YouTube (TizenTube)";
        if (Version.Length == 0 || !double.TryParse(Version, System.Globalization.CultureInfo.InvariantCulture, out var v))
            return new(name, ProbeResult.Uncertain, "Needs the exact Tizen version, so turn on Developer Mode first");
        if (v < 3) return new(name, ProbeResult.Blocked, "TizenTube needs Tizen 3 (2017) or newer");
        if (v < 6) return new(name, ProbeResult.Uncertain, "Old-style TizenTube package only. No Samsung certificate needed below Tizen 7");
        if (v < 7) return new(name, ProbeResult.Uncertain, "TizenTube Cobalt should install. No Samsung certificate needed");
        return new(name, ProbeResult.Uncertain,
            "Needs a package signed with a Samsung Partner certificate for this TV's device ID. " +
            (v >= 8 ? "Confirmed working on a real Tizen 8 set: a Partner-signed TizenTube Cobalt installed and runs. PufferOff installs a package you give it; it does not sign one for you" : "Results vary by set"));
    }

    /// <summary>Samsung's own packages that have the same kind of ID as store apps.</summary>
    static readonly HashSet<string> SamsungPackages = ["J9fZJDMi1v", "WykOS4t4F0", "ZODRT12q2l", "tv6pbVMQFF", "30IKH0OX8U", "24emanual3"];

    /// <summary>The package of a store or sideloaded app, or null. A TV lists hundreds of firmware parts (HDMI-CEC, copy protection...), so anything that is not plainly an app is left out.</summary>
    public static string? RemovablePackage(string appId)
    {
        var m = Regex.Match(appId, @"^([A-Za-z0-9]{10})\.[A-Za-z0-9_-]+\z|^(\d{9,15})\z");
        if (!m.Success) return null;
        var p = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        return SamsungPackages.Contains(p) || p.Equals("adplatform", StringComparison.OrdinalIgnoreCase) ? null : p;
    }

    static bool IsHelper(string id) => Regex.IsMatch(id, @"(service|worker|extension)\z", RegexOptions.IgnoreCase);

    /// <summary>One entry per package, named after its visible app. Packages with only background parts are not offered.</summary>
    public static List<(string Package, string Name, List<string> Helpers)> Removable(IEnumerable<(string Name, string Id)> apps) => apps
        .Select(a => (a.Name, a.Id, Package: RemovablePackage(a.Id))).Where(a => a.Package != null).GroupBy(a => a.Package!)
        .Select(g => (g.Key, Main: g.FirstOrDefault(a => !IsHelper(a.Id)), All: g.ToList())).Where(g => g.Main.Id != null)
        .Select(g => (g.Key, g.Main.Name.Length > 0 ? g.Main.Name : g.Main.Id, g.All.Where(a => a.Id != g.Main.Id).Select(a => a.Name).ToList()))
        .OrderBy(g => g.Item2, StringComparer.OrdinalIgnoreCase).ToList();

    bool Present(string package) => _apps.Any(a => RemovablePackage(a.Id) == package);

    public async Task<List<ChangeItem>> PlanAsync(PlanOptions options, CancellationToken ct)
    {
        var items = new List<ChangeItem>();
        if (_sdb != null && _apps.Count == 0) await ReadAppsAsync(ct);
        foreach (var (package, name, helpers) in Removable(_apps))
            items.Add(new ChangeItem
            {
                Id = "tizen:" + package, Kind = "tizenapp", Value = package, Category = Category.Streaming, Risk = Risk.Caution, Label = "Uninstall " + name, OptInOnly = true, Reversible = false,
                Note = "To get it back, reinstall it from the TV's app store, or from its file if you sideloaded it. The TV does not let a PC copy it first" + (helpers.Count > 0 ? ". Also removes: " + string.Join(", ", helpers) : ""),
                Technical = "vd_appuninstall " + package, Available = _uninstallVerb, WhyNot = _uninstallVerb ? null : "Run the capability test with write tests first",
            });
        if (_sdb != null)
            items.Add(new ChangeItem
            {
                Id = "samsung:homebackup", Kind = "homebackup", Category = Category.Home, Risk = Risk.Expert, OptInOnly = true, Reversible = true,
                Label = "Back up the Home-screen launcher settings",
                Note = "A safety net if you remap the Home button to a custom launcher yourself with Tizen homebrew (PufferOff does not do that). It saves the current home_appid, startup_appid and booting_appid_backup now; Undo writes them back. Reading and restoring them needs the elevated shell a homebrew tool provides — on a stock retail shell the TV refuses and PufferOff says so. PufferOff only ever writes back values it read from this TV, never a new launcher.",
                Technical = "vconftool get " + string.Join(" / ", HomeKeys),
            });
        items.AddRange(catalog.GuidedItems("samsung"));
        return items;
    }

    /// <summary>The hidden settings that decide which app is the Home/startup launcher.</summary>
    static readonly string[] HomeKeys = ["db/appfw/home_appid", "db/appfw/startup_appid", "db/appfw/booting_appid_backup"];
    static string? ParseVconf(string? output) => output is { } s && Regex.Match(s, @"value\s*=\s*([A-Za-z0-9][A-Za-z0-9._-]*)") is { Success: true } m ? m.Groups[1].Value : null;
    static string VconfQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";

    public async Task<ItemResult> ApplyAsync(ChangeItem item, JournalEntry entry, PlanOptions options, CancellationToken ct)
    {
        if (item.Kind == "homebackup") return await BackupHomeAsync(entry, ct);
        if (item.Kind != "tizenapp") return new(Outcome.Failed, "Unknown change type " + item.Kind);
        // Ask again here, so nothing outside the list can be sent even if an item was made some other way.
        if (RemovablePackage(item.Value.Length == 10 ? item.Value + ".x" : item.Value) != item.Value) return new(Outcome.Skipped, "Not a removable app");
        if (!Present(item.Value)) return new(Outcome.AlreadyDone, "Not installed");
        entry.Before["app"] = item.Value;
        entry.Commit();
        var r = await ShellAsync("vd_appuninstall " + item.Value, TimeSpan.FromSeconds(40), ct);
        await ReadAppsAsync(ct);
        if (_apps.Count == 0) return new(Outcome.Unverified, "Could not list the apps afterwards: " + _appsError);
        if (!Present(item.Value)) return new(Outcome.Done, OneLine(r.Out ?? ""));
        entry.Before.Clear();
        return new(Outcome.Refused, OneLine(r.Out ?? r.Error ?? "No message"));
    }

    /// <summary>Reads the Home/startup launcher keys and records them so Undo can write them back. Needs an elevated (homebrew) shell; refuses cleanly on a stock one instead of saving nothing useful.</summary>
    async Task<ItemResult> BackupHomeAsync(JournalEntry entry, CancellationToken ct)
    {
        var saved = new Dictionary<string, string>();
        string? err = null;
        foreach (var k in HomeKeys)
        {
            var r = await ShellAsync($"vconftool get {k}", Quick, ct);
            if (r.Error is { Length: > 0 }) err ??= r.Error;
            if (ParseVconf(r.Out) is { Length: > 0 } v) saved[k] = v;
        }
        if (saved.Count == 0)
            return new(Outcome.Refused, "The TV would not report the Home-screen settings. They are reachable only through the elevated shell a Tizen homebrew tool provides; set that up first, then try again." + (err is { Length: > 0 } ? " (" + OneLine(err) + ")" : ""));
        foreach (var kv in saved) entry.Before[kv.Key] = kv.Value;
        entry.Commit();
        return new(Outcome.Done, "Saved " + string.Join(", ", saved.Select(kv => kv.Key.Split('/')[^1] + "=" + kv.Value)) + ". Use Undo to write them back.");
    }

    public async Task<ItemResult> UndoAsync(JournalEntry e, CancellationToken ct)
    {
        if (e.Kind != "homebackup") return new(Outcome.Skipped, "Reinstall the app from the TV's app store");
        var ok = new List<string>();
        var bad = new List<string>();
        foreach (var kv in e.Before)
        {
            // Only ever write a db/appfw key back to a clean app-id value we previously read from this TV.
            if (!Regex.IsMatch(kv.Key, @"^db/appfw/[a-z_]+\z") || kv.Value is not { } v || !Regex.IsMatch(v, @"^[A-Za-z0-9][A-Za-z0-9._-]*\z"))
                return new(Outcome.Failed, "Bad entry in the undo record");
            await ShellAsync($"vconftool set -t string {kv.Key} {VconfQuote(v)}", Quick, ct);
            (ParseVconf((await ShellAsync($"vconftool get {kv.Key}", Quick, ct)).Out) == v ? ok : bad).Add(kv.Key.Split('/')[^1]);
        }
        return bad.Count == 0
            ? new(Outcome.Done, "Restored " + string.Join(", ", ok))
            : new(Outcome.Failed, "Could not restore " + string.Join(", ", bad) + " (the elevated homebrew shell may not be active)" + (ok.Count > 0 ? "; restored " + string.Join(", ", ok) : ""));
    }

    public Task<List<string>> VerifyAsync(IReadOnlyList<ChangeItem> done, CancellationToken ct) =>
        Task.FromResult(done.Where(i => Present(i.Value)).Select(i => i.Id).ToList());

    /// <summary>Installs a .wgt or .tpk the user picked. Newer sets accept only packages signed for this TV.</summary>
    public async Task<ItemResult> InstallAsync(string file, string packageId, IProgress<long>? progress, CancellationToken ct)
    {
        if (!Regex.IsMatch(packageId, @"^[A-Za-z0-9]{10}$")) return new(Outcome.Failed, "The package ID must be 10 letters or digits");
        if (_sdb is null) await OpenSdbAsync(ct);
        if (_sdb is null) return new(Outcome.Failed, _sdbError);
        var remote = $"{PushDir}/pufferoff{Path.GetExtension(file).ToLowerInvariant()}";
        ui.Log("Copying to the TV...");
        try { await _sdb.PushAsync(file, remote, progress, ct); }
        catch (TvException ex) { return new(Outcome.Refused, ex.Message); }
        var r = await ShellAsync($"vd_appinstall {packageId} {remote}", TimeSpan.FromMinutes(3), ct);
        await ReadAppsAsync(ct);
        if (_apps.Any(a => a.Id.StartsWith(packageId, StringComparison.Ordinal))) return new(Outcome.Done, OneLine(r.Out ?? ""));
        return new(Outcome.Refused, OneLine(r.Out ?? r.Error ?? "No message"));
    }

    static string OneLine(string s)
    {
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length > 200 ? s[..200] : s;
    }

    public ValueTask DisposeAsync() { _sdb?.Dispose(); _remote?.Dispose(); return ValueTask.CompletedTask; }
}
