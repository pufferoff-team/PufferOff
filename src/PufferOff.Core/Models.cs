namespace PufferOff.Core;

public enum Platform { Unknown, AndroidTv, FireTv, Samsung, LgWebOs, Roku, Vizio, Vidaa, Vega }

public enum Category { Ads, Acr, Telemetry, Network, Voice, Cast, Preload, Streaming, Home, Speed, Connectivity, Updates, Other }

public enum Risk { Safe, Caution, Expert }

public enum Outcome { Done, AlreadyDone, Refused, Failed, Skipped, Unverified, NeedsUser }

public enum ProbeResult { Works, Blocked, NotTested, Uncertain, Info }

public static class Names
{
    public static string Of(Category c) => c switch
    {
        Category.Ads => "Ads and promotions",
        Category.Acr => "ACR (screen recognition)",
        Category.Telemetry => "Telemetry and diagnostics",
        Category.Network => "Network blocking",
        Category.Voice => "Voice and microphone",
        Category.Cast => "Casting and phone control",
        Category.Preload => "Preinstalled extras",
        Category.Streaming => "Streaming and user apps",
        Category.Home => "Home screen",
        Category.Speed => "Speed",
        Category.Connectivity => "Secure connections",
        Category.Updates => "Firmware updates",
        _ => "Unlisted system apps",
    };

    public static string Of(Platform p) => p switch
    {
        Platform.AndroidTv => "Android TV / Google TV",
        Platform.FireTv => "Amazon Fire TV",
        Platform.Samsung => "Samsung Tizen",
        Platform.LgWebOs => "LG webOS",
        Platform.Roku => "Roku",
        Platform.Vizio => "Vizio SmartCast",
        Platform.Vidaa => "Hisense VIDAA",
        Platform.Vega => "Amazon Vega OS",
        _ => "Unknown",
    };

    public static string Of(Outcome o) => o switch
    {
        Outcome.Done => "Done",
        Outcome.AlreadyDone => "Already done",
        Outcome.Refused => "Refused by the TV",
        Outcome.Failed => "Failed",
        Outcome.Skipped => "Skipped",
        Outcome.Unverified => "Sent, could not verify",
        _ => "For you to do on the TV",
    };

    public static string Of(ProbeResult r) => r switch
    {
        ProbeResult.Works => "Works",
        ProbeResult.Blocked => "Does not work",
        ProbeResult.NotTested => "Not tested",
        ProbeResult.Uncertain => "Unclear",
        _ => "Info",
    };
}

/// <summary>One thing the user can tick.</summary>
public sealed class ChangeItem
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required Category Category { get; init; }
    public required string Label { get; init; }
    public Risk Risk { get; init; } = Risk.Safe;
    public string Note { get; init; } = "";
    /// <summary>What exactly will be sent to the TV, or the menu path for guided steps.</summary>
    public string Technical { get; init; } = "";
    public string Value { get; init; } = "";
    /// <summary>Items sharing a group are alternatives: at most one may be ticked.</summary>
    public string? Group { get; init; }
    public bool Available { get; set; } = true;
    public string? WhyNot { get; set; }
    public bool AlreadyDone { get; set; }
    public bool Guided => Kind == "guided";
    /// <summary>False when the change cannot be reversed from the PC.</summary>
    public bool Reversible { get; init; } = true;
    /// <summary>Presets never tick this item, whatever its risk.</summary>
    public bool OptInOnly { get; init; }
}

public sealed record ItemResult(Outcome Outcome, string Message);

public sealed record Probe(string Method, ProbeResult Result, string Evidence);

public sealed record DeviceFact(string Name, string Value);

public sealed class DeviceInfo
{
    public Platform Platform { get; set; }
    public string Address { get; set; } = "";
    public string Name { get; set; } = "";
    public string Maker { get; set; } = "";
    public string Model { get; set; } = "";
    public string Os { get; set; } = "";
    /// <summary>Stable key for the undo journal.</summary>
    public string Key { get; set; } = "";
    public List<DeviceFact> Facts { get; } = [];
    public HashSet<string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
    public override string ToString() => $"{(Name.Length > 0 ? Name : Model)}  ({Names.Of(Platform)}, {Address})";
}

public enum RemovalMethod { Disable, RemoveForUser }

public sealed class PlanOptions
{
    public RemovalMethod Removal { get; set; } = RemovalMethod.Disable;
    public bool ShowUnlisted { get; set; }
}

public class TvException(string message, Exception? inner = null) : Exception(message, inner);
/// <summary>The link to the TV is gone, so the rest of a run must not continue.</summary>
public sealed class TvLostException(string message, Exception? inner = null) : TvException(message, inner);

public interface IUi
{
    void Log(string line);
    /// <summary>Asks for text such as a pairing code. Null means cancelled.</summary>
    Task<string?> AskAsync(string title, string prompt, string initial = "", bool secret = false);
    Task<bool> ConfirmAsync(string title, string text);
}

public interface IDriver : IAsyncDisposable
{
    DeviceInfo Device { get; }
    Task ConnectAsync(CancellationToken ct);
    /// <summary>Tests what this TV accepts. active = also run reversible write tests.</summary>
    Task<List<Probe>> ProbeAsync(bool active, CancellationToken ct);
    Task<List<ChangeItem>> PlanAsync(PlanOptions options, CancellationToken ct);
    Task<ItemResult> ApplyAsync(ChangeItem item, JournalEntry entry, PlanOptions options, CancellationToken ct);
    Task<ItemResult> UndoAsync(JournalEntry entry, CancellationToken ct);
    /// <summary>Reads the TV again after a run. Returns the ids of items that are not in the wanted state.</summary>
    Task<List<string>> VerifyAsync(IReadOnlyList<ChangeItem> done, CancellationToken ct);
    /// <summary>Opens the TV's own settings screen for a menu step. False when this TV offers no way.</summary>
    Task<bool> OpenSettingsAsync(CancellationToken ct) => Task.FromResult(false);
}
