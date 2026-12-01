using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace PufferOff.Core.Transport;

/// <summary>
/// Samsung's device bridge (port 26101), spoken directly so Tizen Studio is not needed.
/// The wire format is the ADB one: CNXN / OPEN / OKAY / WRTE / CLSE packets with a 24-byte header.
/// </summary>
public sealed class Sdb : IDisposable
{
    const uint Cnxn = 0x4e584e43, Open = 0x4e45504f, Okay = 0x59414b4f, Clse = 0x45534c43, Wrte = 0x45545257, Auth = 0x48545541;
    const int MaxData = 4096;
    readonly TcpClient _tcp = new() { NoDelay = true };
    NetworkStream _s = null!;
    uint _nextId = 1;
    public string Banner { get; private set; } = "";

    public static async Task<Sdb> ConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        var sdb = new Sdb();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await sdb._tcp.ConnectAsync(host, port, cts.Token);
                sdb._s = sdb._tcp.GetStream();
                await sdb.SendAsync(Cnxn, 0x01000000, MaxData, Encoding.ASCII.GetBytes("host::\0"), cts.Token);
                var (cmd, _, _, data) = await sdb.ReadAsync(cts.Token);
                if (cmd == Auth) throw new TvException("The TV asked for key authentication, which this app does not support.");
                if (cmd != Cnxn) throw new TvException("Port 26101 answered, but not with the Samsung debug protocol.");
                sdb.Banner = Encoding.UTF8.GetString(data).TrimEnd('\0');
                return sdb;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TvException("No answer on the debug port in time."); }
            catch (EndOfStreamException) { throw new TvException(ClosedHint(host, port)); }
            // Being cut off before the first answer comes as a reset or as an orderly close; both mean the same here.
            catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted }) { throw new TvException(ClosedHint(host, port), ex); }
            catch (IOException ex) { throw new TvException("The debug connection broke: " + ex.Message, ex); }
            catch (SocketException ex) { throw new TvException("Debug port closed: " + ex.Message, ex); }
        }
        catch { sdb.Dispose(); throw; }
    }

    /// <summary>A TV takes one debug client at a time, so look for another one on this PC before blaming the TV's settings.</summary>
    static string ClosedHint(string host, int port)
    {
        var busy = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
            .Any(c => c.State == System.Net.NetworkInformation.TcpState.Established && c.RemoteEndPoint.Port == port && c.RemoteEndPoint.Address.ToString() == host);
        return busy
            ? "The TV closed the debug connection because another program on this PC is already using it, for example sdb from Tizen Studio. Close that program or its connection, then try again."
            : "The TV closed the debug connection. Either its Host PC IP is not this PC, or another device is already connected.";
    }

    /// <summary>Runs one service such as "capability:" or "shell:0 applist" and returns everything it printed.</summary>
    public async Task<string> ServiceAsync(string service, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var id = _nextId++;
        var buf = new MemoryStream();
        try
        {
            await SendAsync(Open, id, 0, Encoding.UTF8.GetBytes(service + "\0"), cts.Token);
            uint remote = 0;
            while (true)
            {
                var (cmd, a0, a1, data) = await ReadAsync(cts.Token);
                if (a1 != id) continue; // Left over from an earlier stream.
                if (cmd == Okay) remote = a0;
                else if (cmd == Wrte) { remote = a0; buf.Write(data); await SendAsync(Okay, id, remote, [], cts.Token); }
                else if (cmd == Clse)
                {
                    if (remote == 0) throw new TvException("The TV refused the service.");
                    await SendAsync(Clse, id, remote, [], cts.Token);
                    return Encoding.UTF8.GetString(buf.ToArray());
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Some services (for example debugging a native app) never end. The stream cannot be trusted afterwards.
            throw new TimeoutException(buf.Length > 0 ? "No end of output. Got: " + Encoding.UTF8.GetString(buf.ToArray()).Trim() : "No answer in time");
        }
        catch (EndOfStreamException ex) { throw new TvLostException("The TV closed the debug connection.", ex); }
        catch (IOException ex) { throw new TvLostException("The debug connection broke: " + ex.Message, ex); }
    }

    public Task<string> ShellAsync(string command, TimeSpan timeout, CancellationToken ct) => ServiceAsync("shell:0 " + command, timeout, ct);

    public async Task<Dictionary<string, string>> CapabilityAsync(CancellationToken ct)
    {
        var raw = await ServiceAsync("capability:", TimeSpan.FromSeconds(10), ct);
        return ParseCapability(raw);
    }

    /// <summary>"key:value" lines behind a binary length prefix.</summary>
    public static Dictionary<string, string> ParseCapability(string raw)
    {
        var d = new Dictionary<string, string>();
        foreach (var line in raw.Split('\n'))
        {
            var t = line.Trim().TrimStart('\0');
            var cut = t.IndexOf(':');
            if (cut <= 0) continue;
            var key = new string(t[..cut].Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray());
            // The prefix bytes can be printable and stick to the first key.
            var known = key.EndsWith("secure_protocol", StringComparison.Ordinal) ? "secure_protocol" : key;
            if (known.Length > 0) d[known] = t[(cut + 1)..].Trim();
        }
        return d;
    }

    /// <summary>Asks for a file. Returns null when the TV sends it, or the TV's refusal.</summary>
    public async Task<string?> PullRefusalAsync(string remotePath, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var id = _nextId++;
        try
        {
            await SendAsync(Open, id, 0, "sync:\0"u8.ToArray(), cts.Token);
            while (true)
            {
                var (cmd, a0, a1, data) = await ReadAsync(cts.Token);
                if (a1 != id) continue;
                if (cmd == Clse) return "The TV closed the request";
                if (cmd == Okay && data.Length == 0 && _pullSent != id)
                {
                    _pullSent = id;
                    var path = Encoding.UTF8.GetBytes(remotePath);
                    var req = new byte[8 + path.Length];
                    "RECV"u8.CopyTo(req);
                    BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(4), (uint)path.Length);
                    path.CopyTo(req, 8);
                    await SendAsync(Wrte, id, a0, req, cts.Token);
                }
                else if (cmd == Wrte)
                {
                    await SendAsync(Okay, id, a0, [], cts.Token);
                    var ok = Encoding.ASCII.GetString(data, 0, Math.Min(4, data.Length)) == "DATA";
                    return ok ? null : Encoding.UTF8.GetString(data[Math.Min(8, data.Length)..]).Trim();
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "No answer in time"; }
        catch (Exception ex) when (ex is IOException or EndOfStreamException) { return "The TV closed the connection"; }
    }

    uint _pullSent;

    /// <summary>Copies a file to the one folder Samsung lets a PC write to.</summary>
    public async Task PushAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct)
    {
        var id = _nextId++;
        uint remote = 0;
        async Task<byte[]> Wait(uint want, CancellationToken t)
        {
            while (true)
            {
                var (cmd, a0, a1, data) = await ReadAsync(t);
                if (a1 != id) continue;
                if (cmd == Clse) throw new TvException("The TV closed the file transfer.");
                if (cmd == Okay && want == Okay) { remote = a0; return []; }
                if (cmd == Wrte)
                {
                    await SendAsync(Okay, id, remote, [], t);
                    if (want == Wrte) return data;
                    if (Encoding.ASCII.GetString(data, 0, Math.Min(4, data.Length)) == "FAIL") throw new TvException("File refused: " + Encoding.UTF8.GetString(data[Math.Min(8, data.Length)..]));
                }
            }
        }
        async Task Write(byte[] data, CancellationToken t) { await SendAsync(Wrte, id, remote, data, t); await Wait(Okay, t); }
        static byte[] Packet(string tag, uint n, byte[]? body = null)
        {
            var b = new byte[8 + (body?.Length ?? 0)];
            Encoding.ASCII.GetBytes(tag, b);
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), n);
            body?.CopyTo(b, 8);
            return b;
        }
        try
        {
            await SendAsync(Open, id, 0, "sync:\0"u8.ToArray(), ct);
            await Wait(Okay, ct);
            var spec = Encoding.UTF8.GetBytes(remotePath + ",33261");
            await Write(Packet("SEND", (uint)spec.Length, spec), ct);
            await using var f = File.OpenRead(localPath);
            var chunk = new byte[MaxData - 8];
            long sent = 0;
            int n;
            while ((n = await f.ReadAsync(chunk, ct)) > 0)
            {
                await Write(Packet("DATA", (uint)n, chunk[..n]), ct);
                progress?.Report(sent += n);
            }
            await SendAsync(Wrte, id, remote, Packet("DONE", (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ct);
            var reply = await Wait(Wrte, ct);
            if (Encoding.ASCII.GetString(reply, 0, Math.Min(4, reply.Length)) != "OKAY")
                throw new TvException("File refused: " + Encoding.UTF8.GetString(reply).Trim());
            await SendAsync(Clse, id, remote, [], ct);
        }
        catch (EndOfStreamException ex) { throw new TvLostException("The TV closed the connection during the file transfer.", ex); }
    }

    async Task SendAsync(uint cmd, uint a0, uint a1, byte[] data, CancellationToken ct)
    {
        var b = new byte[24 + data.Length];
        uint sum = 0;
        foreach (var x in data) sum += x;
        uint[] h = [cmd, a0, a1, (uint)data.Length, sum, cmd ^ 0xffffffff];
        for (var i = 0; i < 6; i++) BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(i * 4), h[i]);
        data.CopyTo(b, 24);
        await _s.WriteAsync(b, ct);
    }

    async Task<(uint Cmd, uint A0, uint A1, byte[] Data)> ReadAsync(CancellationToken ct)
    {
        var h = new byte[24];
        await _s.ReadExactlyAsync(h, ct);
        uint U(int i) => BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(i * 4));
        if ((U(0) ^ 0xffffffff) != U(5)) throw new IOException("not a debug-protocol packet");
        var len = U(3);
        if (len > 1 << 20) throw new IOException("packet too large");
        var data = new byte[len];
        await _s.ReadExactlyAsync(data, ct);
        return (U(0), U(1), U(2), data);
    }

    public void Dispose() => _tcp.Dispose();
}
