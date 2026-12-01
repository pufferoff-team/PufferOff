using System.Diagnostics;
using PufferOff.Core;
using PufferOff.Core.Drivers;
using PufferOff.Core.Transport;

namespace PufferOff.App;

public sealed class MainForm : Form, IUi
{
    sealed record Choice(string Text, Platform? Platform) { public override string ToString() => Text; }
    sealed record PresetChoice(string Text, Preset? Preset) { public override string ToString() => Text; }

    readonly ComboBox _tv = new() { Dock = DockStyle.Fill, AccessibleName = "TV IP address" };
    readonly ComboBox _type = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "TV type" };
    readonly Button _scan = Btn("&Find TVs"), _connect = Btn("&Connect"), _pair = Btn("&Pair...");
    readonly Label _info = new() { AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(0, 4, 0, 2), Text = "Not connected" };
    readonly ComboBox _preset = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "Preset" };
    readonly ComboBox _removal = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "How to turn apps off" };
    readonly CheckBox _unlisted = new() { Text = "Show &unlisted apps", AutoSize = true, Anchor = AnchorStyles.Left };
    readonly TabControl _tabs = new() { Dock = DockStyle.Fill, Padding = new Point(14, 5) };
    readonly ListView _cats = new() { Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true, MultiSelect = false, HideSelection = false, AccessibleName = "Parts to change" };
    readonly ListView _items = new() { Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true, MultiSelect = false, HideSelection = false, ShowItemToolTips = true, AccessibleName = "Changes in this part" };
    readonly TextBox _detail = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, AccessibleName = "Details" };
    readonly ListView _probes = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, ShowItemToolTips = true, AccessibleName = "Capability test results" };
    readonly TextBox _probeDetail = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, AccessibleName = "Test evidence" };
    readonly Button _probe = Btn("&Test this TV");
    readonly CheckBox _active = new() { Text = "Include &write tests (harmless; the TV may ask for permission)", AutoSize = true, Anchor = AnchorStyles.Left };
    readonly TextBox _log = new() { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, AccessibleName = "Log" };
    readonly ProgressBar _bar = new() { Dock = DockStyle.Fill };
    readonly Label _status = new() { AutoSize = true, Anchor = AnchorStyles.Left, Text = "Ready" };
    readonly Button _preview = Btn("Pre&view"), _apply = Btn("&Apply"), _undo = Btn("&Undo..."), _export = Btn("&Export blocklist..."), _install = Btn("&Install app..."), _stop = Btn("&Stop");

    readonly Catalog _catalog = Catalog.Load(Path.Combine(AppContext.BaseDirectory, "catalog"));
    readonly SavedTvs _saved = new(SavedTvs.DefaultFile);
    readonly Journal _journal = new(Journal.DefaultRoot);
    readonly HashSet<string> _ticked = [];
    List<ChangeItem> _plan = [];
    List<Found> _found = [];
    IDriver? _driver;
    CancellationTokenSource? _cts;
    bool _filling;

    const string DisclaimerText =
        "Removing or disabling system apps can break core TV features, cause boot loops, or permanently damage your device. This tool is provided \"as is.\" The developers assume no responsibility for bricked devices, voided warranties, loss of data, or loss of functionality. Proceed at your own risk.";

    static Button Btn(string text) => new() { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(8, 3, 8, 3), Margin = new Padding(3) };

    public MainForm()
    {
        Text = "PufferOff";
        using (var ico = typeof(MainForm).Assembly.GetManifestResourceStream("PufferOff.ico")!) Icon = new Icon(ico);
        Font = new Font("Segoe UI", 10.5f);
        AutoScaleMode = AutoScaleMode.Dpi;
        var room = Screen.PrimaryScreen!.WorkingArea.Size;
        Size = new Size(Math.Min(LogicalToDeviceUnits(1100), room.Width * 94 / 100), Math.Min(LogicalToDeviceUnits(800), room.Height * 96 / 100));
        MinimumSize = new Size(Math.Min(LogicalToDeviceUnits(820), room.Width * 9 / 10), Math.Min(LogicalToDeviceUnits(500), room.Height * 9 / 10));
        StartPosition = FormStartPosition.CenterScreen;

        _type.Items.AddRange([new Choice("Detect automatically", null), new Choice("Android TV, Google TV or Fire TV", Platform.AndroidTv), new Choice("Samsung (Tizen)", Platform.Samsung), new Choice("LG (webOS)", Platform.LgWebOs),
            new Choice("Roku", Platform.Roku), new Choice("Vizio", Platform.Vizio), new Choice("Hisense VIDAA (menu steps only)", Platform.Vidaa), new Choice("Fire TV with Vega OS (menu steps only)", Platform.Vega)]);
        _type.SelectedIndex = 0;
        _preset.Items.AddRange([new PresetChoice("Ads, ACR and telemetry only", Preset.PrivacyOnly), new PresetChoice("Ads, ACR, telemetry and ad-blocking DNS", Preset.PrivacyAndNetwork),
            new PresetChoice("The above and unused extras", Preset.Recommended), new PresetChoice("Nothing ticked", Preset.Nothing), new PresetChoice("My own choice", null)]);
        _preset.SelectedIndex = 0;
        _removal.Items.AddRange(["Disable apps (safest, stays installed)", "Remove apps (backed up to this PC first)"]);
        _removal.SelectedIndex = 0;
        _cats.Columns.Add("Part", 230);
        _cats.Columns.Add("Ticked", 80);
        _items.Columns.Add("Change", 330);
        _items.Columns.Add("Risk", 80);
        _items.Columns.Add("Status", 260);
        _probes.Columns.Add("Method", 330);
        _probes.Columns.Add("Result", 130);
        _probes.Columns.Add("Evidence", 560);
        _probes.Columns[2].Width = 560;

        var top = Grid(6);
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        for (var i = 0; i < 3; i++) top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        foreach (var c in new Control[] { _tv, _type, _preset, _removal }) { c.Dock = DockStyle.None; c.Anchor = AnchorStyles.Left | AnchorStyles.Right; }
        top.Controls.Add(Lbl("TV IP address"), 0, 0);
        top.Controls.Add(_tv, 1, 0);
        top.Controls.Add(_type, 2, 0);
        top.Controls.Add(_scan, 3, 0);
        top.Controls.Add(_connect, 4, 0);
        top.Controls.Add(_pair, 5, 0);
        top.Controls.Add(Lbl("What to change"), 0, 1);
        top.Controls.Add(_preset, 1, 1);
        top.Controls.Add(_removal, 2, 1);
        top.Controls.Add(_unlisted, 3, 1);
        top.SetColumnSpan(_unlisted, 3);
        top.Controls.Add(_info, 0, 2);
        top.SetColumnSpan(_info, 6);
        _info.Font = new Font(Font, FontStyle.Bold);
        var right = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 6 };
        right.Panel1.Controls.Add(_items);
        right.Panel2.Controls.Add(_detail);
        var split = new SplitContainer { Dock = DockStyle.Fill, SplitterWidth = 6 };
        split.Panel1.Controls.Add(_cats);
        split.Panel2.Controls.Add(right);
        var changes = new TabPage("Changes") { Padding = new Padding(6) };
        changes.Controls.Add(split);

        var probeGrid = Grid(2);
        probeGrid.Dock = DockStyle.Top;
        probeGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        probeGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        probeGrid.Controls.Add(_probe, 0, 0);
        probeGrid.Controls.Add(_active, 1, 0);
        var probeSplit = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 6 };
        probeSplit.Panel1.Controls.Add(_probes);
        probeSplit.Panel2.Controls.Add(_probeDetail);
        var caps = new TabPage("What this TV allows") { Padding = new Padding(6) };
        caps.Controls.Add(probeSplit);
        caps.Controls.Add(probeGrid);
        var log = new TabPage("Log") { Padding = new Padding(6) };
        log.Controls.Add(_log);
        _tabs.TabPages.AddRange([changes, caps, log, HelpPage(), AboutPage()]);

        var status = Grid(2);
        status.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 70));
        status.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
        status.Controls.Add(_status, 0, 0);
        status.Controls.Add(_bar, 1, 0);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Margin = Padding.Empty };
        buttons.Controls.AddRange([_apply, _preview, _stop, _undo, _install, _export]);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(10) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var (c, fill) in new (Control, bool)[] { (top, false), (_tabs, true), (status, false), (buttons, false) })
        {
            root.RowStyles.Add(fill ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            root.Controls.Add(c);
        }
        Controls.Add(root);

        Load += (_, _) =>
        {
            split.SplitterDistance = LogicalToDeviceUnits(330);
            right.SplitterDistance = (int)(right.Height * 0.68);
            probeSplit.SplitterDistance = (int)(probeSplit.Height * 0.75);
            _cats.Columns[0].Width = LogicalToDeviceUnits(220);
            _cats.Columns[1].Width = LogicalToDeviceUnits(80);
            FitColumns();
            Log($"PufferOff {Application.ProductVersion.Split('+')[0]}. {_catalog.Packages.Count} known apps, {_catalog.Hosts.Count(h => h.Category != "keep")} servers.");
            Log(Adb.Find(_saved.Get("app", "adb")) is { } a ? "adb: " + a : "adb.exe was not found. Android and Fire TVs need it; you will be asked for it.");
        };
        Shown += (_, _) =>
        {
            if (_saved.Get("app", "disclaimer") == "1") return;
            if (Dialogs.Disclaimer(this, DisclaimerText)) _saved.Set("app", "disclaimer", "1");
            else BeginInvoke(Close);
        };
        Resize += (_, _) => FitColumns();
        split.SplitterMoved += (_, _) => FitColumns();
        _scan.Click += (_, _) => Busy("Looking for TVs...", ScanAsync);
        _connect.Click += (_, _) => Busy("Connecting...", ConnectAsync);
        _pair.Click += (_, _) => Busy("Pairing...", PairAsync);
        _probe.Click += (_, _) => Busy("Testing what this TV allows...", ProbeAsync);
        _apply.Click += (_, _) => Busy("Applying...", ApplyAsync);
        _undo.Click += (_, _) => Busy("Undoing...", UndoAsync);
        _install.Click += (_, _) => Busy("Installing...", InstallAsync);
        _export.Click += (_, _) => Export();
        _preview.Click += (_, _) => Preview();
        _stop.Click += (_, _) => { _cts?.Cancel(); _status.Text = "Stopping after the current step..."; };
        _preset.SelectedIndexChanged += (_, _) => { if (!_filling) ApplyPreset(); };
        _removal.SelectedIndexChanged += (_, _) => Replan();
        _unlisted.CheckedChanged += (_, _) => Replan();
        _cats.SelectedIndexChanged += (_, _) => FillItems();
        _cats.ItemCheck += OnCategoryCheck;
        _items.ItemCheck += OnItemCheck;
        _items.SelectedIndexChanged += (_, _) => ShowDetail();
        _probes.SelectedIndexChanged += (_, _) => { if (_probes.SelectedItems.Count > 0 && _probes.SelectedItems[0].Tag is Probe p) _probeDetail.Text = $"{p.Method}\r\n{Names.Of(p.Result)}\r\n\r\n{p.Evidence}"; };
        _tv.SelectedIndexChanged += (_, _) => { if (_tv.SelectedItem is FoundItem) _type.SelectedIndex = 0; };
        FormClosing += (_, e) =>
        {
            if (_cts is null) return;
            if (MessageBox.Show(this, "Work is still running. Stop it and close?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes) _cts.Cancel();
            else e.Cancel = true;
        };
        AcceptButton = _connect;
        SetEnabled();
    }

    /// <summary>What can be changed on each kind of TV.</summary>
    TabPage HelpPage()
    {
        (string Tv, string What)[] rows =
        [
            ("TV", "What it can change"),
            ("Android TV, Google TV, Fire TV", "Apps, settings, private DNS and microphone; home screen only on Android and Google TV"),
            ("Samsung", "Uninstall non-system apps if the TV allows it, plus guided menu steps and a DNS blocklist"),
            ("LG", "Privacy settings; with root, also ACR services and ad-server blocking on the TV"),
            ("Vizio", "Privacy switches if the firmware exposes them, plus menu steps and a blocklist"),
            ("Roku, VIDAA, Vega OS", "Guided menu steps and a DNS blocklist"),
        ];
        var table = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, CellBorderStyle = TableLayoutPanelCellBorderStyle.Single, AccessibleName = "What can be changed on each TV" };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 68));
        for (var r = 0; r < rows.Length; r++)
        {
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Label Cell(string text, bool bold) => new() { Text = text, AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(8), Font = bold ? new Font(Font, FontStyle.Bold) : Font };
            table.Controls.Add(Cell(rows[r].Tv, true), 0, r);
            table.Controls.Add(Cell(rows[r].What, r == 0), 1, r);
        }
        var advanced = new Label
        {
            Dock = DockStyle.Top, AutoSize = true, UseMnemonic = false,
            MaximumSize = new Size(LogicalToDeviceUnits(820), 0), Margin = new Padding(8, 18, 8, 8),
            Text = "Advanced mods (at your own risk)\r\n\r\n" +
                "Some changes are too risky for PufferOff to perform — they can leave a TV on a black screen — so the app will not do them. You can, with community tools; PufferOff just gives you a safety net.\r\n\r\n" +
                "•  Samsung Home button → custom launcher: proven on Tizen 8 and reversible, but it needs an unofficial code-execution step. Do it with the Tizen homebrew community's tooling (TizenBrew, linked under Attributions on the About tab). Before you start, tick \"Back up the Home-screen launcher settings\" under Changes so PufferOff records the originals and can write them back with Undo.\r\n" +
                "•  LG root (ACR and telemetry control): set up through webosbrew (also linked under Attributions); PufferOff uses it if it is present.",
        };
        var stack = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1 };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        stack.Controls.Add(table, 0, 0);   // capability table on top
        stack.Controls.Add(advanced, 0, 1); // advanced note below it
        var page = new TabPage("Help") { Padding = new Padding(6), AutoScroll = true };
        page.Controls.Add(stack);
        return page;
    }

    /// <summary>About, with the attributions one link away and a way back.</summary>
    TabPage AboutPage()
    {
        var page = new TabPage("About") { Padding = new Padding(6) };
        var about = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(10) };
        Label Line(string text, Font f) => new() { Text = text, Font = f, AutoSize = true, UseMnemonic = false, Margin = new Padding(2, 2, 2, 8) };
        using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("logo.png")!)
        {
            var side = LogicalToDeviceUnits(128);
            about.Controls.Add(new PictureBox { Image = new Bitmap(s), SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(side, side), Margin = new Padding(2, 2, 2, 8), AccessibleName = "PufferOff logo" });
        }
        about.Controls.Add(Line("PufferOff", new Font(Font.FontFamily, 22f, FontStyle.Bold)));
        about.Controls.Add(Line("Version " + Application.ProductVersion.Split('+')[0], Font));
        about.Controls.Add(Line("Created by PufferOff Team, using Claude Opus.", Font));
        var open = new LinkLabel { Text = "Attributions", AutoSize = true, Margin = new Padding(2, 8, 2, 8), LinkColor = AttributionsView.LinkColour, ActiveLinkColor = AttributionsView.LinkColour, VisitedLinkColor = AttributionsView.LinkColour };
        about.Controls.Add(open);
        about.Controls.Add(Line("Disclaimer", new Font(Font.FontFamily, 12f, FontStyle.Bold)));
        var disc = Line(DisclaimerText, Font);
        disc.MaximumSize = new Size(LogicalToDeviceUnits(560), 0);
        about.Controls.Add(disc);

        AttributionsView? view = null;
        var back = Btn("&Back to About");
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Visible = false };
        bar.Controls.Add(back);
        void Show(bool attributions)
        {
            if (attributions && view is null)
            {
                view = new AttributionsView(Font, this) { Dock = DockStyle.Fill };
                page.Controls.Add(view);
                view.BringToFront(); // the docked-fill view must come after the bar in layout order
            }
            about.Visible = !attributions;
            bar.Visible = attributions;
            if (view != null) view.Visible = attributions;
            if (attributions) back.Focus(); else open.Focus();
        }
        open.LinkClicked += (_, _) => Show(true);
        back.Click += (_, _) => Show(false);
        page.Controls.Add(about);
        page.Controls.Add(bar);
        return page;
    }

    static TableLayoutPanel Grid(int cols) => new() { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = cols, Margin = Padding.Empty };
    static Label Lbl(string t) => new() { Text = t, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 6) };

    void FitColumns()
    {
        if (_items.ClientSize.Width < 200) return;
        var w = _items.ClientSize.Width - LogicalToDeviceUnits(4);
        _items.Columns[1].Width = LogicalToDeviceUnits(80);
        _items.Columns[0].Width = (int)((w - _items.Columns[1].Width) * 0.56);
        _items.Columns[2].Width = w - _items.Columns[0].Width - _items.Columns[1].Width;
        var p = Math.Max(_probes.ClientSize.Width, LogicalToDeviceUnits(600)) - LogicalToDeviceUnits(4);
        _probes.Columns[0].Width = (int)(p * 0.36);
        _probes.Columns[1].Width = LogicalToDeviceUnits(130);
        _probes.Columns[2].Width = p - _probes.Columns[0].Width - _probes.Columns[1].Width;
    }

    // ---- running work

    async void Busy(string what, Func<CancellationToken, Task> work)
    {
        if (_cts != null) return;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        SetEnabled();
        _status.Text = what;
        _bar.Style = ProgressBarStyle.Marquee;
        try
        {
            await work(cts.Token);
            if (_status.Text == what) _status.Text = "Ready";
        }
        catch (OperationCanceledException) { _status.Text = "Stopped"; Log("Stopped."); }
        catch (Exception ex)
        {
            _status.Text = "Failed";
            Log("Failed: " + ex.Message);
            MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _cts = null;
            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Value = 0;
            if (!IsDisposed) SetEnabled();
        }
    }

    void SetEnabled()
    {
        var idle = _cts is null;
        var on = idle && _driver != null;
        foreach (var c in new Control[] { _tv, _type, _scan, _connect, _pair }) c.Enabled = idle;
        foreach (var c in new Control[] { _probe, _active, _undo, _preset, _cats, _items }) c.Enabled = on;
        _apply.Enabled = _preview.Enabled = on && _ticked.Count > 0;
        _removal.Enabled = _unlisted.Enabled = on && _driver is AndroidDriver;
        _install.Enabled = on && _driver is AndroidDriver or SamsungDriver && on;
        _export.Enabled = idle;
        _stop.Enabled = !idle;
    }

    async Task<Adb> AdbAsync(CancellationToken ct)
    {
        var path = Adb.Find(_saved.Get("app", "adb"));
        if (path is null)
        {
            if (!await ConfirmAsync("adb is needed", "Android TV and Fire TV need Google's adb.exe (Android SDK Platform-Tools).\n\nDownload it from developer.android.com/tools/releases/platform-tools, unzip it, then choose adb.exe.\n\nChoose adb.exe now?"))
                throw new OperationCanceledException();
            using var dlg = new OpenFileDialog { Filter = "adb.exe|adb.exe", Title = "Choose adb.exe" };
            if (dlg.ShowDialog(this) != DialogResult.OK) throw new OperationCanceledException();
            path = dlg.FileName;
            _saved.Set("app", "adb", path);
        }
        ct.ThrowIfCancellationRequested();
        return new Adb(path);
    }

    async Task ScanAsync(CancellationToken ct)
    {
        _found = await Task.Run(() => Discovery.ScanAsync(this, ct), ct);
        if (Adb.Find(_saved.Get("app", "adb")) is { } exe)
            foreach (var (serial, state, text) in await new Adb(exe).DevicesAsync(ct))
                if (_found.All(f => f.Address != serial && f.Address + ":5555" != serial))
                    _found.Add(new Found(serial, Platform.AndroidTv, text.Split("model:") is [_, var m] ? m.Split(' ')[0] : "", "", "adb, " + state));
        _tv.Items.Clear();
        foreach (var f in _found) { _tv.Items.Add(new FoundItem(f)); Log($"Found: {new FoundItem(f)}"); }
        if (_found.Count > 0) _tv.SelectedIndex = 0;
        _status.Text = _found.Count switch { 0 => "No TV found. Check that it is on, or type its address", 1 => "Found 1 TV", var n => $"Found {n} TVs" };
    }

    sealed record FoundItem(Found F)
    {
        public override string ToString() => $"{F.Address}   {Names.Of(F.Platform)} {(F.Name.Length > 0 ? F.Name : F.Model)} ({F.Hint})".Replace("  (", " (");
    }

    async Task ConnectAsync(CancellationToken ct)
    {
        var chosen = (_tv.SelectedItem as FoundItem)?.F;
        if (chosen != null && _tv.Text != _tv.SelectedItem!.ToString()) chosen = null;
        var address = chosen?.Address ?? _tv.Text.Trim();
        var platform = (_type.SelectedItem as Choice)?.Platform ?? chosen?.Platform;
        if (address.Length == 0 && platform is not (Platform.Vidaa or Platform.Vega)) throw new TvException("Type the TV's address, or press Find TVs.");
        if (address.Any(c => !char.IsAsciiLetterOrDigit(c) && !".:-_[]".Contains(c)) || address.StartsWith('-')) throw new TvException("That is not a valid address.");
        if (platform is null)
        {
            if (address.Contains(':')) platform = Platform.AndroidTv;
            else platform = (await Task.Run(() => Discovery.IdentifyPatientlyAsync(address, ct), ct))?.Platform
                ?? throw new TvException((Discovery.OtherNetworkHint(address) is { } hint ? hint + "\n\n" : "") + "Nothing recognisable answered there. Turn the TV on, enable debugging if it is an Android TV, or choose the TV type yourself.");
        }
        if (_driver != null) { var old = _driver; _driver = null; await old.DisposeAsync(); }
        _plan = [];
        _ticked.Clear();
        _probes.Items.Clear();
        _probeDetail.Clear();
        _info.Text = "Not connected";
        Fill();
        IDriver d;
        switch (platform)
        {
            case Platform.AndroidTv or Platform.FireTv:
            {
                var adb = await AdbAsync(ct);
                var known = (await adb.DevicesAsync(ct)).Any(x => x.Serial == address && x.State == "device");
                _status.Text = "If the TV asks to allow debugging, accept it there";
                var serial = known ? address : await adb.ConnectAsync(address.Contains(':') ? address : address + ":5555", ct);
                d = new AndroidDriver(adb.Shell(serial), _catalog);
                break;
            }
            case Platform.Samsung: d = new SamsungDriver(address, _catalog, this, _saved); break;
            case Platform.LgWebOs: d = new LgDriver(address, _catalog, this, _saved); break;
            case Platform.Vizio: d = new VizioDriver(address, _catalog, this, _saved); break;
            default: d = new GuidedDriver(platform.Value, address, _catalog); break;
        }
        try
        {
            await d.ConnectAsync(ct);
            _driver = d;
            await ReplanAsync(ct);
            ApplyPreset();
        }
        catch { _driver = null; await d.DisposeAsync(); throw; }
        var i = d.Device;
        _info.Text = $"{i.Name}   |   {Names.Of(i.Platform)}   |   {(i.Os.Length > 0 ? i.Os : "menu steps only")}";
        Log("Connected: " + _info.Text);
        foreach (var f in i.Facts.Where(f => f.Value.Length > 0)) Log($"  {f.Name}: {f.Value}");
        _status.Text = "Connected";
        if (i.Platform is Platform.Samsung or Platform.LgWebOs)
        {
            _tabs.SelectedIndex = 1;
            _status.Text = "Press Test this TV to find out what it allows";
        }
        else _tabs.SelectedIndex = 0;
    }

    async Task PairAsync(CancellationToken ct)
    {
        var adb = await AdbAsync(ct);
        var at = await AskAsync("Pair with Android TV", "On the TV: Developer options > Wireless debugging > Pair device with code.\nEnter the address and port shown there, for example 192.168.1.50:37123");
        if (string.IsNullOrWhiteSpace(at)) return;
        if (!System.Text.RegularExpressions.Regex.IsMatch(at.Trim(), @"^[\w.\-]+:\d{1,5}$")) throw new TvException("Enter an address and a port, such as 192.168.1.50:37123.");
        var code = await AskAsync("Pair with Android TV", "Enter the 6-digit code shown on the TV.");
        if (string.IsNullOrWhiteSpace(code)) return;
        Log(await adb.PairAsync(at.Trim(), code.Trim(), ct));
        _status.Text = "Paired. Now connect to the address and port on the main Wireless debugging page";
    }

    async Task ProbeAsync(CancellationToken ct)
    {
        _tabs.SelectedIndex = 1;
        _probes.Items.Clear();
        var active = _active.Checked;
        var list = await _driver!.ProbeAsync(active, ct);
        foreach (var p in list)
        {
            var li = new ListViewItem([p.Method, Names.Of(p.Result), p.Evidence]) { Tag = p, ToolTipText = p.Evidence, UseItemStyleForSubItems = false };
            li.SubItems[1].ForeColor = p.Result switch { ProbeResult.Works => Good, ProbeResult.Blocked => Bad, ProbeResult.Uncertain => Warn, _ => SystemColors.GrayText };
            _probes.Items.Add(li);
            Log($"Test: {p.Method}: {Names.Of(p.Result)}. {p.Evidence}");
        }
        var before = _plan.Where(i => i.Available).Select(i => i.Id).ToHashSet();
        await ReplanAsync(ct);
        // Options this test just unlocked follow the current preset.
        if ((_preset.SelectedItem as PresetChoice)?.Preset is { } pr)
            foreach (var i in _plan.Where(i => !before.Contains(i.Id) && Presets.Ticks(pr, i))) _ticked.Add(i.Id);
        Fill();
        var i2 = _driver.Device;
        _info.Text = $"{i2.Name}   |   {Names.Of(i2.Platform)}   |   {i2.Os}";
        _status.Text = $"{list.Count(p => p.Result == ProbeResult.Works)} methods work, {list.Count(p => p.Result == ProbeResult.Blocked)} do not";
    }

    static bool Dark => Application.IsDarkModeEnabled;
    static Color Good => Dark ? Color.FromArgb(120, 215, 130) : Color.FromArgb(0, 110, 30);
    static Color Bad => Dark ? Color.FromArgb(255, 140, 130) : Color.FromArgb(180, 20, 20);
    static Color Warn => Dark ? Color.FromArgb(255, 205, 110) : Color.FromArgb(150, 85, 0);

    // ---- the plan

    PlanOptions Options => new() { Removal = _removal.SelectedIndex == 1 ? RemovalMethod.RemoveForUser : RemovalMethod.Disable, ShowUnlisted = _unlisted.Checked };

    void Replan() { if (_driver != null && _cts is null) Busy("Reading the TV...", async ct => { await ReplanAsync(ct); Fill(); }); }

    async Task ReplanAsync(CancellationToken ct)
    {
        _plan = await _driver!.PlanAsync(Options, ct);
        var ok = _plan.Where(i => i.Available && !i.AlreadyDone).Select(i => i.Id).ToHashSet();
        _ticked.RemoveWhere(t => !ok.Contains(t));
    }

    void ApplyPreset()
    {
        if ((_preset.SelectedItem as PresetChoice)?.Preset is not { } p) return;
        _ticked.Clear();
        foreach (var i in _plan.Where(i => Presets.Ticks(p, i))) _ticked.Add(i.Id);
        Fill();
    }

    void Custom()
    {
        _filling = true;
        _preset.SelectedIndex = _preset.Items.Count - 1;
        _filling = false;
    }

    IEnumerable<ChangeItem> Of(Category c) => _plan.Where(i => i.Category == c);
    Category? Current => _cats.SelectedItems.Count > 0 ? (Category)_cats.SelectedItems[0].Tag! : null;

    void Fill()
    {
        var cur = Current;
        _filling = true;
        _cats.BeginUpdate();
        _cats.Items.Clear();
        foreach (var c in _plan.Select(i => i.Category).Distinct().Order())
        {
            var list = Of(c).ToList();
            var n = list.Count(i => _ticked.Contains(i.Id));
            var li = new ListViewItem([Names.Of(c), $"{n} of {list.Count}"]) { Tag = c, Checked = n > 0 };
            _cats.Items.Add(li);
            if (c == cur) li.Selected = true;
        }
        if (_cats.SelectedItems.Count == 0 && _cats.Items.Count > 0) _cats.Items[0].Selected = true;
        _cats.EndUpdate();
        _filling = false;
        FillItems();
        SetEnabled();
    }

    void FillItems()
    {
        if (_filling) return;
        var keep = _items.SelectedItems.Count > 0 ? (_items.SelectedItems[0].Tag as ChangeItem)?.Id : null;
        _filling = true;
        _items.BeginUpdate();
        _items.Items.Clear();
        if (Current is { } c)
            foreach (var i in Of(c).OrderBy(i => !i.Available).ThenBy(i => i.AlreadyDone).ThenBy(i => i.Guided).ThenBy(i => i.Risk))
            {
                var state = i.AlreadyDone ? "Already done" : !i.Available ? i.WhyNot ?? "Not available" : i.Guided ? "You do this on the TV" : !i.Reversible ? "Cannot be undone from here" : "Ready";
                var li = new ListViewItem([i.Label, i.Risk.ToString(), state]) { Tag = i, Checked = _ticked.Contains(i.Id), ToolTipText = i.Note, UseItemStyleForSubItems = false };
                if (!i.Available || i.AlreadyDone) foreach (ListViewItem.ListViewSubItem s in li.SubItems) s.ForeColor = SystemColors.GrayText;
                else if (i.Risk == Risk.Expert) li.SubItems[1].ForeColor = Bad;
                else if (i.Risk == Risk.Caution) li.SubItems[1].ForeColor = Warn;
                _items.Items.Add(li);
                if (i.Id == keep) li.Selected = true;
            }
        _items.EndUpdate();
        _filling = false;
        ShowDetail();
    }

    void ShowDetail()
    {
        if (_filling) return;
        if (_items.SelectedItems.Count == 0) { _detail.Text = _plan.Count == 0 ? "" : $"{_ticked.Count} changes ticked. Select one to see exactly what it does."; return; }
        var i = (ChangeItem)_items.SelectedItems[0].Tag!;
        var risk = i.Risk switch { Risk.Safe => "Safe: turned off on many sets without side effects.", Risk.Caution => "Caution: you lose the feature named here.", _ => "Expert: can affect how the TV works." };
        _detail.Text = string.Join("\r\n", new[] { i.Label, i.Note, i.Guided ? "On the TV: " + i.Technical : "Sends: " + i.Technical, risk, i.WhyNot is null ? null : "Not available: " + i.WhyNot, i.Reversible ? null : "This cannot be undone from the PC." }.Where(s => !string.IsNullOrEmpty(s)));
    }

    void OnCategoryCheck(object? s, ItemCheckEventArgs e)
    {
        if (_filling) return;
        var c = (Category)_cats.Items[e.Index].Tag!;
        var on = e.NewValue == CheckState.Checked;
        e.NewValue = e.CurrentValue;
        if (!on) foreach (var i in Of(c)) _ticked.Remove(i.Id);
        else
        {
            // A whole part never includes expert items, one-way changes or choices that need a decision.
            foreach (var i in Of(c).Where(i => i.Available && !i.AlreadyDone && i.Risk != Risk.Expert && i.Reversible && !i.OptInOnly)) _ticked.Add(i.Id);
            if (!Of(c).Any(i => _ticked.Contains(i.Id))) _status.Text = "Tick the changes in this part one by one";
        }
        Custom();
        BeginInvoke(Fill);
    }

    void OnItemCheck(object? s, ItemCheckEventArgs e)
    {
        if (_filling) return;
        var i = (ChangeItem)_items.Items[e.Index].Tag!;
        if (!i.Available || i.AlreadyDone) { e.NewValue = CheckState.Unchecked; return; }
        if (e.NewValue == CheckState.Checked)
        {
            if (i.Group != null) foreach (var o in _plan.Where(o => o.Group == i.Group)) _ticked.Remove(o.Id);
            _ticked.Add(i.Id);
        }
        else _ticked.Remove(i.Id);
        Custom();
        BeginInvoke(Fill);
    }

    List<ChangeItem> Selected => _plan.Where(i => _ticked.Contains(i.Id)).ToList();

    void Preview()
    {
        var sel = Selected;
        var text = string.Join("\r\n\r\n", sel.GroupBy(i => i.Category).Select(g => Names.Of(g.Key).ToUpperInvariant() + "\r\n" + string.Join("\r\n", g.Select(i => $"  {i.Label}\r\n      {(i.Guided ? "On the TV: " : "")}{i.Technical}"))));
        Dialogs.Text(this, $"Preview: {sel.Count} changes, nothing sent yet", text);
    }

    async Task ApplyAsync(CancellationToken ct)
    {
        var sel = Selected;
        var auto = sel.Where(i => !i.Guided).ToList();
        var expert = auto.Count(i => i.Risk == Risk.Expert);
        var oneWay = auto.Where(i => !i.Reversible).ToList();
        var msg = $"{auto.Count} changes will be made on {_driver!.Device.Name}.";
        if (sel.Count > auto.Count) msg += $"\n{sel.Count - auto.Count} more are menu steps you do on the TV afterwards.";
        if (expert > 0) msg += $"\n\n{expert} are marked Expert and can affect how the TV works.";
        if (oneWay.Count > 0) msg += $"\n\nThese cannot be undone from this PC:\n{string.Join("\n", oneWay.Take(8).Select(i => "  " + i.Label))}{(oneWay.Count > 8 ? $"\n  and {oneWay.Count - 8} more" : "")}";
        if (auto.Count > 0 && !await ConfirmAsync("Apply changes", msg + "\n\nContinue?")) return;

        List<RunLine> lines = [];
        if (auto.Count > 0)
        {
            _bar.Style = ProgressBarStyle.Continuous;
            _bar.Maximum = auto.Count;
            var prog = new Progress<(int Done, int Total, string Label)>(p => { if (IsDisposed) return; _bar.Value = Math.Min(p.Done, _bar.Maximum); if (p.Label.Length > 0) _status.Text = $"{p.Done + 1} of {p.Total}: {p.Label}"; });
            lines = await Runner.ApplyAsync(_driver, auto, Options, _journal, this, prog, ct);
            var failed = lines.Any(l => l.Result.Message == "Connection lost");
            if (!failed && !ct.IsCancellationRequested) { await ReplanAsync(ct); Fill(); }
            Dialogs.Text(this, "Result", string.Join("\r\n\r\n", lines.GroupBy(l => l.Result.Outcome).OrderBy(g => g.Key).Select(g => $"{Names.Of(g.Key)}: {g.Count()}\r\n" + string.Join("\r\n", g.Select(l => "  " + l.Item.Label + (l.Result.Message.Length > 0 ? "\r\n      " + l.Result.Message : ""))))));
        }
        var guided = sel.Where(i => i.Guided).ToList();
        if (guided.Count > 0 && !ct.IsCancellationRequested)
        {
            var (done, skipped) = Dialogs.Guide(this, guided, () => _driver!.OpenSettingsAsync(CancellationToken.None));
            foreach (var g in done) { Log("Marked done by you: " + g.Label); _ticked.Remove(g.Id); }
            foreach (var g in skipped) Log("Skipped by you: " + g.Label);
            Fill();
        }
        await Task.Yield(); // let the last progress message land before the summary replaces it
        _status.Text = lines.Count == 0 ? "Done" : $"{lines.Count(l => l.Result.Outcome is Outcome.Done or Outcome.AlreadyDone)} done, {lines.Count(l => l.Result.Outcome is not (Outcome.Done or Outcome.AlreadyDone))} not done or not verified";
    }

    async Task UndoAsync(CancellationToken ct)
    {
        var runs = _journal.For(_driver!.Device.Key).Where(r => r.Undoable > 0).ToList();
        if (runs.Count == 0) { MessageBox.Show(this, "There is nothing to undo for this TV.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        var pick = Dialogs.PickUndo(this, runs);
        if (pick.Count == 0) return;
        var res = await Runner.UndoAsync(_driver, pick, this, ct);
        await ReplanAsync(ct);
        Fill();
        var ok = res.Count(r => r.Result.Outcome is Outcome.Done or Outcome.AlreadyDone);
        _status.Text = $"{ok} of {pick.Count} undone";
        var bad = res.Where(r => r.Result.Outcome is not (Outcome.Done or Outcome.AlreadyDone)).ToList();
        if (bad.Count > 0) Dialogs.Text(this, "Not undone", string.Join("\r\n", bad.Select(b => $"{b.Entry.Label}: {b.Result.Message}")));
    }

    async Task InstallAsync(CancellationToken ct)
    {
        var samsung = _driver as SamsungDriver;
        using var dlg = new OpenFileDialog { Title = "Choose the app to install", Filter = samsung != null ? "Tizen packages|*.wgt;*.tpk" : "Android packages|*.apk" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        string hash;
        await using (var fs = File.OpenRead(dlg.FileName)) hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(fs, ct));
        if (!await ConfirmAsync("Install app", $"{Path.GetFileName(dlg.FileName)}\n\nSHA-256:\n{hash[..32]}\n{hash[32..]}\n\nCompare this with the publisher's value. Install it on {_driver!.Device.Name}?")) return;
        ItemResult r;
        if (samsung != null)
        {
            var id = await AskAsync("Package ID", "Enter the package's 10-character ID (the part before the dot in its config.xml).\nTizen 7 and newer only accept packages signed for this TV.");
            if (string.IsNullOrWhiteSpace(id)) return;
            r = await samsung.InstallAsync(dlg.FileName, id.Trim(), new Progress<long>(b => { if (!IsDisposed) _status.Text = $"Copying: {b / 1024:N0} KB"; }), ct);
        }
        else
        {
            var run = _journal.Start(_driver.Device);
            var e = _journal.Add(run, new ChangeItem { Id = "install", Kind = "install", Category = Category.Streaming, Label = "Install " + Path.GetFileName(dlg.FileName) });
            r = await ((AndroidDriver)_driver).InstallAsync(dlg.FileName, e, ct);
            e.State = r.Outcome == Outcome.Done && e.Before.Count > 0 ? EntryState.Applied : EntryState.NotApplied;
            e.Commit();
        }
        Log($"Install: {Names.Of(r.Outcome)}. {r.Message}");
        await ReplanAsync(ct);
        Fill();
        _status.Text = "Install: " + Names.Of(r.Outcome);
        if (r.Outcome != Outcome.Done) MessageBox.Show(this, $"{Names.Of(r.Outcome)}\n\n{r.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    void Export()
    {
        var current = _driver?.Device.Platform switch { Platform.Samsung => "samsung", Platform.LgWebOs => "lg", Platform.Roku => "roku", Platform.Vizio => "vizio", Platform.Vidaa => "vidaa", Platform.FireTv or Platform.Vega => "firetv", _ => "android" };
        if (Dialogs.Export(this, _catalog.Hosts.Select(h => h.Vendor).Distinct().ToList(), current) is not { } x) return;
        using var dlg = new SaveFileDialog { FileName = $"pufferoff-{x.Vendor}-{x.Format}.txt", Filter = "Text|*.txt" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(dlg.FileName, BlocklistExport.Write(_catalog, x.Vendor, x.Format, x.Updates)); Log("Saved " + dlg.FileName); _status.Text = "Blocklist saved"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    // ---- IUi, callable from any thread

    public void Log(string line)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => Log(line)); return; }
        _log.AppendText($"{DateTime.Now:HH:mm:ss}  {line}\r\n");
        Debug.WriteLine(line);
    }

    T OnUi<T>(Func<T> f) => InvokeRequired ? Invoke(f) : f();
    public Task<string?> AskAsync(string title, string prompt, string initial = "", bool secret = false) => Task.FromResult(OnUi(() => Dialogs.Ask(this, title, prompt, initial, secret)));
    public Task<bool> ConfirmAsync(string title, string text) => Task.FromResult(OnUi(() => MessageBox.Show(this, text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes));
}
