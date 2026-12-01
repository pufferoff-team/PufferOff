using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace PufferOff.Core.Transport;

public interface IRemoteShell : IDisposable
{
    string User { get; }
    Task<ExecResult> RunAsync(string command, CancellationToken ct, int seconds = 20);
}

public sealed class Ssh : IRemoteShell
{
    readonly SshClient _c;
    public string User { get; }
    /// <summary>SHA-256 of the key the TV presented, so a different device on the same address is noticed.</summary>
    public string HostKey { get; private set; } = "";

    Ssh(SshClient c, string user) { _c = c; User = user; }

    public static async Task<Ssh> ConnectAsync(string host, int port, string user, AuthenticationMethod auth, string expectedHostKey, CancellationToken ct)
    {
        var client = new SshClient(new ConnectionInfo(host, port, user, auth) { Timeout = TimeSpan.FromSeconds(8) });
        var s = new Ssh(client, user);
        client.HostKeyReceived += (_, e) =>
        {
            s.HostKey = Convert.ToHexString(SHA256.HashData(e.HostKey));
            e.CanTrust = expectedHostKey.Length == 0 || expectedHostKey == s.HostKey;
        };
        try { await client.ConnectAsync(ct); return s; }
        catch (Exception ex) when (ex is SshException or System.Net.Sockets.SocketException or IOException)
        {
            client.Dispose();
            if (expectedHostKey.Length > 0 && s.HostKey.Length > 0 && s.HostKey != expectedHostKey)
                throw new TvException("The SSH key of this TV changed since last time. Forget the saved TV first if you reset or replaced it.", ex);
            throw new TvException("SSH: " + ex.Message, ex);
        }
    }

    public static AuthenticationMethod Password(string user, string password) => new PasswordAuthenticationMethod(user, password);

    public static AuthenticationMethod Key(string user, Stream key, string? passphrase) =>
        new PrivateKeyAuthenticationMethod(user, string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(key) : new PrivateKeyFile(key, passphrase));

    public async Task<ExecResult> RunAsync(string command, CancellationToken ct, int seconds = 20)
    {
        using var cmd = _c.CreateCommand(command);
        cmd.CommandTimeout = TimeSpan.FromSeconds(seconds);
        try
        {
            await cmd.ExecuteAsync(ct);
            return new ExecResult(cmd.ExitStatus ?? -1, cmd.Result, cmd.Error);
        }
        catch (SshOperationTimeoutException ex) { throw new TvException($"No answer in {seconds} seconds", ex); }
        catch (Exception ex) when (ex is SshException or IOException or ObjectDisposedException) { throw new TvLostException("SSH connection lost: " + ex.Message, ex); }
    }

    public void Dispose() => _c.Dispose();
}
