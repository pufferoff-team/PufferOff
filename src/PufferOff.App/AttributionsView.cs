using System.ComponentModel;
using System.Diagnostics;
using PufferOff.Core;

namespace PufferOff.App;

/// <summary>Everyone PufferOff builds on, with links to the real projects and their license texts.</summary>
sealed class AttributionsView : Panel
{
    public AttributionsView(Font font, Form owner)
    {
        Padding = new Padding(6);
        AutoScroll = true;
        var bold = new Font(font, FontStyle.Bold);
        var head = new Font(font.FontFamily, font.Size + 3, FontStyle.Bold);
        var list = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1 };
        list.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        Label Line(string text, Font f, Padding margin) => new() { Text = text, Font = f, AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = margin };
        void Add(TableLayoutPanel to, Control c) { to.RowStyles.Add(new RowStyle(SizeType.AutoSize)); to.Controls.Add(c); }

        var data = Attributions.Load();
        Add(list, Line(data.Intro, font, new Padding(4, 4, 4, 8)));
        foreach (var s in data.Sections)
        {
            Add(list, Line(s.Title, head, new Padding(4, 12, 4, 2)));
            if (s.Note.Length > 0) Add(list, Line(s.Note, font, new Padding(4, 0, 4, 6)));
            foreach (var e in s.Entries)
            {
                var card = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Anchor = AnchorStyles.Left | AnchorStyles.Right, CellBorderStyle = TableLayoutPanelCellBorderStyle.None, BorderStyle = BorderStyle.FixedSingle, Padding = new Padding(8), Margin = new Padding(4) };
                card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                Add(card, Line(e.Name, bold, new Padding(2)));
                Add(card, Line($"By {e.By}.  License: {e.License}.", font, new Padding(2)));
                Add(card, Line(e.UsedFor, font, new Padding(2)));
                foreach (var url in e.Links)
                {
                    if (Attributions.WebLink(url) is not { } link) continue;
                    // The address itself is the link text, so what opens is never a surprise.
                    var l = new LinkLabel { Text = url, AutoSize = true, UseMnemonic = false, Anchor = AnchorStyles.Left, Margin = new Padding(2), AccessibleName = $"Open {e.Name}: {url}", LinkColor = LinkColour, ActiveLinkColor = LinkColour, VisitedLinkColor = LinkColour };
                    l.LinkClicked += (_, _) => Open(owner, link);
                    Add(card, l);
                }
                if (e.LicenseFile is { } file)
                {
                    var l = new LinkLabel { Text = "Show license text", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(2), AccessibleName = "Show license text: " + e.Name, LinkColor = LinkColour, ActiveLinkColor = LinkColour, VisitedLinkColor = LinkColour };
                    l.LinkClicked += (_, _) => Dialogs.Text(owner, $"{e.Name}: license", Attributions.LicenseText(file).Replace("\r", "").Replace("\n", "\r\n"));
                    Add(card, l);
                }
                Add(list, card);
            }
        }
        Add(list, Line($"Links checked {data.Checked}.", font, new Padding(4, 10, 4, 8)));
        Controls.Add(list);
    }

    public static Color LinkColour => Application.IsDarkModeEnabled ? Color.FromArgb(120, 185, 255) : Color.FromArgb(0, 80, 170);

    static void Open(Form owner, Uri link)
    {
        try { Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException) { MessageBox.Show(owner, $"Could not open {link.AbsoluteUri}\n\n{ex.Message}", owner.Text, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }
}
