using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PufferOff.Core.Transport;

namespace PufferOff.Core.Drivers;

/// <summary>
/// LG webOS. Three ways in, tested in this order: root SSH (Homebrew Channel), the phone-remote API with a direct settings
/// call, and the same API with the settings call attached to an alert. Only what this TV accepts is offered.
/// </summary>
public sealed class LgDriver(string address, Catalog catalog, IUi ui, SavedTvs saved) : IDriver
{
    public DeviceInfo Device { get; } = new() { Platform = Platform.LgWebOs, Address = address, Maker = "LG" };
    const string Base = "/var/lib/webosbrew/pufferoff";
    const string Hook = "/var/lib/webosbrew/init.d/50-pufferoff"; // run-parts ignores names with a dot

    Ssap? _ssap;
    IRemoteShell? _root;
    string _ssapError = "", _sshError = "";
    bool _lunaOk, _bindOk, _initD, _systemd;
    string _writePath = ""; // "ssh", "direct", "alert" or ""
    readonly Dictionary<string, string> _values = []; // "category:key" -> current value as text

    /// <summary>Lets tests and the UI supply a shell that is already logged in.</summary>
    public IRemoteShell? Root { get => _root; set => _root = value; }

    public async Task ConnectAsync(CancellationToken ct)
    {
        Device.Key = "lg-" + address;
        try
        {
            _ssap = await Ssap.ConnectAsync(address, saved.Get(address, "lgkey"), ui, ct);
            saved.Set(address, "lgkey", _ssap.ClientKey);
            await ReadIdentityAsync(ct);
        }
        catch (TvException ex) { _ssapError = ex.Message; }
        if (_root is null && await Net.PortOpenAsync(address, 22, 4000, ct)) await TryRootAsync(ct);
        if (_ssap is null && _root is null) throw new TvException("Could not reach this LG TV. " + string.Join(" ", new[] { _ssapError, _sshError }.Where(s => s.Length > 0)));
        if (_root != null) await CheckRootAsync(ct);
        await ReadSettingsAsync(ct);
    }

    async Task TryRootAsync(CancellationToken ct)
    {
        var pw = await ui.AskAsync("Root access", "This TV has SSH open, so it may be rooted with Homebrew Channel.\nEnter the root password (Homebrew Channel's default is \"alpine\"), or cancel to continue without root.", "", true);
        if (pw is null) { _sshError = "Not tried"; return; }
        try
        {
            var s = await Ssh.ConnectAsync(address, 22, "root", Ssh.Password("root", pw), saved.Get(address, "sshhost"), ct);
            saved.Set(address, "sshhost", s.HostKey);
            _root = s;
        }
        catch (TvException ex) { _sshError = ex.Message; }
    }

    async Task ReadIdentityAsync(CancellationToken ct)
    {
        if (_ssap is null) return;
        Device.Facts.Clear();
        try
        {
            var sys = await _ssap.RequestAsync("system/getSystemInfo", null, ct);
            Device.Model = sys.Str("modelName");
        }
        catch (TvException ex) when (ex is not TvLostException) { ui.Log("System info: " + ex.Message); }
        try
        {
            var sw = await _ssap.RequestAsync("com.webos.service.update/getCurrentSWInformation", null, ct);
            var ver = $"{sw.Str("major_ver")}.{sw.Str("minor_ver")}".Trim('.');
            Device.Os = $"{sw.Str("product_name")} firmware {ver}".Trim();
            if (sw.Str("device_id") is { Length: > 0 } id) Device.Key = "lg-" + id;
            Device.Facts.Add(new("Firmware", ver));
        }
        catch (TvException ex) when (ex is not TvLostException) { ui.Log("Firmware info: " + ex.Message); }
        Device.Name = "LG " + Device.Model;
        if (Device.Os.Length == 0) Device.Os = "webOS (version unknown)";
        Device.Facts.Add(new("Model", Device.Model));
    }

    async Task CheckRootAsync(CancellationToken ct)
    {
        if ((await _root!.RunAsync("id -u", ct)).Out.Trim() != "0") { _sshError = "Logged in, but not as root"; _root.Dispose(); _root = null; return; }
        _lunaOk = (await _root.RunAsync("command -v luna-send", ct)).Out.Trim().Length > 0;
        _initD = (await _root.RunAsync("[ -d /var/lib/webosbrew/init.d ] && echo yes", ct)).Out.Trim() == "yes";
        _systemd = (await _root.RunAsync("command -v systemctl", ct)).Out.Trim().Length > 0;
        if (Device.Name.Length == 0)
        {
            var os = (await _root.RunAsync("cat /var/run/nyx/os_info.json 2>/dev/null", ct)).Out;
            Device.Os = "webOS " + (Regex.Match(os, "\"webos_release\"\\s*:\\s*\"([^\"]+)\"") is { Success: true } m ? m.Groups[1].Value : "(version unknown)");
            Device.Name = "LG TV (root)";
        }
        Device.Facts.Add(new("Root", _initD ? "yes, start-up hooks available" : "yes, no start-up hook folder"));
    }

    static (string Cat, string Key) Split(string id) => (id.Split(':')[0], id.Split(':')[1]);

    async Task ReadSettingsAsync(CancellationToken ct)
    {
        _values.Clear();
        foreach (var e in catalog.WebOs.Where(e => e.Kind == "setting"))
            if (await ReadAsync(e.Id, ct) is { } v) _values[e.Id] = v;
    }

    /// <summary>The current value, or null when this firmware does not report the key.</summary>
    async Task<string?> ReadAsync(string id, CancellationToken ct)
    {
        var (cat, key) = Split(id);
        JsonElement r;
        if (_root != null && _lunaOk)
        {
            var o = (await _root.RunAsync($"luna-send -n 1 'luna://com.webos.settingsservice/getSystemSettings' '{{\"category\":\"{cat}\",\"keys\":[\"{key}\"]}}'", ct)).Out;
            try { r = JsonDocument.Parse(o).RootElement.Clone(); } catch (JsonException) { return null; }
        }
        else if (_ssap != null)
        {
            try { r = await _ssap.RequestAsync("settings/getSystemSettings", new { category = cat, keys = new[] { key } }, ct); }
            catch (TvLostException) { throw; }
            catch (TvException) { return null; }
        }
        else return null;
        if (!r.TryGetProperty("settings", out var s) || s.ValueKind != JsonValueKind.Object || !s.TryGetProperty(key, out var v)) return null;
        return v.ValueKind switch { JsonValueKind.True => "true", JsonValueKind.False => "false", JsonValueKind.String => v.GetString(), _ => null };
    }

    static JsonNode Json(string v) => v is "true" ? JsonValue.Create(true) : v is "false" ? JsonValue.Create(false) : JsonValue.Create(v);

    async Task WriteAsync(string path, string id, string value, CancellationToken ct)
    {
        var (cat, key) = Split(id);
        var body = new JsonObject { ["category"] = cat, ["settings"] = new JsonObject { [key] = Json(value) } };
        switch (path)
        {
            case "ssh":
                var r = await _root!.RunAsync($"luna-send -n 1 'luna://com.webos.settingsservice/setSystemSettings' '{body.ToJsonString().Replace("'", "")}'", ct);
                if (!Regex.IsMatch(r.Out, "\"returnValue\"\\s*:\\s*true")) throw new TvException(r.All);
                break;
            case "direct": await _ssap!.RequestAsync("settings/setSystemSettings", body, ct); break;
            case "alert": await _ssap!.LunaByAlertAsync("com.webos.settingsservice/setSystemSettings", body, ct); break;
            default: throw new TvException("No working way to change settings on this TV");
        }
    }

    public async Task<List<Probe>> ProbeAsync(bool active, CancellationToken ct)
    {
        var list = new List<Probe>
        {
            new("1. Phone-remote API (3000/3001)", _ssap != null ? ProbeResult.Works : ProbeResult.Blocked, _ssap != null ? $"Paired. {Device.Model}, {Device.Os}" : _ssapError),
        };
        if (_ssap != null)
            try
            {
                var apps = await _ssap.RequestAsync("com.webos.applicationManager/listApps", null, ct);
                list.Add(new("2. List apps", ProbeResult.Works, apps.TryGetProperty("apps", out var a) && a.ValueKind == JsonValueKind.Array ? a.GetArrayLength() + " apps" : "Answered"));
            }
            catch (TvException ex) when (ex is not TvLostException) { list.Add(new("2. List apps", ProbeResult.Blocked, ex.Message)); }
        await ReadSettingsAsync(ct);
        list.Add(new("3. Read privacy settings", _values.Count > 0 ? ProbeResult.Works : ProbeResult.Blocked,
            _values.Count > 0 ? $"{_values.Count} of {catalog.WebOs.Count(e => e.Kind == "setting")} known keys: {string.Join(", ", _values.Keys.Select(k => Split(k).Key))}" : "The TV reports none of the known keys"));
        if (active) await TestWritesAsync(list, ct);
        else list.Add(new("4. Change privacy settings", ProbeResult.NotTested, "Tick \"Include write tests\" to test this"));

        var dev = await Net.PortOpenAsync(address, 9922, 4000, ct);
        list.Add(new("5. LG Developer Mode SSH (9922)", dev ? ProbeResult.Info : ProbeResult.Blocked, dev ? "Open. It is a jailed account that cannot change system settings" : "Closed"));
        list.Add(new("6. Root SSH (22)", _root != null ? ProbeResult.Works : ProbeResult.Blocked, _root != null ? "Logged in as root" : _sshError.Length > 0 ? _sshError : "Closed. Check whether your firmware can be rooted at cani.rootmy.tv"));
        if (_root != null)
        {
            list.Add(new("7. System bus (luna-send)", _lunaOk ? ProbeResult.Works : ProbeResult.Blocked, _lunaOk ? "Available" : "Not found"));
            list.Add(new("8. Start-up hooks", _initD ? ProbeResult.Works : ProbeResult.Blocked, _initD ? "/var/lib/webosbrew/init.d" : "Folder missing. Is Homebrew Channel installed?"));
            if (active)
            {
                var t = await _root.RunAsync("mkdir -p /tmp/pufferoff.t && echo a > /tmp/pufferoff.t/a && echo b > /tmp/pufferoff.t/b && mount --bind /tmp/pufferoff.t/b /tmp/pufferoff.t/a && cat /tmp/pufferoff.t/a; umount /tmp/pufferoff.t/a; rm -f /tmp/pufferoff.t/a /tmp/pufferoff.t/b; rmdir /tmp/pufferoff.t", ct);
                _bindOk = t.Out.Trim() == "b";
                list.Add(new("9. Hosts-file blocking (bind mount)", _bindOk ? ProbeResult.Works : ProbeResult.Blocked, _bindOk ? "Mounted and removed a test file in /tmp" : t.All));
            }
            else list.Add(new("9. Hosts-file blocking (bind mount)", ProbeResult.NotTested, "Tick \"Include write tests\" to test this"));
            var svc = await ServicesAsync(ct);
            list.Add(new("10. Stop LG services", svc.Count > 0 ? ProbeResult.Works : ProbeResult.Uncertain, svc.Count > 0 ? "Running: " + string.Join(", ", svc) : "None of the known services is running"));
        }
        list.Add(new("11. Ad-free YouTube", _root != null || dev ? ProbeResult.Uncertain : ProbeResult.Info, _root != null || dev ? "Not tested. Possible with the webOS YouTube AdFree app from webosbrew.org. TizenTube itself is for Samsung" : "Not tested. Needs Developer Mode or root"));
        list.Add(new("12. DNS blocking", ProbeResult.Info, "Always possible at the router. Use Export blocklist"));
        return list;
    }

    /// <summary>Writes a setting's current value back to itself, so the test changes nothing.</summary>
    async Task TestWritesAsync(List<Probe> list, CancellationToken ct)
    {
        _writePath = "";
        if (_values.Count == 0) { list.Add(new("4. Change privacy settings", ProbeResult.Blocked, "Nothing readable, so nothing can be changed safely")); return; }
        var (id, value) = _values.First();
        foreach (var (path, name, usable) in new[] { ("ssh", "4a. Change settings as root", _root != null && _lunaOk), ("direct", "4b. Change settings, direct call", _ssap != null), ("alert", "4c. Change settings, through an alert", _ssap != null) })
        {
            if (!usable) { list.Add(new(name, ProbeResult.NotTested, "Not available on this connection")); continue; }
            try
            {
                await WriteAsync(path, id, value, ct);
                if (_writePath.Length == 0) _writePath = path;
                list.Add(new(name, path == "alert" ? ProbeResult.Uncertain : ProbeResult.Works, path == "alert" ? "The TV accepted the alert. Each real change is read back to see whether it took effect" : "The TV accepted a write of the current value"));
            }
            catch (TvException ex) when (ex is not TvLostException) { list.Add(new(name, ProbeResult.Blocked, ex.Message)); }
        }
    }

    async Task<List<string>> ServicesAsync(CancellationToken ct)
    {
        var names = catalog.WebOs.Where(e => e.Kind == "service").Select(e => e.Id).ToList();
        var test = _systemd ? "systemctl is-active $s.service 2>/dev/null | grep -q '^active'" : "initctl status $s 2>/dev/null | grep -q start/running";
        var o = (await _root!.RunAsync($"for s in {string.Join(' ', names)}; do {test} && echo $s; done", ct)).Out;
        return o.Split('\n').Select(l => l.Trim()).Where(names.Contains).ToList();
    }

    async Task<string> FileAsync(string path, CancellationToken ct) => (await _root!.RunAsync($"cat {path} 2>/dev/null", ct)).Out;

    public async Task<List<ChangeItem>> PlanAsync(PlanOptions options, CancellationToken ct)
    {
        await ReadSettingsAsync(ct);
        var items = new List<ChangeItem>();
        foreach (var e in catalog.WebOs.Where(e => e.Kind == "setting" && _values.ContainsKey(e.Id)))
        {
            var can = _root != null && _lunaOk || _writePath.Length > 0;
            // Firmware differs in whether a switch is on/off text or a boolean, so follow what the TV reports.
            var cur = _values[e.Id];
            var want = cur is "true" or "false" ? e.Value is "on" or "true" ? "true" : "false" : e.Value is "true" ? "on" : e.Value is "false" ? "off" : e.Value;
            items.Add(new ChangeItem
            {
                Id = "lgset:" + e.Id, Kind = "lgset", Value = e.Id + "=" + want, Category = e.Category, Risk = e.Risk, Label = e.Label, Note = e.Note,
                Technical = $"{e.Id.Replace(':', '.')} = {want}   (now: {cur})", AlreadyDone = cur == want, Available = can, WhyNot = can ? null : "Run the capability test with write tests first",
            });
        }
        if (_root != null && _initD)
        {
            var svcList = (await FileAsync($"{Base}/services", ct)).Split('\n').Select(l => l.Trim()).ToHashSet();
            var running = (await ServicesAsync(ct)).ToHashSet();
            foreach (var e in catalog.WebOs.Where(e => e.Kind == "service" && (running.Contains(e.Id) || svcList.Contains(e.Id))))
                items.Add(new ChangeItem
                {
                    Id = "lgsvc:" + e.Id, Kind = "lgsvc", Value = e.Id, Category = e.Category, Risk = e.Risk, Label = "Stop: " + e.Label, Note = e.Note,
                    Technical = "Stopped now and at every start-up", AlreadyDone = svcList.Contains(e.Id),
                });
            foreach (var (cat, c, label) in new[] { ("ads", Category.Ads, "Block LG ad servers on the TV"), ("acr", Category.Acr, "Block ACR servers on the TV"), ("telemetry", Category.Telemetry, "Block LG telemetry servers on the TV"), ("updates", Category.Updates, "Block firmware update servers on the TV") })
            {
                var hosts = catalog.BlockHosts("lg", k => k == cat).ToList();
                var have = (await FileAsync($"{Base}/hosts.{cat}", ct)).Contains("0.0.0.0");
                items.Add(new ChangeItem
                {
                    Id = "lghosts:" + cat, Kind = "lghosts", Value = cat, Category = c, Risk = cat == "updates" ? Risk.Expert : Risk.Safe, Label = label, OptInOnly = cat == "updates",
                    Note = cat == "updates" ? "No firmware updates until undone" : $"{hosts.Count} servers", Technical = "Adds these to the TV's hosts table: " + string.Join(", ", hosts), AlreadyDone = have,
                });
            }
        }
        items.AddRange(catalog.GuidedItems("lg"));
        return items;
    }

    public const string HookScript = """
        #!/bin/sh
        # Installed by PufferOff. To undo by hand: delete this file and /var/lib/webosbrew/pufferoff, then reboot.
        B=/var/lib/webosbrew/pufferoff
        H=/tmp/pufferoff.hosts
        ours() { grep ' /etc/hosts ' /proc/self/mountinfo | tail -n 1 | grep -q 'pufferoff'; }
        while ours; do umount /etc/hosts || break; done
        sed '/^# pufferoff begin$/,/^# pufferoff end$/d' /etc/hosts > "$H.new" || exit 1
        if ls "$B"/hosts.* >/dev/null 2>&1; then
          { echo '# pufferoff begin'; cat "$B"/hosts.*; echo '# pufferoff end'; } >> "$H.new"
          cat "$H.new" > "$H" && mount --bind "$H" /etc/hosts
        fi
        rm -f "$H.new"
        [ -f "$B/services" ] || exit 0
        while read -r s; do
          [ -n "$s" ] || continue
          if command -v systemctl >/dev/null 2>&1; then systemctl stop "$s.service"; else initctl stop "$s"; fi >/dev/null 2>&1
        done < "$B/services"
        exit 0
        """;

    async Task MustAsync(string cmd, CancellationToken ct)
    {
        var r = await _root!.RunAsync(cmd, ct, 30);
        if (r.Code != 0) throw new TvException(r.All.Length > 0 ? r.All : "Command failed: " + cmd);
    }

    /// <summary>Text goes over as base64 so no quoting can go wrong.</summary>
    Task PutFileAsync(string path, string text, CancellationToken ct) =>
        MustAsync($"echo {Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text.Replace("\r", "")))} | base64 -d > {path}.new && mv {path}.new {path}", ct);

    async Task InstallHookAsync(CancellationToken ct)
    {
        await MustAsync($"mkdir -p {Base}", ct);
        await PutFileAsync(Hook, HookScript + "\n", ct);
        await MustAsync($"chmod 755 {Hook} && {Hook}", ct);
    }

    public async Task<ItemResult> ApplyAsync(ChangeItem item, JournalEntry entry, PlanOptions options, CancellationToken ct)
    {
        switch (item.Kind)
        {
            case "lgset":
            {
                var cut = item.Value.IndexOf('=');
                var (id, want) = (item.Value[..cut], item.Value[(cut + 1)..]);
                var before = await ReadAsync(id, ct);
                if (before is null) return new(Outcome.Skipped, "The TV no longer reports this setting, so it could not be undone");
                entry.Before[id] = before;
                entry.Commit();
                return await SetAsync(id, want, ct);
            }
            case "lgsvc":
            {
                if (!Regex.IsMatch(item.Value, @"^[\w.-]+$")) return new(Outcome.Failed, "Bad service name");
                entry.Before["service"] = item.Value;
                entry.Commit();
                await MustAsync($"mkdir -p {Base} && touch {Base}/services", ct);
                await MustAsync($"grep -qx {item.Value} {Base}/services || echo {item.Value} >> {Base}/services", ct);
                await InstallHookAsync(ct);
                return (await ServicesAsync(ct)).Contains(item.Value) ? new(Outcome.Failed, "The service started again by itself") : new(Outcome.Done, "");
            }
            case "lghosts":
            {
                var hosts = catalog.BlockHosts("lg", k => k == item.Value).ToList();
                entry.Before["hosts"] = item.Value;
                entry.Commit();
                await MustAsync($"mkdir -p {Base}", ct);
                await PutFileAsync($"{Base}/hosts.{item.Value}", string.Concat(hosts.Select(h => $"0.0.0.0 {h}\n:: {h}\n")), ct);
                await InstallHookAsync(ct);
                var live = await FileAsync("/etc/hosts", ct);
                return hosts.All(h => live.Contains($"0.0.0.0 {h}\n")) ? new(Outcome.Done, $"{hosts.Count} servers") : new(Outcome.Failed, "The TV's hosts table does not show the entries");
            }
            default: return new(Outcome.Failed, "Unknown change type " + item.Kind);
        }
    }

    async Task<ItemResult> SetAsync(string id, string want, CancellationToken ct)
    {
        var paths = new[] { _root != null && _lunaOk ? "ssh" : "", _writePath, _ssap != null ? "direct" : "", _ssap != null ? "alert" : "" }.Where(p => p.Length > 0).Distinct();
        var why = "No working way to change settings";
        foreach (var p in paths)
        {
            try { await WriteAsync(p, id, want, ct); }
            catch (TvException ex) when (ex is not TvLostException) { why = ex.Message; continue; }
            for (var i = 0; i < 4; i++)
            {
                if (await ReadAsync(id, ct) == want) { _writePath = p; return new(Outcome.Done, ""); }
                await Task.Delay(400, ct);
            }
            why = "The TV accepted the call but kept the old value";
        }
        return new(Outcome.Refused, why);
    }

    public async Task<ItemResult> UndoAsync(JournalEntry e, CancellationToken ct)
    {
        switch (e.Kind)
        {
            case "lgset":
                foreach (var b in e.Before)
                {
                    if (!Regex.IsMatch(b.Key, @"^\w+:\w+$") || b.Value is null) return new(Outcome.Failed, "Bad setting in the undo record");
                    var r = await SetAsync(b.Key, b.Value, ct);
                    if (r.Outcome != Outcome.Done) return r;
                }
                return new(Outcome.Done, "");
            case "lgsvc":
            {
                if (_root is null) return new(Outcome.Failed, "Needs root access");
                var s = e.Before.GetValueOrDefault("service") ?? "";
                if (!Regex.IsMatch(s, @"^[\w.-]+$")) return new(Outcome.Failed, "Bad service in the undo record");
                await MustAsync($"[ ! -f {Base}/services ] || {{ grep -vx {s} {Base}/services > {Base}/services.new; mv {Base}/services.new {Base}/services; }}", ct);
                await _root.RunAsync(_systemd ? $"systemctl start {s}.service" : $"initctl start {s}", ct);
                await TidyAsync(ct);
                return new(Outcome.Done, "");
            }
            case "lghosts":
            {
                if (_root is null) return new(Outcome.Failed, "Needs root access");
                var c = e.Before.GetValueOrDefault("hosts") ?? "";
                if (!Regex.IsMatch(c, @"^\w+$")) return new(Outcome.Failed, "Bad list in the undo record");
                await MustAsync($"rm -f {Base}/hosts.{c}", ct);
                await MustAsync($"[ ! -x {Hook} ] || {Hook}", ct);
                await TidyAsync(ct);
                return new(Outcome.Done, "");
            }
            default: return new(Outcome.Failed, "Unknown change type " + e.Kind);
        }
    }

    /// <summary>Removes the start-up hook once nothing needs it.</summary>
    Task TidyAsync(CancellationToken ct) => MustAsync($"if [ ! -s {Base}/services ] && ! ls {Base}/hosts.* >/dev/null 2>&1; then rm -f {Hook} {Base}/services; rmdir {Base} 2>/dev/null; fi; true", ct);

    public async Task<List<string>> VerifyAsync(IReadOnlyList<ChangeItem> done, CancellationToken ct)
    {
        await ReadSettingsAsync(ct);
        return done.Where(i => i.Kind == "lgset" && _values.GetValueOrDefault(i.Value[..i.Value.IndexOf('=')]) != i.Value[(i.Value.IndexOf('=') + 1)..]).Select(i => i.Id).ToList();
    }

    public async Task<bool> OpenSettingsAsync(CancellationToken ct)
    {
        if (_ssap is null) return false;
        try { await _ssap.RequestAsync("system.launcher/launch", new { id = "com.palm.app.settings" }, ct); return true; }
        catch (TvException ex) when (ex is not TvLostException) { return false; }
    }

    public ValueTask DisposeAsync() { _ssap?.Dispose(); _root?.Dispose(); return ValueTask.CompletedTask; }
}
