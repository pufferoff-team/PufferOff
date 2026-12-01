using System.Reflection;
using System.Text.RegularExpressions;

namespace PufferOff.Core;

public sealed record PackageEntry(string Package, Category Category, Risk Risk, string Label, string Note, string Flags)
{
    public bool AppliesTo(DeviceInfo d)
    {
        foreach (var f in Flags.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (f.StartsWith("never:") && d.Tags.Contains(f[6..])) return false;
            if (f.StartsWith("only:") && !d.Tags.Contains(f[5..])) return false;
        }
        return true;
    }
}
public sealed record HostEntry(string Vendor, string Category, string Host);
public sealed record GuidedEntry(string Platform, Category Category, string Title, string Path, string Note);
public sealed record WebOsEntry(string Kind, string Id, Category Category, Risk Risk, string Label, string Note, string Value);

/// <summary>
/// The lists of what to change. They are embedded in the EXE; a file of the same name in a "catalog" folder
/// next to the EXE replaces the embedded one, so lists can be updated without a new build.
/// </summary>
public sealed class Catalog
{
    public Dictionary<string, PackageEntry> Packages { get; } = new(StringComparer.Ordinal);
    public List<HostEntry> Hosts { get; } = [];
    public List<GuidedEntry> Guided { get; } = [];
    public List<WebOsEntry> WebOs { get; } = [];
    readonly List<(Func<string, bool> Match, string Why)> _protected = [];

    public static readonly Regex PackageName = new(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+\z", RegexOptions.Compiled);
    public static readonly Regex HostName = new(@"^(?=.{4,253}\z)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,}\z", RegexOptions.Compiled);

    public static Catalog Load(string? overrideDir = null)
    {
        var c = new Catalog();
        foreach (var f in Rows("android.txt", 5, overrideDir))
        {
            if (!PackageName.IsMatch(f[0])) throw new FormatException($"android.txt: bad package name '{f[0]}'");
            var e = new PackageEntry(f[0], ParseCategory(f[1]), Enum.Parse<Risk>(f[2], true), f[3], f[4], f.Length > 5 ? f[5] : "");
            if (!c.Packages.TryAdd(f[0], e)) throw new FormatException($"android.txt: '{f[0]}' is listed twice");
        }
        // Patterns contain '|', so split at the last one only.
        foreach (var line in Lines("protected.txt", overrideDir))
        {
            var cut = line.LastIndexOf('|');
            var (what, why) = (line[..cut], line[(cut + 1)..]);
            if (what.StartsWith('^'))
            {
                var rx = new Regex(what, RegexOptions.Compiled);
                c._protected.Add((rx.IsMatch, why));
            }
            else c._protected.Add((p => p == what, why));
        }
        foreach (var f in Rows("hosts.txt", 3, overrideDir))
        {
            if (!HostName.IsMatch(f[2])) throw new FormatException($"hosts.txt: bad host '{f[2]}'");
            c.Hosts.Add(new HostEntry(f[0], f[1], f[2]));
        }
        foreach (var f in Rows("guided.txt", 4, overrideDir))
            c.Guided.Add(new GuidedEntry(f[0], ParseCategory(f[1]), f[2], f[3], f.Length > 4 ? f[4] : ""));
        foreach (var f in Rows("webos.txt", 7, overrideDir))
            c.WebOs.Add(new WebOsEntry(f[0], f[1], ParseCategory(f[2]), Enum.Parse<Risk>(f[3], true), f[4], f[5], f[6]));
        return c;
    }

    public string? WhyProtected(string package)
    {
        foreach (var (match, why) in _protected) if (match(package)) return why;
        return null;
    }

    public IEnumerable<string> BlockHosts(string vendor, Func<string, bool> category)
    {
        var keep = Hosts.Where(h => h.Category == "keep").Select(h => h.Host).ToHashSet();
        return Hosts.Where(h => h.Vendor == vendor && h.Category != "keep" && category(h.Category) && !keep.Contains(h.Host))
                    .Select(h => h.Host).Distinct();
    }

    public IEnumerable<ChangeItem> GuidedItems(string platform) => Guided.Where(g => g.Platform == platform).Select(g => new ChangeItem
    {
        Id = $"guided:{platform}:{g.Title}", Kind = "guided", Category = g.Category, Label = g.Title, Note = g.Note, Technical = g.Path,
    });

    static Category ParseCategory(string s) => Enum.Parse<Category>(s, true);

    static IEnumerable<string[]> Rows(string file, int min, string? dir)
    {
        foreach (var line in Lines(file, dir))
        {
            var f = line.Split('|').Select(x => x.Trim()).ToArray();
            if (f.Length < min) throw new FormatException($"{file}: expected {min} columns in '{line}'");
            yield return f;
        }
    }

    static IEnumerable<string> Lines(string file, string? dir)
    {
        string text;
        var local = dir is null ? null : Path.Combine(dir, file);
        if (local != null && File.Exists(local)) text = File.ReadAllText(local);
        else
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("catalog." + file)
                ?? throw new InvalidOperationException("missing embedded " + file);
            text = new StreamReader(s).ReadToEnd();
        }
        return text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#');
    }
}
