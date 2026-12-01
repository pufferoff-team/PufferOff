using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PufferOff.Core.Transport;

/// <summary>LG's phone-remote API (ports 3000 and 3001). The TV shows a pairing prompt the first time.</summary>
public sealed class Ssap : IDisposable
{
    readonly ClientWebSocket _ws = new();
    int _id;
    public string ClientKey { get; private set; } = "";

    /// <summary>The permission list and public test signature that LG remote-control clients send.</summary>
    const string Signature = "eyJhbGdvcml0aG0iOiJSU0EtU0hBMjU2Iiwia2V5SWQiOiJ0ZXN0LXNpZ25pbmctY2VydCIsInNpZ25hdHVyZVZlcnNpb24iOjF9.hrVRgjCwXVvE2OOSpDZ58hR+59aFNwYDyjQgKk3auukd7pcegmE2CzPCa0bJ0ZsRAcKkCTJrWo5iDzNhMBWRyaMOv5zWSrthlf7G128qvIlpMT0YNY+n/FaOHE73uLrS/g7swl3/qH/BGFG2Hu4RlL48eb3lLKqTt2xKHdCs6Cd4RMfJPYnzgvI4BNrFUKsjkcu+WD4OO2A27Pq1n50cMchmcaXadJhGrOqH5YmHdOCj5NSHzJYrsW0HPlpuAx/ECMeIZYDh6RMqaFM2DXzdKX9NmmyqzJ3o/0lkk/N97gfVRLW5hA29yeAwaCViZNCP8iC9aO0q9fQojoa7NQnAtw==";

    public static async Task<Ssap> ConnectAsync(string host, string clientKey, IUi ui, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var url in new[] { $"wss://{Discovery.Host(host)}:3001/", $"ws://{Discovery.Host(host)}:3000/" })
        {
            var c = new Ssap();
            try
            {
                c._ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
                c._ws.Options.Proxy = null;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(6));
                await c._ws.ConnectAsync(new Uri(url), cts.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                last = ex;
                c.Dispose();
                continue;
            }
            try { await c.RegisterAsync(clientKey, ui, ct); return c; }
            catch { c.Dispose(); throw; }
        }
        throw new TvException("The LG remote API did not answer on ports 3001 or 3000: " + last?.Message, last);
    }

    async Task RegisterAsync(string key, IUi ui, CancellationToken ct)
    {
        string[] perms = ["LAUNCH", "LAUNCH_WEBAPP", "APP_TO_APP", "CLOSE", "TEST_OPEN", "TEST_PROTECTED", "READ_APP_STATUS", "READ_NETWORK_STATE", "READ_RUNNING_APPS",
            "WRITE_NOTIFICATION_TOAST", "READ_POWER_STATE", "READ_COUNTRY_INFO", "READ_INSTALLED_APPS", "READ_SETTINGS"];
        string[] signed = ["TEST_SECURE", "CONTROL_INPUT_TEXT", "CONTROL_MOUSE_AND_KEYBOARD", "READ_INSTALLED_APPS", "READ_LGE_SDX", "READ_NOTIFICATIONS", "SEARCH", "WRITE_SETTINGS",
            "WRITE_NOTIFICATION_ALERT", "CONTROL_POWER", "READ_CURRENT_CHANNEL", "READ_RUNNING_APPS", "READ_UPDATE_INFO", "UPDATE_FROM_REMOTE_APP", "READ_LGE_TV_INPUT_EVENTS", "READ_TV_CURRENT_TIME"];
        var payload = new JsonObject
        {
            ["forcePairing"] = false,
            ["pairingType"] = "PROMPT",
            ["manifest"] = new JsonObject
            {
                ["appVersion"] = "1.1", ["manifestVersion"] = 1,
                ["permissions"] = new JsonArray(perms.Select(p => (JsonNode)p).ToArray()),
                ["signatures"] = new JsonArray(new JsonObject { ["signature"] = Signature, ["signatureVersion"] = 1 }),
                ["signed"] = new JsonObject
                {
                    ["appId"] = "com.lge.test", ["created"] = "20140509",
                    ["localizedAppNames"] = new JsonObject { [""] = "LG Remote App", ["ko-KR"] = "리모컨 앱", ["zxx-XX"] = "ЛГ Rэмotэ AПП" },
                    ["localizedVendorNames"] = new JsonObject { [""] = "LG Electronics" },
                    ["permissions"] = new JsonArray(signed.Select(p => (JsonNode)p).ToArray()),
                    ["serial"] = "2f930e2d2cfe083771f68e4fe7bb07", ["vendorId"] = "com.lge",
                },
            },
        };
        if (key.Length > 0) payload["client-key"] = key;
        await SendAsync(new JsonObject { ["type"] = "register", ["id"] = "register_0", ["payload"] = payload }, ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(70));
        try
        {
            while (true)
            {
                var m = await ReceiveAsync(cts.Token);
                if (m.Str("id") != "register_0") continue;
                switch (m.Str("type"))
                {
                    case "registered":
                        ClientKey = m.GetProperty("payload").Str("client-key");
                        return;
                    case "response": ui.Log("The TV is showing a connection request. Accept it with the remote."); break;
                    case "error": throw new TvException("Pairing refused: " + m.Str("error"));
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TvException("Nobody accepted the request on the TV in time."); }
    }

    public async Task<JsonElement> RequestAsync(string uri, object? payload, CancellationToken ct, int seconds = 10)
    {
        var id = "r" + ++_id;
        var msg = new JsonObject { ["type"] = "request", ["id"] = id, ["uri"] = "ssap://" + uri };
        if (payload != null) msg["payload"] = JsonSerializer.SerializeToNode(payload);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            await SendAsync(msg, cts.Token);
            while (true)
            {
                var m = await ReceiveAsync(cts.Token);
                if (m.Str("id") != id) continue;
                if (m.Str("type") == "error") throw new TvException(m.Str("error"));
                var p = m.TryGetProperty("payload", out var v) ? v : default;
                if (p.Str("returnValue").Equals("false", StringComparison.OrdinalIgnoreCase)) throw new TvException(p.Str("errorText") is { Length: > 0 } t ? t : "returnValue false");
                return p;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // A cancelled receive aborts the socket, so later calls would fail in confusing ways.
            throw new TvLostException("The TV stopped answering");
        }
        catch (WebSocketException ex) { throw new TvLostException("The connection to the TV broke: " + ex.Message, ex); }
    }

    /// <summary>
    /// Settings this API does not expose can be reached by attaching the call to an on-screen alert that is closed at once.
    /// Nothing comes back from the inner call, so the caller must read the setting afterwards.
    /// </summary>
    public async Task LunaByAlertAsync(string service, object parameters, CancellationToken ct)
    {
        var uri = "luna://" + service;
        var r = await RequestAsync("system.notifications/createAlert", new
        {
            message = " ",
            buttons = new[] { new { label = "", onClick = uri, @params = parameters } },
            onclose = new { uri, @params = parameters },
            onfail = new { uri, @params = parameters },
        }, ct);
        var alert = r.Str("alertId");
        if (alert.Length == 0) throw new TvException("The TV did not create the alert");
        await RequestAsync("system.notifications/closeAlert", new { alertId = alert }, ct);
    }

    Task SendAsync(JsonObject o, CancellationToken ct) => _ws.SendAsync(Encoding.UTF8.GetBytes(o.ToJsonString()), WebSocketMessageType.Text, true, ct);

    async Task<JsonElement> ReceiveAsync(CancellationToken ct)
    {
        var ms = new MemoryStream();
        var buf = new byte[16384];
        while (true)
        {
            var r = await _ws.ReceiveAsync(buf.AsMemory(), ct);
            if (r.MessageType == WebSocketMessageType.Close) throw new TvLostException("The TV closed the connection");
            ms.Write(buf, 0, r.Count);
            if (ms.Length > 8 << 20) throw new TvException("Reply too large");
            if (r.EndOfMessage) break;
        }
        return JsonDocument.Parse(ms.ToArray()).RootElement.Clone();
    }

    public void Dispose() => _ws.Dispose();
}
