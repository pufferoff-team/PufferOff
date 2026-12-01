using System.Text.RegularExpressions;
using PufferOff.Core.Transport;

namespace PufferOff.Core.Drivers;

/// <summary>Android TV, Google TV and Fire TV over ADB.</summary>
public sealed class AndroidDriver(AdbShell sh, Catalog catalog, string? backupRoot = null) : IDriver
{
    public DeviceInfo Device { get; } = new() { Platform = Platform.AndroidTv, Address = sh.Serial };

    /// <summary>Copies of removed apps, so undo can install them again.</summary>
    readonly string _backups = Path.GetFullPath(backupRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PufferOff", "apps"));

    const string HomeIntent = "-a android.intent.action.MAIN -c android.intent.category.HOME";
    const string SetupWraith = "com.google.android.tungsten.setupwraith";
    /// <summary>Stock Google TV home screens. Turning them off over Wi-Fi has left TVs on a black screen with no way back in.</summary>
    static readonly HashSet<string> GoogleTvHome = ["com.google.android.apps.tv.launcherx", SetupWraith];
    static readonly Regex NotALauncher = new(@"(setupwraith|\.settings(\.|$)|factory|setupwizard|provision|fallbackhome)", RegexOptions.IgnoreCase);

    HashSet<string> _installed = [], _enabled = [], _disabled = [], _system = [], _user = [], _tvInputs = [], _handlers = [], _wifiOwners = [], _keyboards = [];
    List<string> _homes = [];
    string _home = "";
    bool _wifiKnown;
    int _sdk;

    bool IsFire => Device.Platform == Platform.FireTv;

    public async Task ConnectAsync(CancellationToken ct)
    {
        var props = ParseProps(await sh.OutAsync("getprop", ct));
        string P(params string[] keys) => keys.Select(k => props.GetValueOrDefault(k, "")).FirstOrDefault(v => v.Length > 0) ?? "";
        if (props.Count == 0) throw new TvException("The TV answered, but not like an Android device.");
        var features = await sh.OutAsync("pm list features", ct);
        if (!P("ro.build.characteristics").Contains("tv", StringComparison.OrdinalIgnoreCase) && !Regex.IsMatch(features, @"android\.software\.leanback|android\.hardware\.type\.television|amazon\.hardware\.fire_tv"))
            throw new TvException($"This looks like a phone or tablet ({P("ro.product.model")}), not a TV, so nothing will be changed on it.");
        var maker = P("ro.product.manufacturer", "ro.product.vendor.manufacturer");
        var brand = P("ro.product.brand");
        _ = int.TryParse(P("ro.build.version.sdk"), out _sdk);
        Device.Maker = maker;
        Device.Model = P("ro.product.model", "ro.product.vendor.model");
        Device.Name = $"{maker} {Device.Model}".Trim();
        Device.Os = "Android " + P("ro.build.version.release");
        var serial = P("ro.serialno", "ro.boot.serialno");
        Device.Key = $"android-{(serial.Length > 0 ? serial : sh.Serial)}-{Device.Model}";
        var id = $"{maker} {brand} {P("ro.product.device")} {P("ro.build.fingerprint")}".ToLowerInvariant();
        if (maker.Equals("Amazon", StringComparison.OrdinalIgnoreCase))
        {
            Device.Platform = Platform.FireTv;
            Device.Tags.Add("firetv");
            var fire = P("ro.build.version.name", "ro.build.version.fireos");
            Device.Os = (fire.Length > 0 ? fire : "Fire OS") + $" ({Device.Os})";
        }
        foreach (var t in new[] { "sony", "tcl", "hisense", "philips", "tpv", "xiaomi", "nvidia", "skyworth", "coocaa", "onn", "google", "sharp", "haier", "vestel" })
            if (id.Contains(t)) Device.Tags.Add(t);
        if (Device.Tags.Contains("nvidia") || Device.Model.Contains("SHIELD", StringComparison.OrdinalIgnoreCase)) Device.Tags.Add("shield");
        Device.Facts.Clear();
        Device.Facts.Add(new("Android API level", _sdk.ToString()));
        Device.Facts.Add(new("Firmware", P("ro.build.display.id", "ro.build.id")));
        Device.Facts.Add(new("Security patch", P("ro.build.version.security_patch")));
        Device.Facts.Add(new("Connection", sh.OverNetwork ? "Network" : "USB"));
        await ReadStateAsync(ct);
        Device.Tags.UnionWith(_homes.Select(h => "home:" + Pkg(h)));
        if (_installed.Contains("com.google.android.apps.tv.launcherx")) Device.Tags.Add("googletv");
        Device.Facts.Add(new("Home screen", _home));
        Device.Facts.Add(new("Packages", $"{_installed.Count} installed, {_disabled.Count} turned off"));
    }

    async Task ReadStateAsync(CancellationToken ct)
    {
        async Task<HashSet<string>> List(string flags) => (await sh.OutAsync("pm list packages --user 0 " + flags, ct, 60)).Split('\n')
            .Select(l => l.Trim()).Where(l => l.StartsWith("package:")).Select(l => l[8..]).Where(p => Catalog.PackageName.IsMatch(p) || p == "android").ToHashSet();
        _installed = await List("");
        if (_installed.Count == 0) throw new TvException("The TV did not list its packages. Is debugging still allowed?");
        _disabled = await List("-d");
        _system = await List("-s");
        _user = await List("-3");
        _enabled = _installed.Except(_disabled).ToHashSet();
        _homes = Components(await sh.OutAsync($"cmd package query-activities --brief {HomeIntent}", ct));
        _home = Components(await sh.OutAsync($"cmd package resolve-activity --brief {HomeIntent}", ct)).LastOrDefault() ?? "";
        // Android 5 and 6 (Fire OS 5) have no "cmd": ask the activity manager instead, and stay cautious if that is silent too.
        if (_home.Length == 0)
        {
            var act = await sh.OutAsync("dumpsys activity activities", ct, 60);
            var m = Regex.Match(act, @"cat=\[android\.intent\.category\.HOME\][^\n]*cmp=([A-Za-z_][\w.]*/[\w.$]+)");
            if (m.Success) { _home = m.Groups[1].Value; _homes = [_home]; }
        }
        _tvInputs = Components(await sh.OutAsync("pm query-services --components -a android.media.tv.TvInputService", ct)).Select(Pkg).ToHashSet();
        _handlers = Components(await sh.OutAsync("cmd package query-activities --brief -a android.intent.action.VIEW -t vnd.android.cursor.item/channel", ct))
            .Concat(Components(await sh.OutAsync("cmd package query-activities --brief -a android.settings.SETTINGS", ct))).Select(Pkg).ToHashSet();
        _keyboards = (await sh.OutAsync("ime list -s", ct) + "\n" + await sh.OutAsync("settings get secure default_input_method", ct)).Split('\n')
            .Where(l => l.Contains('/')).Select(l => Pkg(l.Trim())).ToHashSet();
        var wifi = await sh.TryAsync("dumpsys wifi", ct, 60);
        _wifiKnown = wifi.Out.Contains("cname=");
        _wifiOwners = Regex.Matches(wifi.Out, @"cname=([^\s,]+)").Select(m => m.Groups[1].Value).ToHashSet();
    }

    static List<string> Components(string text) => text.Split('\n').Select(l => l.Trim()).Where(l => Regex.IsMatch(l, @"^[A-Za-z_][\w.]*/[\w.$]+$")).Distinct().ToList();
    static string Pkg(string component) => component.Split('/')[0];
    static Dictionary<string, string> ParseProps(string s) => Regex.Matches(s, @"^\[([^\]]+)\]: \[(.*?)\]\s*$", RegexOptions.Multiline)
        .GroupBy(m => m.Groups[1].Value).ToDictionary(g => g.Key, g => g.Last().Groups[2].Value.Trim());

    public async Task<List<Probe>> ProbeAsync(bool active, CancellationToken ct)
    {
        var list = new List<Probe>
        {
            new("Debugging (ADB) shell", ProbeResult.Works, await sh.OutAsync("id", ct)),
            new("List packages", ProbeResult.Works, $"{_installed.Count} packages"),
        };
        if (!active)
        {
            list.Add(new("Turn packages off", ProbeResult.NotTested, "Tick \"Include write tests\" to test this"));
            list.Add(new("Change settings", ProbeResult.NotTested, "Tick \"Include write tests\" to test this"));
        }
        else
        {
            list.Add(await ProbePackagesAsync(ct));
            const string key = "pufferoff_probe";
            await sh.TryAsync($"settings put global {key} 1", ct);
            var back = await sh.OutAsync($"settings get global {key}", ct);
            await sh.TryAsync($"settings delete global {key}", ct);
            list.Add(new("Change settings", back == "1" ? ProbeResult.Works : ProbeResult.Blocked, back == "1" ? "Wrote a test key, read it back and deleted it" : "Read back: " + back));
        }
        list.Add(new("Private DNS", _sdk >= 28 ? ProbeResult.Works : ProbeResult.Blocked, _sdk >= 28 ? "Android 9 or newer" : "Needs Android 9 or newer"));
        list.Add(new("Remove for user and reinstall", ProbeResult.Uncertain, "Each app is backed up to this PC first. " + (_sdk >= 26 ? "Undo uses the firmware copy or the backup" : "Undo reinstalls the backup, because this Android version cannot restore the firmware copy by command")));
        foreach (var c in RootCert.All)
        {
            var has = await HasCertAsync(c, ct);
            list.Add(new("Trusts " + c.Name, has ? ProbeResult.Works : _sdk < 24 ? ProbeResult.Uncertain : ProbeResult.Blocked,
                has ? "In the TV's own certificate store" : _sdk < 24 ? "Missing. See Secure connections in Changes" : "Missing. On Android 7 and newer, apps ignore certificates added by the user, so it is not offered"));
        }
        list.Add(new("System-wide microphone switch", _sdk >= 31 ? ProbeResult.Uncertain : ProbeResult.Blocked, _sdk >= 31 ? "Android 12 or newer; the TV may not implement it" : "Needs Android 12 or newer"));
        list.Add(new("Replace home screen", IsFire ? ProbeResult.Info : OtherHomes().Any() ? ProbeResult.Uncertain : ProbeResult.Blocked,
            IsFire ? "Not tested. Known limit: Fire OS keeps its own home screen" : OtherHomes().Any() ? "Another home app is installed: " + string.Join(", ", OtherHomes().Select(Pkg)) : "No other home app is installed"));
        list.Add(await ClockRowAsync(ct));
        return list;
    }

    /// <summary>A wrong TV clock breaks TLS, so sign-ins, apps and the Let's Encrypt certificate step fail until it is fixed.</summary>
    async Task<Probe> ClockRowAsync(CancellationToken ct)
    {
        const string name = "Date and time";
        var s = (await sh.OutAsync("date +%s", ct)).Trim();
        if (!long.TryParse(s, out var epoch) || epoch < 100_000_000)
            return new(name, ProbeResult.Info, "Could not read the TV's clock. If apps or sign-ins fail, check Settings > System > Date & time: an unset or out-of-date clock breaks secure connections");
        var tv = DateTimeOffset.FromUnixTimeSeconds(epoch);
        var skew = (tv - DateTimeOffset.UtcNow).Duration();
        var when = tv.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        if (skew <= TimeSpan.FromMinutes(15)) return new(name, ProbeResult.Works, $"The TV reads {when}, close to this PC's clock");
        var off = skew.TotalDays >= 1 ? $"{skew.TotalDays:0.#} days" : $"{skew.TotalHours:0.#} hours";
        return new(name, ProbeResult.Blocked,
            $"The TV reads {when}, about {off} off this PC. A wrong clock breaks HTTPS, including Let's Encrypt, so apps, sign-ins and PufferOff's certificate step can fail. Fix it: Settings > System > Date & time (turn on automatic date & time)");
    }

    /// <summary>Resets a package that is already in its default state, which changes nothing but needs the same permission as disabling.</summary>
    async Task<Probe> ProbePackagesAsync(CancellationToken ct)
    {
        foreach (var p in catalog.Packages.Keys.Where(_enabled.Contains).Take(12))
        {
            var dump = await sh.OutAsync($"dumpsys package {p}", ct);
            if (!Regex.IsMatch(dump, @"User 0:.*\benabled=0\b")) continue;
            var r = await sh.TryAsync($"pm default-state --user 0 {p}", ct);
            if (r.All.Contains("new state: default")) return new("Turn packages off", ProbeResult.Works, "The TV accepts package state changes");
            if (r.All.Contains("SecurityException")) return new("Turn packages off", ProbeResult.Blocked, FirstError(r.All));
            if (_sdk is > 0 and < 24) return new("Turn packages off", ProbeResult.Uncertain, "Android " + _sdk + " has no harmless way to test this. Fire OS 5 is known to refuse it; try one change and read the result");
            return new("Turn packages off", ProbeResult.Uncertain, "Unexpected answer: " + FirstError(r.All));
        }
        return new("Turn packages off", ProbeResult.Uncertain, "No suitable package to test with");
    }

    IEnumerable<string> OtherHomes() => _homes.Where(h => h != _home && !NotALauncher.IsMatch(Pkg(h)) && _enabled.Contains(Pkg(h)));

    /// <summary>Why a package must stay on, or null when it may be turned off.</summary>
    string? Guard(string p)
    {
        if (catalog.WhyProtected(p) is { } why) return "Protected: " + why;
        if (_home.Length == 0 && !catalog.Packages.ContainsKey(p)) return "This TV does not say which app is its home screen, so only known apps can be turned off";
        if (_tvInputs.Contains(p)) return "Protected: it provides an HDMI input or the tuner";
        if (_keyboards.Contains(p)) return "Protected: it is an on-screen keyboard";
        if (_homes.Any(h => Pkg(h) == p) && !NotALauncher.IsMatch(p) && !_homes.Any(h => Pkg(h) != p && !NotALauncher.IsMatch(Pkg(h)) && _enabled.Contains(Pkg(h)))) return "Protected: it is the only home screen";
        if (Pkg(_home) == p) return "Protected: it is the current home screen. Make another app the home screen first";
        if (GoogleTvHome.Contains(p) && sh.OverNetwork) return "Not over the network: TVs have been left on a black screen. Connect by USB to allow it";
        if (_handlers.Contains(p)) return "Protected: it opens Settings or TV channels";
        if (_wifiOwners.Contains(p)) return "Protected: the saved Wi-Fi network belongs to it, so the TV would go offline";
        if (p == SetupWraith && !_wifiKnown) return "Protected: could not check who owns the saved Wi-Fi network";
        return null;
    }

    public async Task<List<ChangeItem>> PlanAsync(PlanOptions options, CancellationToken ct)
    {
        await ReadStateAsync(ct);
        var items = new List<ChangeItem>();
        string Cmd(string p) => options.Removal == RemovalMethod.Disable ? $"pm disable-user --user 0 {p}" : $"pm uninstall -k --user 0 {p}";
        ChangeItem Package(string p, Category c, Risk risk, string label, string note, bool optIn = false)
        {
            var guard = Guard(p);
            return new ChangeItem
            {
                Id = "pkg:" + p, Kind = "package", Value = p, Category = c, Risk = risk, Label = label, Note = note, Technical = Cmd(p),
                Available = guard is null, WhyNot = guard, AlreadyDone = _disabled.Contains(p), OptInOnly = optIn,
            };
        }
        foreach (var e in catalog.Packages.Values)
            if (_installed.Contains(e.Package) && e.AppliesTo(Device)) items.Add(Package(e.Package, e.Category, e.Risk, e.Label, e.Note));
        // Apps the user or the store added.
        foreach (var p in _user.Where(p => !catalog.Packages.ContainsKey(p)).Order())
            items.Add(Package(p, Category.Streaming, Risk.Caution, p, "Installed app", true));
        if (options.ShowUnlisted)
            foreach (var p in _system.Where(p => _enabled.Contains(p) && !catalog.Packages.ContainsKey(p) && Guard(p) is null && !_homes.Any(h => Pkg(h) == p)).Order())
                items.Add(Package(p, Category.Other, Risk.Expert, p, "Not in the catalog, so its effect is unknown", true));
        await AddSettingsAsync(items, ct);
        await AddMicAsync(items, ct);
        await AddCertsAsync(items, ct);
        AddHome(items, options);
        items.AddRange(catalog.GuidedItems(IsFire ? "firetv" : "android"));
        if (Device.Tags.Contains("sony")) items.AddRange(catalog.GuidedItems("sony"));
        return items;
    }

    async Task AddSettingsAsync(List<ChangeItem> items, CancellationToken ct)
    {
        async Task Setting(string ns, string key, string want, Category c, Risk risk, string label, string note, bool onlyIfPresent, bool optIn = false)
        {
            var cur = await sh.OutAsync($"settings get {ns} {key}", ct);
            if (onlyIfPresent && (cur is "null" or "")) return;
            if (cur.Contains("Exception") || cur.Contains('\n')) return;
            items.Add(new ChangeItem
            {
                Id = $"set:{ns}:{key}", Kind = "setting", Value = $"{ns} {key} {want}", Category = c, Risk = risk, Label = label, Note = note,
                Technical = $"settings put {ns} {key} {want}   (now: {cur})", AlreadyDone = cur == want, OptInOnly = optIn,
            });
        }
        if (IsFire)
        {
            await Setting("secure", "limit_ad_tracking", "1", Category.Ads, Risk.Safe, "Limit ad tracking", "Tells apps not to build an ad profile", true);
            await Setting("secure", "non_amz_limit_ad_tracking", "1", Category.Ads, Risk.Safe, "Limit ad tracking (other apps)", "Same, for apps that are not Amazon's", true);
            await Setting("global", "com.amazon.tv.settings.featured_item_video_enabled", "0", Category.Ads, Risk.Safe, "Featured banner video: off", "The top banner no longer plays video", true);
            await Setting("global", "com.amazon.tv.settings.featured_item_video_volume", "0.0", Category.Ads, Risk.Safe, "Featured banner sound: off", "The top banner no longer plays sound", true);
            await Setting("global", "ota_disable_automatic_update", "1", Category.Updates, Risk.Expert, "Automatic firmware updates: off", "Stops Fire OS installing updates on its own. Amazon can still push some; it does not hard-block them. Vega OS sticks do not support this", false, true);
        }
        else
        {
            await Setting("system", "boot_ad_switch", "0", Category.Ads, Risk.Safe, "Boot adverts: off", "Manufacturer switch for adverts at power-on", true);
            await Setting("global", "com.hisense.service.ad_block", "1", Category.Ads, Risk.Safe, "Hisense ad block: on", "Hidden manufacturer switch", true);
            await Setting("secure", "upload_log_pref", "0", Category.Telemetry, Risk.Safe, "Log upload: off", "Manufacturer switch for log uploads", true);
            // Below 1.0 these break menus on Fire OS, so Fire TV does not get them.
            foreach (var k in new[] { "window_animation_scale", "transition_animation_scale", "animator_duration_scale" })
                await Setting("global", k, "0.5", Category.Speed, Risk.Safe, "Faster animations: " + k.Split('_')[0], "Halves animation time", false, true);
            await Setting("global", "ota_disable_automatic_update", "1", Category.Updates, Risk.Expert, "Automatic system updates: off", "Stops the TV installing Android/Google TV updates on its own. The maker can still offer them; it does not hard-block them. If the toggle has no effect, use the menu guide under Firmware updates", false, true);
        }
        await Setting("global", "wifi_scan_always_enabled", "0", Category.Telemetry, Risk.Safe, "Background Wi-Fi scanning: off", "Location scanning while Wi-Fi is off", true);
        await Setting("global", "ble_scan_always_enabled", "0", Category.Telemetry, Risk.Safe, "Background Bluetooth scanning: off", "Location scanning while Bluetooth is off", true);
        if (_sdk >= 28)
        {
            var mode = await sh.OutAsync("settings get global private_dns_mode", ct);
            var spec = await sh.OutAsync("settings get global private_dns_specifier", ct);
            foreach (var (host, label, note, optIn) in new[]
            {
                ("dns.adguard-dns.com", "Private DNS: AdGuard", "Blocks many ad and tracker servers for every app. It does not remove YouTube ads", false),
                ("dns.quad9.net", "Private DNS: Quad9", "Blocks malware only, no ad blocking", true),
            })
                items.Add(new ChangeItem
                {
                    Id = "dns:" + host, Kind = "dns", Value = host, Category = Category.Network, Label = label, Note = note, Group = "private-dns", OptInOnly = optIn,
                    Technical = $"private_dns_mode hostname, private_dns_specifier {host}   (now: {mode} {spec})", AlreadyDone = mode == "hostname" && spec == host,
                });
        }
    }

    async Task<bool> HasCertAsync(RootCert c, CancellationToken ct)
    {
        foreach (var dir in new[] { "/apex/com.android.conscrypt/cacerts", "/system/etc/security/cacerts" })
            for (var n = 0; n < 2; n++)
                if (c.IsIn(await sh.OutAsync($"cat {dir}/{c.AndroidHash}.{n}", ct))) return true;
        return false;
    }

    /// <summary>Only before Android 7 do apps trust a certificate that the user adds.</summary>
    async Task AddCertsAsync(List<ChangeItem> items, CancellationToken ct)
    {
        if (_sdk is 0 or >= 24) return;
        var installer = _enabled.Contains("com.android.certinstaller");
        foreach (var c in RootCert.All)
        {
            var has = await HasCertAsync(c, ct);
            items.Add(new ChangeItem
            {
                Id = "cert:" + c.AndroidHash, Kind = "cert", Value = c.AndroidHash, Category = Category.Connectivity, Risk = Risk.Caution, OptInOnly = true, Reversible = false,
                Label = $"Add {c.Name} (Let's Encrypt)", Note = "Lets older apps open sites that use Let's Encrypt. You confirm it on the TV, which may demand a screen lock. Apps with their own certificates do not change",
                Technical = $"Copies the certificate to the TV and opens its installer. SHA-256 {c.Sha256}. To remove it later: Settings > Security > Trusted credentials or Clear credentials",
                AlreadyDone = has, Available = installer, WhyNot = installer ? null : "This TV has no certificate installer",
            });
        }
    }

    async Task<ItemResult> AddCertAsync(RootCert c, JournalEntry entry, CancellationToken ct)
    {
        var local = Path.Combine(Path.GetTempPath(), $"pufferoff-{Guid.NewGuid():N}.crt");
        var remote = $"/sdcard/Download/{c.Name.Replace(' ', '-')}.crt";
        try
        {
            await File.WriteAllBytesAsync(local, c.Der(), ct);
            entry.Before["cert"] = c.Name;
            entry.Commit();
            var push = await sh.PushAsync(local, remote, ct);
            if (push.Code != 0) { entry.Before.Clear(); return new(Outcome.Refused, FirstError(push.All)); }
            var r = await sh.TryAsync($"am start -a android.intent.action.VIEW -t application/x-x509-ca-cert -d file://{remote}", ct);
            if (!LooksFailed(r)) return new(Outcome.Unverified, $"The installer was opened. Finish it on the TV, then delete {remote}. PufferOff cannot see the result");
            await sh.TryAsync("rm " + remote, ct);
            entry.Before.Clear();
            return new(Outcome.Refused, FirstError(r.All));
        }
        finally { File.Delete(local); }
    }

    async Task AddMicAsync(List<ChangeItem> items, CancellationToken ct)
    {
        if (_sdk >= 31)
        {
            var dump = await sh.OutAsync("dumpsys sensor_privacy", ct);
            if (dump.Contains("sensor_privacy", StringComparison.OrdinalIgnoreCase) || dump.Contains("Sensor", StringComparison.Ordinal))
                items.Add(new ChangeItem
                {
                    Id = "mic:all", Kind = "micblock", Value = "microphone", Category = Category.Voice, Risk = Risk.Caution, Label = "Block the microphone for every app",
                    Note = "Voice search on the remote stops working", Technical = "cmd sensor_privacy enable 0 microphone", Available = dump.Length > 0,
                });
        }
        foreach (var p in new[] { "com.google.android.apps.tv.launcherx", "com.google.android.katniss", "com.google.android.tts" }.Where(_enabled.Contains))
        {
            var dump = await sh.OutAsync($"dumpsys package {p}", ct);
            if (!Regex.IsMatch(dump, @"android\.permission\.RECORD_AUDIO: granted=true")) continue;
            items.Add(new ChangeItem
            {
                Id = "mic:" + p, Kind = "revoke", Value = p + " android.permission.RECORD_AUDIO", Category = Category.Voice, Risk = Risk.Caution,
                Label = $"Take the microphone permission from {p.Split('.').Last()}", Note = "Voice search may stop working; firmware updates can restore it",
                Technical = $"pm revoke {p} android.permission.RECORD_AUDIO",
            });
        }
    }

    void AddHome(List<ChangeItem> items, PlanOptions options)
    {
        if (IsFire) return;
        foreach (var h in OtherHomes())
            items.Add(new ChangeItem
            {
                Id = "home:" + h, Kind = "sethome", Value = h, Category = Category.Home, Risk = Risk.Caution, Group = "home", OptInOnly = true,
                Label = $"Make {Pkg(h)} the home screen", Note = "The stock home screen stays installed", Technical = $"cmd package set-home-activity --user 0 {h}",
            });
        foreach (var p in _homes.Select(Pkg).Distinct().Where(p => !NotALauncher.IsMatch(p) && _system.Contains(p) && !catalog.Packages.ContainsKey(p)))
        {
            var guard = Guard(p);
            items.Add(new ChangeItem
            {
                Id = "pkg:" + p, Kind = "package", Value = p, Category = Category.Home, Risk = Risk.Expert, OptInOnly = true, Label = "Turn off the stock home screen " + p,
                Note = "Live TV keys and some remote buttons can depend on it", Technical = $"pm disable-user --user 0 {p}", Available = guard is null, WhyNot = guard, AlreadyDone = _disabled.Contains(p),
            });
        }
    }

    public async Task<ItemResult> ApplyAsync(ChangeItem item, JournalEntry entry, PlanOptions options, CancellationToken ct)
    {
        switch (item.Kind)
        {
            case "package":
            {
                var p = item.Value;
                if (!Catalog.PackageName.IsMatch(p)) return new(Outcome.Failed, "Bad package name");
                // The home screen can change during a run, so check again right before sending.
                _home = Components(await sh.OutAsync($"cmd package resolve-activity --brief {HomeIntent}", ct)).LastOrDefault() ?? _home;
                if (Guard(p) is { } why) return new(Outcome.Skipped, why);
                var remove = options.Removal == RemovalMethod.RemoveForUser && item.Category != Category.Home;
                entry.Before["package"] = p;
                entry.Before["method"] = remove ? "removed" : "disabled";
                if (remove)
                {
                    var (files, problem) = await BackUpAsync(p, ct);
                    // A built-in app keeps its copy in the firmware and newer Android can bring that back; anything else needs the file.
                    if (files.Count == 0 && (_user.Contains(p) || _sdk < 26))
                    {
                        entry.Before.Clear();
                        return new(Outcome.Skipped, "Not removed, because it could not be backed up first: " + problem);
                    }
                    for (var n = 0; n < files.Count; n++) entry.Before["apk" + n] = files[n];
                }
                entry.Commit();
                var r = await sh.TryAsync(remove ? $"pm uninstall -k --user 0 {p}" : $"pm disable-user --user 0 {p}", ct);
                if (remove ? r.Out.Contains("Success") : r.Out.Contains("new state: disabled")) return new(Outcome.Done, "");
                entry.Before.Clear();
                if (r.All.Contains("SecurityException") || r.All.Contains("protected package") || r.All.Contains("DELETE_FAILED")) return new(Outcome.Refused, FirstError(r.All));
                return new(Outcome.Failed, FirstError(r.All));
            }
            case "setting":
            {
                var f = item.Value.Split(' ');
                return await PutAsync(entry, [(f[0], f[1], f[2])], ct);
            }
            case "dns":
                return await PutAsync(entry, [("global", "private_dns_specifier", item.Value), ("global", "private_dns_mode", "hostname")], ct);
            case "micblock":
            {
                entry.Before["sensor"] = item.Value;
                entry.Commit();
                var r = await sh.TryAsync($"cmd sensor_privacy enable 0 {item.Value}", ct);
                if (!LooksFailed(r)) return new(Outcome.Unverified, "The TV gave no error. Check that voice search is off");
                entry.Before.Clear();
                return new(Outcome.Refused, FirstError(r.All));
            }
            case "revoke":
            {
                entry.Before["permission"] = item.Value;
                entry.Commit();
                var r = await sh.TryAsync("pm revoke " + item.Value, ct);
                var dump = await sh.OutAsync("dumpsys package " + item.Value.Split(' ')[0], ct);
                if (!dump.Contains("android.permission.RECORD_AUDIO: granted=true")) return new(Outcome.Done, "");
                return new(Outcome.Refused, r.All.Length > 0 ? FirstError(r.All) : "The permission is still granted");
            }
            case "cert": return await AddCertAsync(RootCert.All.Single(c => c.AndroidHash == item.Value), entry, ct);
            case "sethome":
            {
                entry.Before["home"] = _home;
                entry.Commit();
                return await SetHomeAsync(item.Value, ct);
            }
            default: return new(Outcome.Failed, "Unknown change type " + item.Kind);
        }
    }

    /// <summary>Copies every part of an app to the PC. Returns no files and the reason when any part is missing or broken.</summary>
    async Task<(List<string> Files, string Problem)> BackUpAsync(string p, CancellationToken ct)
    {
        var parts = (await sh.OutAsync("pm path " + p, ct)).Split('\n').Select(l => l.Trim()).Where(l => Regex.IsMatch(l, @"^package:/[\w./=+~-]+\.apk$")).Select(l => l[8..]).ToList();
        if (parts.Count == 0) return ([], "the TV did not say where the app is stored");
        var dir = Path.Combine(_backups, string.Concat(Device.Key.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' ? c : '_')), p);
        Directory.CreateDirectory(dir);
        var files = new List<string>();
        for (var i = 0; i < parts.Count; i++)
        {
            var file = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{i}.apk");
            var r = await sh.PullAsync(parts[i], file, ct);
            // Every APK is a zip, which starts with PK.
            if (!File.Exists(file) || !StartsWithPk(file)) return ([], r.All.Length > 0 ? FirstError(r.All) : "the copy is not a valid app file");
            files.Add(file);
        }
        return (files, "");
    }

    static bool StartsWithPk(string file)
    {
        using var f = File.OpenRead(file);
        return f.ReadByte() == 'P' && f.ReadByte() == 'K';
    }

    async Task<bool> IsOnAsync(string p, CancellationToken ct) => (await sh.OutAsync($"pm list packages -e --user 0 {p}", ct)).Split('\n').Any(l => l.Trim() == "package:" + p);

    /// <summary>Tries the firmware's own copy first, then the backup.</summary>
    async Task<ItemResult> BringBackAsync(string p, JournalEntry e, CancellationToken ct)
    {
        await sh.TryAsync($"cmd package install-existing --user 0 {p}", ct, 60);
        if (await IsOnAsync(p, ct)) return new(Outcome.Done, "");
        var files = e.Before.Where(b => b.Key.StartsWith("apk", StringComparison.Ordinal)).OrderBy(b => b.Key, StringComparer.Ordinal).Select(b => Path.GetFullPath(b.Value ?? "x")).ToList();
        if (files.Count == 0) return new(Outcome.Failed, "The TV did not bring it back and there is no backup");
        if (files.Any(f => !f.StartsWith(_backups + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))) return new(Outcome.Failed, "Bad backup path in the undo record");
        if (files.FirstOrDefault(f => !File.Exists(f)) is { } gone) return new(Outcome.Failed, "The backup is missing: " + gone);
        var r = await sh.InstallManyAsync(files, ct);
        return await IsOnAsync(p, ct) ? new(Outcome.Done, "Reinstalled from the backup") : new(Outcome.Failed, FirstError(r.All));
    }

    async Task<ItemResult> SetHomeAsync(string component, CancellationToken ct)
    {
        if (Components(component).Count != 1) return new(Outcome.Failed, "Bad component name");
        await sh.TryAsync($"cmd package set-home-activity --user 0 {component}", ct);
        string Now(string s) => Components(s).LastOrDefault() ?? "";
        var now = Now(await sh.OutAsync($"cmd package resolve-activity --brief {HomeIntent}", ct));
        if (Pkg(now) != Pkg(component) && _sdk >= 29)
        {
            await sh.TryAsync($"cmd role add-role-holder --user 0 android.app.role.HOME {Pkg(component)}", ct);
            now = Now(await sh.OutAsync($"cmd package resolve-activity --brief {HomeIntent}", ct));
        }
        _home = now.Length > 0 ? now : _home;
        return Pkg(now) == Pkg(component) ? new(Outcome.Done, "") : new(Outcome.Refused, $"The TV kept {now}");
    }

    async Task<ItemResult> PutAsync(JournalEntry entry, (string Ns, string Key, string Value)[] puts, CancellationToken ct)
    {
        foreach (var (ns, key, _) in puts) entry.Before[$"{ns} {key}"] = await sh.OutAsync($"settings get {ns} {key}", ct);
        entry.Commit();
        foreach (var (ns, key, value) in puts)
        {
            var r = await sh.TryAsync($"settings put {ns} {key} {AdbShell.Q(value)}", ct);
            var now = await sh.OutAsync($"settings get {ns} {key}", ct);
            if (now == value) continue;
            foreach (var b in entry.Before) await RestoreSettingAsync(b.Key, b.Value, ct);
            entry.Before.Clear();
            return new(Outcome.Refused, LooksFailed(r) ? FirstError(r.All) : $"The TV kept {now}");
        }
        return new(Outcome.Done, "");
    }

    async Task<bool> RestoreSettingAsync(string nsKey, string? value, CancellationToken ct)
    {
        var gone = value is null or "null" or "";
        await sh.TryAsync(gone ? "settings delete " + nsKey : $"settings put {nsKey} {AdbShell.Q(value!)}", ct);
        var now = await sh.OutAsync("settings get " + nsKey, ct);
        return gone ? now is "null" or "" : now == value;
    }

    public async Task<ItemResult> UndoAsync(JournalEntry e, CancellationToken ct)
    {
        switch (e.Kind)
        {
            case "package":
            {
                var p = e.Before.GetValueOrDefault("package") ?? e.Value;
                if (!Catalog.PackageName.IsMatch(p)) return new(Outcome.Failed, "Bad package name in the undo record");
                if (e.Before.GetValueOrDefault("method") == "removed") return await BringBackAsync(p, e, ct);
                await sh.TryAsync($"pm enable --user 0 {p}", ct);
                return await IsOnAsync(p, ct) ? new(Outcome.Done, "") : new(Outcome.Failed, "The TV did not turn it back on");
            }
            case "setting":
            case "dns":
            {
                var ok = true;
                // Mode first: DNS must not stay on a host that is about to be removed.
                foreach (var b in e.Before.Reverse())
                {
                    if (!Regex.IsMatch(b.Key, @"^(global|secure|system) [\w.]+$")) return new(Outcome.Failed, "Bad key in the undo record");
                    ok &= await RestoreSettingAsync(b.Key, b.Value, ct);
                }
                return ok ? new(Outcome.Done, "") : new(Outcome.Failed, "The old value did not stick");
            }
            case "micblock":
            {
                var r = await sh.TryAsync("cmd sensor_privacy disable 0 microphone", ct);
                return LooksFailed(r) ? new(Outcome.Failed, FirstError(r.All)) : new(Outcome.Done, "");
            }
            case "revoke":
            {
                var v = e.Before.GetValueOrDefault("permission") ?? "";
                if (!Regex.IsMatch(v, @"^[\w.]+ android\.permission\.[A-Z_]+$")) return new(Outcome.Failed, "Bad permission in the undo record");
                var r = await sh.TryAsync("pm grant " + v, ct);
                return LooksFailed(r) ? new(Outcome.Failed, FirstError(r.All)) : new(Outcome.Done, "");
            }
            case "sethome":
                return e.Before.GetValueOrDefault("home") is { Length: > 0 } h ? await SetHomeAsync(h, ct) : new(Outcome.Failed, "The old home screen was not recorded");
            case "install":
            {
                var p = e.Before.GetValueOrDefault("package") ?? "";
                if (!Catalog.PackageName.IsMatch(p)) return new(Outcome.Failed, "Bad package name in the undo record");
                var r = await sh.TryAsync("pm uninstall --user 0 " + p, ct, 60);
                return r.Out.Contains("Success") ? new(Outcome.Done, "") : new(Outcome.Failed, FirstError(r.All));
            }
            default: return new(Outcome.Failed, "Unknown change type " + e.Kind);
        }
    }

    public async Task<List<string>> VerifyAsync(IReadOnlyList<ChangeItem> done, CancellationToken ct)
    {
        await ReadStateAsync(ct);
        return done.Where(i => i.Kind == "package" && _enabled.Contains(i.Value)).Select(i => i.Id).ToList();
    }

    /// <summary>Installs an APK the user picked. Undo uninstalls it again if it was not there before.</summary>
    public async Task<ItemResult> InstallAsync(string apk, JournalEntry entry, CancellationToken ct)
    {
        var before = _installed.ToHashSet();
        entry.Commit();
        var r = await sh.InstallAsync(apk, ct);
        await ReadStateAsync(ct);
        var added = _installed.Except(before).FirstOrDefault();
        if (!r.All.Contains("Success")) return new(Outcome.Refused, FirstError(r.All));
        if (added != null) entry.Before["package"] = added;
        return new(Outcome.Done, added ?? "Updated an app that was already installed");
    }

    public async Task<bool> OpenSettingsAsync(CancellationToken ct) => !LooksFailed(await sh.TryAsync("am start -a android.settings.SETTINGS", ct));

    static bool LooksFailed(ExecResult r) => r.Code != 0 || Regex.IsMatch(r.All, @"Exception|^Error|Unknown command|Can't find service|not found", RegexOptions.Multiline);

    static string FirstError(string s)
    {
        var lines = s.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("Performing ", StringComparison.Ordinal) && !l.Contains(" file pushed")).ToList();
        var l = lines.FirstOrDefault(x => Regex.IsMatch(x, "Exception:|Error|Failure|DELETE_FAILED|INSTALL_FAILED")) ?? lines.FirstOrDefault() ?? "No message";
        return l.Length > 300 ? l[..300] : l;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
