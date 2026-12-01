using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace PufferOff.Core.Transport;

public static class Net
{
    /// <summary>TVs use self-signed certificates, so these clients accept any. They only ever talk to the TV's own address.</summary>
    public static HttpClient TvHttp(int seconds = 10) => new(new SocketsHttpHandler
    {
        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true }, AllowAutoRedirect = false, UseProxy = false,
        // A TV whose Wi-Fi is dozing has been seen to take over 3 seconds for the first packet.
        ConnectTimeout = TimeSpan.FromSeconds(7),
    })
    { Timeout = TimeSpan.FromSeconds(seconds), MaxResponseContentBufferSize = 4 << 20 };

    public static async Task<bool> PortOpenAsync(string host, int port, int ms, CancellationToken ct)
    {
        using var c = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ms);
        try { await c.ConnectAsync(host, port, cts.Token); return true; }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { ct.ThrowIfCancellationRequested(); return false; }
    }

    public static async Task<JsonElement?> GetJsonAsync(string url, CancellationToken ct, int seconds = 10)
    {
        // Only a timeout is worth a second try: a dozing TV answers then, a closed port will not.
        for (var i = 0; i < 2; i++)
        {
            using var h = TvHttp(seconds);
            try
            {
                var text = await h.GetStringAsync(url, ct);
                return JsonDocument.Parse(text).RootElement.Clone();
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException) { return null; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return null;
    }

    public static string Str(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString() : "";

    public static async Task<XElement?> GetXmlAsync(string url, CancellationToken ct)
    {
        using var h = TvHttp();
        try { return XElement.Parse(await h.GetStringAsync(url, ct)); }
        catch (Exception ex) when (ex is HttpRequestException or XmlException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    public static async Task<(int Code, JsonElement? Body)> SendJsonAsync(HttpMethod m, string url, object? body, string? auth, CancellationToken ct)
    {
        using var h = TvHttp(10);
        using var req = new HttpRequestMessage(m, url);
        if (auth != null) req.Headers.TryAddWithoutValidation("AUTH", auth);
        if (body != null)
        {
            req.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        using var res = await h.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        try { return ((int)res.StatusCode, JsonDocument.Parse(text).RootElement.Clone()); }
        catch (JsonException) { return ((int)res.StatusCode, null); }
    }
}

public sealed record Found(string Address, Platform Platform, string Name, string Model, string Hint);

/// <summary>Finds TVs on the local network. Runs only when the user asks for it.</summary>
public static class Discovery
{
    static readonly (int Port, Platform Platform)[] Ports =
        [(8001, Platform.Samsung), (3000, Platform.LgWebOs), (3001, Platform.LgWebOs), (8060, Platform.Roku), (7345, Platform.Vizio), (5555, Platform.AndroidTv)];

    public static async Task<List<Found>> ScanAsync(IUi ui, CancellationToken ct)
    {
        var found = new Dictionary<string, Found>();
        var hosts = LocalHosts().ToList();
        ui.Log($"Looking for TVs on {hosts.Count} local addresses...");
        using var gate = new SemaphoreSlim(128);
        // The quick pass also wakes dozing TVs; the patient pass then catches them.
        foreach (var ms in new[] { 400, 2500 })
        {
            await Task.WhenAll(hosts.Where(h => !found.ContainsKey(h)).ToList().Select(async ip =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var f = await IdentifyAsync(ip, ms, ct);
                    if (f != null) lock (found) found[ip] = f;
                }
                finally { gate.Release(); }
            }));
        }
        return found.Values.OrderBy(f => f.Address, StringComparer.Ordinal).ToList();
    }

    /// <summary>Works out what kind of TV answers at an address, using only reads.</summary>
    public static async Task<Found?> IdentifyAsync(string ip, int ms, CancellationToken ct)
    {
        var open = await Task.WhenAll(Ports.Select(async p => (p.Port, p.Platform, Open: await Net.PortOpenAsync(ip, p.Port, ms, ct))));
        bool Is(int port) => open.Any(o => o.Port == port && o.Open);
        if (Is(8001))
        {
            var j = await Net.GetJsonAsync($"http://{Host(ip)}:8001/api/v2/", ct);
            if (j?.ValueKind == JsonValueKind.Object && j.Value.TryGetProperty("device", out var d) && d.Str("type").Contains("Samsung", StringComparison.OrdinalIgnoreCase))
                return new Found(ip, Platform.Samsung, j.Value.Str("name"), d.Str("modelName"), "Samsung REST API");
        }
        if (Is(8060))
        {
            var x = await Net.GetXmlAsync($"http://{Host(ip)}:8060/query/device-info", ct);
            if (x != null) return new Found(ip, Platform.Roku, x.Element("user-device-name")?.Value ?? "", x.Element("model-name")?.Value ?? "", "Roku ECP");
        }
        if (Is(7345)) return new Found(ip, Platform.Vizio, "", "", "SmartCast port 7345");
        // Port 5555 is Android. Some Android TVs also open 3000, so LG needs both of its ports and no 5555.
        if (Is(3000) && Is(3001) && !Is(5555)) return new Found(ip, Platform.LgWebOs, "", "", "SSAP ports 3000 and 3001");
        if (Is(3001) && !Is(5555)) return new Found(ip, Platform.LgWebOs, "", "", "SSAP port 3001");
        // Older LG sets open only 3000, where they answer "Hello world". Other software uses that port too, so the answer decides.
        if (Is(3000) && !Is(5555) && await IsLgGreetingAsync(ip, ct)) return new Found(ip, Platform.LgWebOs, "", "", "SSAP port 3000");
        if (Is(5555)) return new Found(ip, Platform.AndroidTv, "", "", "ADB port 5555");
        return null;
    }

    /// <summary>This PC's own address on the way to the TV. Sends nothing.</summary>
    public static string LocalAddressFor(string ip)
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(ip, 9);
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or NotSupportedException) { return ""; }
    }

    /// <summary>A hint when this PC and the TV are plainly on different home networks, for example after the PC switched Wi-Fi.</summary>
    public static string? OtherNetworkHint(string ip, string? local = null)
    {
        local ??= LocalAddressFor(ip);
        if (!IPAddress.TryParse(ip, out var a) || !IPAddress.TryParse(local, out var b) || a.AddressFamily != AddressFamily.InterNetwork || b.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(a)) return null;
        var (x, y) = (a.GetAddressBytes(), b.GetAddressBytes());
        return x.AsSpan(0, 3).SequenceEqual(y.AsSpan(0, 3)) ? null : $"This PC is {local}, which looks like a different network from {ip}. Check that the PC has not switched to another Wi-Fi.";
    }

    /// <summary>For an address the user typed: worth waiting for, and worth a second try.</summary>
    public static async Task<Found?> IdentifyPatientlyAsync(string ip, CancellationToken ct)
    {
        for (var i = 0; i < 3; i++)
            if (await IdentifyAsync(ip, 4500, ct) is { } f) return f;
        return null;
    }

    static async Task<bool> IsLgGreetingAsync(string ip, CancellationToken ct)
    {
        using var h = Net.TvHttp(3);
        try { return (await h.GetStringAsync($"http://{Host(ip)}:3000/", ct)).Trim().Equals("Hello world", StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }

    public static string Host(string ip) => ip.Contains(':') ? $"[{ip}]" : ip;

    static IEnumerable<string> LocalHosts()
    {
        var done = new HashSet<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            var p = nic.GetIPProperties();
            if (!p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
            foreach (var a in p.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                var b = a.Address.GetAddressBytes();
                if (b[0] == 169) continue;
                // Home networks are scanned as a /24 whatever the mask says, to keep the scan short.
                for (var i = 1; i < 255; i++)
                {
                    var ip = $"{b[0]}.{b[1]}.{b[2]}.{i}";
                    if (i != b[3] && done.Add(ip)) yield return ip;
                }
            }
        }
    }
}
