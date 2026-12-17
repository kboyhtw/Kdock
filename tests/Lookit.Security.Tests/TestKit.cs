extern alias meeting;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Xunit;
using Kdock.Wire;
using meeting::Kdock;

namespace Lookit.Security.Tests;

internal sealed class FakeClock
{
    public DateTime Now = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public DateTime Get() => Now;
    public void Advance(TimeSpan span) => Now += span;
}

/// <summary>A real server on 127.0.0.1 with a free port and its own temporary data folder.</summary>
internal sealed class TestServer : IAsyncDisposable
{
    public BrokerHost Host = null!;
    public string Dir = "";
    private bool _ownsDir;
    public FakeClock Clock = new();
    public BrokerServer Server => Host.Server;
    public string HostName => new Uri(Host.Url).Host;

    public static async Task<TestServer> StartAsync(Action<BrokerOptions>? configure = null, string? dir = null, FakeClock? clock = null)
    {
        TestServer t = new();
        t.Clock = clock ?? new FakeClock();
        t._ownsDir = dir == null;
        t.Dir = dir ?? Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "lookit-test-" + Guid.NewGuid().ToString("N"))).FullName;
        BrokerOptions options = new() { DataDirectory = t.Dir, UtcNow = t.Clock.Get, AutoSweep = false };
        configure?.Invoke(options);
        t.Host = await BrokerHost.StartAsync(options);
        return t;
    }

    public string WsUrl(string path) => Host.Url.Replace("http://", "ws://") + path;

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        if (_ownsDir) { try { Directory.Delete(Dir, true); } catch { } }
    }
}

internal static class Ws
{
    public static async Task<ClientWebSocket> Open(string url)
    {
        ClientWebSocket ws = new();
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        await ws.ConnectAsync(new Uri(url), cts.Token);
        return ws;
    }

    /// <summary>One whole text message, or null when the socket closes, fails or nothing comes in time.</summary>
    public static async Task<string?> RecvText(ClientWebSocket ws, int timeoutMs = 5000)
    {
        using CancellationTokenSource cts = new(timeoutMs);
        byte[] buffer = new byte[16 * 1024];
        using MemoryStream all = new();
        try
        {
            while (true)
            {
                WebSocketReceiveResult r = await ws.ReceiveAsync(buffer, cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) return null;
                all.Write(buffer, 0, r.Count);
                if (r.EndOfMessage) return Encoding.UTF8.GetString(all.ToArray());
            }
        }
        catch (Exception ex) when (ex is WebSocketException || ex is OperationCanceledException || ex is ObjectDisposedException)
        {
            return null;
        }
    }

    public static Task SendText(ClientWebSocket ws, string text) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    public static string Type(string? json)
    {
        if (json == null) return "<closed>";
        using JsonDocument d = JsonDocument.Parse(json);
        return d.RootElement.TryGetProperty("type", out JsonElement t) ? t.GetString() ?? "" : "";
    }

    public static string Field(string json, string name)
    {
        using JsonDocument d = JsonDocument.Parse(json);
        return d.RootElement.TryGetProperty(name, out JsonElement v) ? (v.ValueKind == JsonValueKind.String ? v.GetString()! : v.ToString()) : "";
    }

    /// <summary>Logs a device in. Returns the socket and the first answer (ready or error).</summary>
    public static async Task<(ClientWebSocket Socket, string? Reply)> Login(TestServer s, string id, IDeviceIdentity key, string? signHost = null, string? claimHost = null)
    {
        ClientWebSocket ws = await Open(s.WsUrl("/api/events"));
        string? challenge = await RecvText(ws);
        if (challenge == null || !ServerAuth.TryParseChallenge(challenge, out byte[] nonce))
            return (ws, challenge);
        string auth = ServerAuth.CreateAuthMessage(nonce, id, key.PublicKey, signHost ?? s.HostName, d => key.Sign(d));
        if (claimHost != null)
            auth = auth.Replace("\"host\":\"" + (signHost ?? s.HostName) + "\"", "\"host\":\"" + claimHost + "\"");
        await SendText(ws, auth);
        return (ws, await RecvText(ws));
    }

    /// <summary>Sends one outer frame (length prefix included) as one WebSocket message.</summary>
    public static Task SendFrame(ClientWebSocket ws, byte[] outerFrame, CancellationToken ct) =>
        ws.SendAsync(outerFrame, WebSocketMessageType.Binary, true, ct);

    /// <summary>Reads one message holding one outer frame; throws before growing beyond maxPayload. Returns the payload or null at close.</summary>
    public static async Task<byte[]?> ReadFramePayload(ClientWebSocket ws, int maxPayload, CancellationToken ct)
    {
        byte[] buffer = new byte[64 * 1024];
        using MemoryStream all = new();
        while (true)
        {
            WebSocketReceiveResult r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            all.Write(buffer, 0, r.Count);
            if (all.Length > maxPayload + 4) throw new InvalidDataException("frame too large");
            if (r.EndOfMessage) break;
        }
        byte[] frame = all.ToArray();
        int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(frame);
        if (length < 0 || length != frame.Length - 4 || length > maxPayload) throw new InvalidDataException("bad length");
        return frame.AsSpan(4).ToArray();
    }

    public static async Task<WirePacket?> ReadPlain(ClientWebSocket ws, int maxPayload, CancellationToken ct)
    {
        byte[]? payload = await ReadFramePayload(ws, maxPayload, ct);
        if (payload == null) return null;
        if (!WireFrameCodec.TryDecode(payload, out WirePacket p)) throw new InvalidDataException("bad packet");
        return p;
    }
}

internal static class Keys
{
    public static MemoryDeviceIdentity New() => new();
}

internal static class Hs
{
    /// <summary>Runs the whole handshake in memory. Returns both results.</summary>
    public static (HandshakeResult Initiator, HandshakeResult Responder) Run(IDeviceIdentity a, IDeviceIdentity b, string idA = "4100000001", string idB = "4100000002")
    {
        using SecureHandshake hi = new(HandshakeRole.Initiator, a, idA, DeviceKind.Pc, "Alpha");
        using SecureHandshake hr = new(HandshakeRole.Responder, b, idB, DeviceKind.Phone, "Beta");
        WirePacket hs1 = hi.Start();
        WirePacket hs2 = hr.Receive(hs1)!;
        WirePacket hs3 = hi.Receive(hs2)!;
        WirePacket hs4 = hr.Receive(hs3)!;
        Assert.Null(hi.Receive(hs4));
        return (hi.Result, hr.Result);
    }
}
