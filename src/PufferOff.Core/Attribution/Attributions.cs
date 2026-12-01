using System.Reflection;
using System.Text.Json;

namespace PufferOff.Core;

public sealed record AttributionEntry(string Name, string By, string License, string Url, string? Site, string? LicenseFile, string UsedFor)
{
    /// <summary>The project page first, then its own website when it has one.</summary>
    public IEnumerable<string> Links => Site is null ? [Url] : [Url, Site];
}

public sealed record AttributionSection(string Title, string Note, IReadOnlyList<AttributionEntry> Entries);

public sealed record AttributionList(string Checked, string Intro, IReadOnlyList<AttributionSection> Sections);

/// <summary>The people and projects PufferOff builds on. Data is in attributions.json.</summary>
public static class Attributions
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static AttributionList Load() => JsonSerializer.Deserialize<AttributionList>(Read("attribution.attributions.json"), Json)
        ?? throw new InvalidOperationException("attributions.json is empty");

    public static string LicenseText(string file) => Read("license." + file);

    /// <summary>Only plain https addresses are ever opened.</summary>
    public static Uri? WebLink(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.UserInfo.Length == 0 && u.IsDefaultPort ? u : null;

    static string Read(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new FileNotFoundException("Missing resource " + name);
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
