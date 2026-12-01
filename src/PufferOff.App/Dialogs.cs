using PufferOff.Core;

namespace PufferOff.App;

static class Dialogs
{
    static Form Make(Form owner, string title, int w, int h, bool sizable = true) => new()
    {
        Text = title, Icon = owner.Icon, Font = owner.Font, AutoScaleMode = AutoScaleMode.Dpi, ClientSize = Fit(owner, w, h), StartPosition = FormStartPosition.CenterParent,
        MinimizeBox = false, MaximizeBox = sizable, ShowInTaskbar = false, FormBorderStyle = sizable ? FormBorderStyle.Sizable : FormBorderStyle.FixedDialog, Padding = new Padding(10),
    };

    static Size Fit(Form owner, int w, int h)
    {
        var room = Screen.FromControl(owner).WorkingArea.Size;
        return new Size(Math.Min(owner.LogicalToDeviceUnits(w), room.Width * 9 / 10), Math.Min(owner.LogicalToDeviceUnits(h), room.Height * 85 / 100));
    }

    static Button Btn(string t, DialogResult r) => new() { Text = t, DialogResult = r, AutoSize = true, Padding = new Padding(8, 3, 8, 3) };

    static FlowLayoutPanel Bar(params Button[] buttons)
    {
        var p = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 8, 0, 0) };
        p.Controls.AddRange(buttons.Reverse().ToArray<Control>());
        return p;
    }

    public static void Text(Form owner, string title, string text)
    {
        using var f = Make(owner, title, 760, 520);
        var box = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = text };
        var copy = Btn("&Copy", DialogResult.None);
        copy.Click += (_, _) => Clipboard.SetText(text.Length > 0 ? text : " ");
        var close = Btn("Close", DialogResult.OK);
        f.Controls.Add(box);
        f.Controls.Add(Bar(copy, close));
        f.AcceptButton = f.CancelButton = close;
        f.Shown += (_, _) => { box.Select(0, 0); close.Focus(); };
        f.ShowDialog(owner);
    }

    /// <summary>First-run notice. True only if the user explicitly accepts; the default button is Exit.</summary>
    public static bool Disclaimer(Form owner, string text)
    {
        using var f = Make(owner, "PufferOff — please read first", 620, 340, false);
        var box = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = text, BorderStyle = BorderStyle.None, BackColor = owner.BackColor, TabStop = false };
        var accept = Btn("I understand and &accept", DialogResult.OK);
        var exit = Btn("E&xit", DialogResult.Cancel);
        f.Controls.Add(box);
        f.Controls.Add(Bar(accept, exit));
        (f.AcceptButton, f.CancelButton) = (accept, exit);
        f.Shown += (_, _) => { box.Select(0, 0); exit.Focus(); };
        return f.ShowDialog(owner) == DialogResult.OK;
    }

    public static string? Ask(Form owner, string title, string prompt, string initial, bool secret)
    {
        using var f = Make(owner, title, 520, 190, false);
        var label = new Label { Dock = DockStyle.Fill, Text = prompt };
        var box = new TextBox { Dock = DockStyle.Bottom, Text = initial, UseSystemPasswordChar = secret, AccessibleName = title };
        var ok = Btn("OK", DialogResult.OK);
        var cancel = Btn("Cancel", DialogResult.Cancel);
        f.Controls.Add(label);
        f.Controls.Add(box);
        f.Controls.Add(Bar(ok, cancel));
        (f.AcceptButton, f.CancelButton) = (ok, cancel);
        f.Shown += (_, _) => box.Focus();
        return f.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
    }

    /// <summary>Walks through the menu steps one at a time.</summary>
    public static (List<ChangeItem> Done, List<ChangeItem> Skipped) Guide(Form owner, List<ChangeItem> steps, Func<Task<bool>> openSettings)
    {
        var done = new List<ChangeItem>();
        var skipped = new List<ChangeItem>();
        for (var n = 0; n < steps.Count; n++)
        {
            var s = steps[n];
            using var f = Make(owner, $"On the TV: step {n + 1} of {steps.Count}", 600, 260, false);
            var head = new Label { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(owner.LogicalToDeviceUnits(570), 0), Font = new Font(owner.Font.FontFamily, 14f, FontStyle.Bold), Text = s.Label, Padding = new Padding(0, 0, 0, 8) };
            var body = new Label { Dock = DockStyle.Fill, Text = $"Use the TV remote:\n{s.Technical}{(s.Note.Length > 0 ? "\n\n" + s.Note : "")}" };
            var yes = Btn("&Done", DialogResult.Yes);
            var skip = Btn("&Skip", DialogResult.No);
            var stop = Btn("Finish later", DialogResult.Cancel);
            f.Controls.Add(body);
            f.Controls.Add(head);
            var open = Btn("&Open Settings on the TV", DialogResult.None);
            open.Click += async (_, _) =>
            {
                open.Enabled = false;
                try { open.Text = await openSettings() ? "Sent. Look at the TV" : "Not possible on this TV"; }
                catch (Exception ex) when (ex is TvException or IOException or TimeoutException) { open.Text = "Not possible: connection lost"; }
            };
            f.Controls.Add(Bar(open, yes, skip, stop));
            f.Shown += (_, _) => yes.Focus();
            (f.AcceptButton, f.CancelButton) = (yes, stop);
            var r = f.ShowDialog(owner);
            if (r == DialogResult.Yes) done.Add(s);
            else if (r == DialogResult.No) skipped.Add(s);
            else break;
        }
        return (done, skipped);
    }

    public static List<JournalEntry> PickUndo(Form owner, List<Run> runs)
    {
        using var f = Make(owner, "Undo", 640, 480);
        var pick = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Run to undo" };
        pick.Items.AddRange(runs.ToArray<object>());
        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true, AccessibleName = "Changes to undo" };
        list.Columns.Add("Change", owner.LogicalToDeviceUnits(400));
        list.Columns.Add("Recorded as", owner.LogicalToDeviceUnits(180));
        void Fill()
        {
            list.Items.Clear();
            foreach (var e in ((Run)pick.SelectedItem!).Entries.Where(e => e.Reversible && e.State is EntryState.Applied or EntryState.Pending && e.Reversible))
                list.Items.Add(new ListViewItem([e.Label, e.State == EntryState.Pending ? "Interrupted" : "Changed"]) { Tag = e, Checked = true });
        }
        pick.SelectedIndexChanged += (_, _) => Fill();
        pick.SelectedIndex = 0;
        var ok = Btn("&Undo ticked", DialogResult.OK);
        var cancel = Btn("Cancel", DialogResult.Cancel);
        f.Controls.Add(list);
        f.Controls.Add(pick);
        f.Controls.Add(Bar(ok, cancel));
        (f.AcceptButton, f.CancelButton) = (ok, cancel);
        return f.ShowDialog(owner) == DialogResult.OK ? list.CheckedItems.Cast<ListViewItem>().Select(i => (JournalEntry)i.Tag!).ToList() : [];
    }

    public static (string Vendor, string Format, bool Updates)? Export(Form owner, List<string> vendors, string current)
    {
        using var f = Make(owner, "Export blocklist", 480, 210, false);
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var vendor = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "TV brand" };
        vendor.Items.AddRange(vendors.ToArray<object>());
        vendor.SelectedItem = current;
        if (vendor.SelectedIndex < 0) vendor.SelectedIndex = 0;
        var format = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Format" };
        format.Items.AddRange(["Hosts file", "Pi-hole list", "AdGuard Home rules"]);
        format.SelectedIndex = 0;
        var updates = new CheckBox { Text = "Also block firmware &update servers", AutoSize = true };
        Label L(string t) => new() { Text = t, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 6) };
        grid.Controls.Add(L("TV brand"), 0, 0);
        grid.Controls.Add(vendor, 1, 0);
        grid.Controls.Add(L("Format"), 0, 1);
        grid.Controls.Add(format, 1, 1);
        grid.Controls.Add(updates, 1, 2);
        var ok = Btn("&Save...", DialogResult.OK);
        var cancel = Btn("Cancel", DialogResult.Cancel);
        f.Controls.Add(grid);
        f.Controls.Add(Bar(ok, cancel));
        (f.AcceptButton, f.CancelButton) = (ok, cancel);
        if (f.ShowDialog(owner) != DialogResult.OK) return null;
        return ((string)vendor.SelectedItem!, new[] { "hosts", "pihole", "adguard" }[format.SelectedIndex], updates.Checked);
    }
}
