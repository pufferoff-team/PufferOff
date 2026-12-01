using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace PufferOff.Core.Transport;

/// <summary>Samsung's phone-remote channel. The TV asks for permission the first time, on sets that still allow it.</summary>
public sealed class SamsungRemote : IDisposable
{
    readonly ClientWebSocket _ws = new();
    public string Token { get; private set; } = "";

    /// <summary>Returns the open channel, or the reason there is none.</summary>
    public static async Task<(SamsungRemote? Remote, string Why)> ConnectAsync(string host, string token, TimeSpan wait, CancellationToken ct)
    {
        var name = Convert.ToBase64String("PufferOff"u8.ToArray());
        var why = "Both ports are closed";
        foreach (var url in new[] { $"wss://{Discovery.Host(host)}:8002", $"ws://{Discovery.Host(host)}:8001" })
        {
            var r = new SamsungRemote();
            r._ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
            r._ws.Options.Proxy = null;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            try
            {
                await r._ws.ConnectAsync(new Uri($"{url}/api/v2/channels/samsung.remote.control?name={name}{(token.Length > 0 ? "&token=" + Uri.EscapeDataString(token) : "")}"), cts.Token);
                cts.CancelAfter(wait);
                var buf = new byte[65536];
                while (true)
                {
                    var m = await r._ws.ReceiveAsync(buf, cts.Token);
                    if (m.MessageType == WebSocketMessageType.Close) { why = "The TV closed the channel"; break; }
                    if (!m.EndOfMessage) continue;
                    var j = JsonDocument.Parse(buf.AsMemory(0, m.Count)).RootElement;
                    var ev = j.Str("event");
                    if (ev == "ms.channel.connect")
                    {
                        if (j.TryGetProperty("data", out var d)) r.Token = d.Str("token");
                        return (r, "");
                    }
                    if (ev is "ms.channel.unauthorized" or "ms.channel.timeOut") { why = ev == "ms.channel.timeOut" ? "Nobody answered the request on the TV" : "The TV refused"; break; }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                why = r._ws.State is WebSocketState.Open or WebSocketState.Aborted ? $"The channel opened, but the TV sent nothing in {wait.TotalSeconds:0} seconds" : "No answer";
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or JsonException) { if (why.StartsWith("Both", StringComparison.Ordinal)) why = "Could not open: " + ex.Message; }
            r.Dispose();
        }
        return (null, why);
    }

    public Task KeyAsync(string key, CancellationToken ct) => _ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["method"] = "ms.remote.control",
        ["params"] = new Dictionary<string, string> { ["Cmd"] = "Click", ["DataOfCmd"] = key, ["Option"] = "false", ["TypeOfRemote"] = "SendRemoteKey" },
    })), WebSocketMessageType.Text, true, ct);

    public void Dispose() => _ws.Dispose();
}