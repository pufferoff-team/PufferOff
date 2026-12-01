using System.Diagnostics;
using System.Text;

namespace PufferOff.Core.Transport;

public sealed record ExecResult(int Code, string Out, string Err)
{
    public string All => (Out + "\n" + Err).Trim();
}

/// <summary>Thin wrapper over Google's adb.exe. Arguments are passed as a list, never through a Windows shell.</summary>
public sealed class Adb(string exe)
{
    public string Exe => exe;

    /// <summary>Looks beside the app, on PATH and in the usual SDK folder.</summary>
    public static string? Find(string? configured = null)
    {
        var tries = new List<string?> { configured, Path.Combine(AppContext.BaseDirectory, "adb.exe"), Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe") };
        tries.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(p => p.Trim().Length > 0)
            .Select(p => Path.Combine(p.Trim().Trim('"'), "adb.exe")));
        tries.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe"));
        // A relative PATH entry could pick up an adb.exe planted in the current folder.
        return tries.FirstOrDefault(t => !string.IsNullOrEmpty(t) && Path.IsPathFullyQualified(t) && File.Exists(t));
    }

    public async Task<ExecResult> RunAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new TvException("adb did not start");
        p.StandardInput.Close();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var so = new StringBuilder();
        var se = new StringBuilder();
        // The adb server inherits these pipes when this call starts it, so waiting for end-of-stream could hang. Read until exit instead.
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (so) so.Append(e.Data).Append('\n'); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (se) se.Append(e.Data).Append('\n'); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try
        {
            // WaitForExitAsync also waits for end-of-stream on the pipes, which a freshly started adb server may hold open.
            while (!p.HasExited) await Task.Delay(15, cts.Token);
            var drained = Task.Run(() => p.WaitForExit(), CancellationToken.None);
            await Task.WhenAny(drained, Task.Delay(1500, CancellationToken.None));
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(false); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"adb did not answer within {timeout.TotalSeconds:0} seconds");
        }
        string o, r;
        lock (so) o = so.ToString();
        lock (se) r = se.ToString();
        return new ExecResult(p.ExitCode, o.Replace("\r", ""), r.Replace("\r", ""));
    }

    public Task<ExecResult> RunAsync(TimeSpan timeout, CancellationToken ct, params string[] args) => RunAsync(args, timeout, ct);

    public async Task<List<(string Serial, string State, string Text)>> DevicesAsync(CancellationToken ct)
    {
        var r = await RunAsync(TimeSpan.FromSeconds(20), ct, "devices", "-l");
        var list = new List<(string, string, string)>();
        foreach (var line in r.Out.Split('\n').Skip(1))
        {
            var f = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length >= 2 && !line.StartsWith('*')) list.Add((f[0], f[1], f.Length > 2 ? f[2] : ""));
        }
        return list;
    }

    public async Task<string> ConnectAsync(string hostPort, CancellationToken ct)
    {
        var r = await RunAsync(TimeSpan.FromSeconds(30), ct, "connect", hostPort);
        if (!r.All.Contains("connected to", StringComparison.OrdinalIgnoreCase) || r.All.Contains("failed", StringComparison.OrdinalIgnoreCase))
            throw new TvException("adb could not connect: " + r.All);
        for (var i = 0; i < 30; i++)
        {
            var d = (await DevicesAsync(ct)).FirstOrDefault(x => x.Serial == hostPort);
            if (d.State == "device") return hostPort;
            if (d.State == "unauthorized" && i == 29)
                throw new TvException("The TV is waiting for you to accept \"Allow USB debugging?\" on its screen. Accept it, then connect again.");
            await Task.Delay(1000, ct);
        }
        throw new TvException("The TV did not become ready. Check the TV screen for a debugging prompt.");
    }

    public async Task<string> PairAsync(string hostPort, string code, CancellationToken ct)
    {
        var r = await RunAsync(TimeSpan.FromSeconds(40), ct, "pair", hostPort, code);
        if (!r.All.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase)) throw new TvException("Pairing failed: " + r.All);
        return r.Out.Trim();
    }

    public AdbShell Shell(string serial) => new(this, serial);
}

public sealed class AdbShell(Adb adb, string serial)
{
    public string Serial => serial;
    public bool OverNetwork => serial.Contains(':') || serial.Contains("._adb");

    public async Task<ExecResult> TryAsync(string command, CancellationToken ct, int seconds = 30)
    {
        ExecResult r;
        try { r = await adb.RunAsync(TimeSpan.FromSeconds(seconds), ct, "-s", serial, "shell", command); }
        catch (TimeoutException ex) { throw new TvLostException(ex.Message, ex); }
        var e = r.Err;
        if (r.Code != 0 && (e.Contains("not found", StringComparison.Ordinal) && e.Contains("device", StringComparison.Ordinal) && e.StartsWith("error:", StringComparison.Ordinal)
            || e.Contains("device offline") || e.Contains("no devices/emulators") || e.Contains("device unauthorized") || e.Contains("error: closed")))
            throw new TvLostException(e.Trim());
        return r;
    }

    public async Task<string> OutAsync(string command, CancellationToken ct, int seconds = 30) => (await TryAsync(command, ct, seconds)).Out.Trim();

    public Task<ExecResult> InstallAsync(string apk, CancellationToken ct) => adb.RunAsync(TimeSpan.FromMinutes(5), ct, "-s", serial, "install", "-r", apk);

    public Task<ExecResult> InstallManyAsync(IReadOnlyList<string> apks, CancellationToken ct) => apks.Count == 1 ? InstallAsync(apks[0], ct)
        : adb.RunAsync(["-s", serial, "install-multiple", "-r", .. apks], TimeSpan.FromMinutes(5), ct);

    public Task<ExecResult> PullAsync(string remote, string local, CancellationToken ct) => adb.RunAsync(TimeSpan.FromMinutes(5), ct, "-s", serial, "pull", remote, local);

    public Task<ExecResult> PushAsync(string local, string remote, CancellationToken ct) => adb.RunAsync(TimeSpan.FromMinutes(5), ct, "-s", serial, "push", local, remote);

    /// <summary>Quotes one value for the TV's shell.</summary>
    public static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";
}
