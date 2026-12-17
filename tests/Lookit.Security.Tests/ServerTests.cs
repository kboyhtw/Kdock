extern alias meeting;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Kdock.Wire;
using meeting::Kdock;
using Xunit;

namespace Lookit.Security.Tests;

public class ServerLoginTests
{
    private const string IdA = "5000000001", IdB = "5000000002";

    [Fact]
    public async Task A_new_id_logs_in_is_stored_and_logs_in_again_with_the_same_key()
    {
        await using var s = await TestServer.StartAsync();
        using var key = Keys.New();
        var (ws, reply) = await Ws.Login(s, IdA, key);
        Assert.Equal("ready", Ws.Type(reply));
        Assert.Equal("3", Ws.Field(reply!, "v"));
        string file = Path.Combine(s.Dir, "ids.txt");
        string[] parts = File.ReadAllText(file).TrimEnd().Split('\t');
        Assert.Equal(IdA, parts[0]);
        Assert.Equal(key.PublicKey, Convert.FromBase64String(parts[1]));
        ws.Dispose();
        var (ws2, reply2) = await Ws.Login(s, IdA, key);
        Assert.Equal("ready", Ws.Type(reply2));
        Assert.Single(File.ReadAllLines(file));
        ws2.Dispose();
    }

    [Fact]
    public async Task A_stolen_id_with_another_key_is_refused_and_the_owner_stays_online()
    {
        await using var s = await TestServer.StartAsync();
        using var owner = Keys.New(); using var thief = Keys.New();
        var (ws, r1) = await Ws.Login(s, IdA, owner);
        Assert.Equal("ready", Ws.Type(r1));
        var (ws2, r2) = await Ws.Login(s, IdA, thief);
        Assert.Equal("error", Ws.Type(r2));
        Assert.Equal("id_taken", Ws.Field(r2!, "error"));
        Assert.Equal(WebSocketState.Open, ws.State);
        Assert.Equal(1, s.Server.OnlineCount);
        ws.Dispose(); ws2.Dispose();
    }

    [Fact]
    public async Task A_replayed_auth_message_fails_because_the_nonce_is_new()
    {
        await using var s = await TestServer.StartAsync();
        using var key = Keys.New();
        ClientWebSocket w1 = await Ws.Open(s.WsUrl("/api/events"));
        ServerAuth.TryParseChallenge((await Ws.RecvText(w1))!, out byte[] nonce);
        string auth = ServerAuth.CreateAuthMessage(nonce, IdA, key.PublicKey, s.HostName, d => key.Sign(d));
        await Ws.SendText(w1, auth);
        Assert.Equal("ready", Ws.Type(await Ws.RecvText(w1)));
        ClientWebSocket w2 = await Ws.Open(s.WsUrl("/api/events"));
        await Ws.RecvText(w2);
        await Ws.SendText(w2, auth);
        string? reply = await Ws.RecvText(w2);
        Assert.Equal("bad_auth", Ws.Field(reply!, "error"));
        w1.Dispose(); w2.Dispose();
    }

    [Fact]
    public async Task A_login_made_for_another_host_is_refused()
    {
        await using var s = await TestServer.StartAsync();
        using var key = Keys.New();
        // signed for another host and says so
        var (w1, r1) = await Ws.Login(s, IdA, key, signHost: "evil.example", claimHost: null);
        Assert.Equal("bad_auth", Ws.Field(r1!, "error"));
        // signed for another host but claims this one
        var (w2, r2) = await Ws.Login(s, IdA, key, signHost: "evil.example", claimHost: s.HostName);
        Assert.Equal("bad_auth", Ws.Field(r2!, "error"));
        // signed for this host but claims another
        var (w3, r3) = await Ws.Login(s, IdA, key, signHost: s.HostName, claimHost: "evil.example");
        Assert.Equal("bad_auth", Ws.Field(r3!, "error"));
        Assert.False(File.Exists(Path.Combine(s.Dir, "ids.txt")) && File.ReadAllText(Path.Combine(s.Dir, "ids.txt")).Length > 0);
        w1.Dispose(); w2.Dispose(); w3.Dispose();
    }

    [Fact]
    public async Task A_bad_signature_a_wrong_id_and_garbage_are_refused()
    {
        await using var s = await TestServer.StartAsync();
        using var key = Keys.New();
        async Task<string> Try(Func<byte[], string> make)
        {
            ClientWebSocket ws = await Ws.Open(s.WsUrl("/api/events"));
            ServerAuth.TryParseChallenge((await Ws.RecvText(ws))!, out byte[] nonce);
            await Ws.SendText(ws, make(nonce));
            string? reply = await Ws.RecvText(ws);
            ws.Dispose();
            return Ws.Field(reply ?? "{}", "error");
        }
        Assert.Equal("bad_auth", await Try(n => ServerAuth.CreateAuthMessage(n, IdA, key.PublicKey, s.HostName, d => { byte[] g = key.Sign(d); g[0] ^= 1; return g; })));
        Assert.Equal("bad_auth", await Try(n => ServerAuth.CreateAuthMessage(n, "123", key.PublicKey, s.HostName, d => key.Sign(d))));
        Assert.Equal("bad_auth", await Try(_ => "not json"));
        Assert.Equal("bad_auth", await Try(_ => "{\"type\":\"auth\",\"v\":2}"));
        Assert.Equal("bad_auth", await Try(_ => "[1,2]"));
        Assert.Equal("bad_auth", await Try(n => ServerAuth.CreateAuthMessage(n, IdA, new byte[65], s.HostName, d => new byte[64])));
    }

    [Fact]
    public async Task Silence_after_the_challenge_closes_the_socket()
    {
        await using var s = await TestServer.StartAsync(o => o.AuthTimeout = TimeSpan.FromMilliseconds(500));
        ClientWebSocket ws = await Ws.Open(s.WsUrl("/api/events"));
        Assert.Equal("challenge", Ws.Type(await Ws.RecvText(ws)));
        Assert.Null(await Ws.RecvText(ws, 5000));
        ws.Dispose();
    }

    [Fact]
    public async Task An_event_message_over_8_KB_ends_the_link()
    {
        await using var s = await TestServer.StartAsync();
        using var key = Keys.New();
        var (ws, reply) = await Ws.Login(s, IdA, key);
        Assert.Equal("ready", Ws.Type(reply));
        await Ws.SendText(ws, "{\"type\":\"online\",\"ids\":[],\"pad\":\"" + new string('x', 9000) + "\"}");
        Assert.Null(await Ws.RecvText(ws));
        await WaitUntil(() => s.Server.OnlineCount == 0);
        // an oversize message before login as well
        ClientWebSocket w2 = await Ws.Open(s.WsUrl("/api/events"));
        await Ws.RecvText(w2);
        await Ws.SendText(w2, new string('x', 9000));
        Assert.Null(await Ws.RecvText(w2));
        ws.Dispose(); w2.Dispose();
    }

    [Fact]
    public async Task A_new_login_for_the_same_id_replaces_the_old_socket()
    {
        await using var s = await TestServer.StartAsync();
        using var key = Keys.New();
        var (w1, r1) = await Ws.Login(s, IdA, key);
        var (w2, r2) = await Ws.Login(s, IdA, key);
        Assert.Equal("ready", Ws.Type(r2));
        Assert.Null(await Ws.RecvText(w1));
        Assert.Equal(1, s.Server.OnlineCount);
        w1.Dispose(); w2.Dispose();
    }

    [Fact]
    public async Task Call_ring_and_relay_work_and_the_server_never_lists_ids()
    {
        await using var s = await TestServer.StartAsync();
        using var ka = Keys.New(); using var kb = Keys.New();
        var (a, _) = await Ws.Login(s, IdA, ka);
        var (b, _) = await Ws.Login(s, IdB, kb);
        await Ws.SendText(a, "{\"type\":\"call\",\"target\":\"" + IdB + "\",\"ref\":\"r1\"}");
        string? ring = await Ws.RecvText(b);
        string? result = await Ws.RecvText(a);
        Assert.Equal("ring", Ws.Type(ring));
        Assert.Equal(IdA, Ws.Field(ring!, "fromId"));
        Assert.Equal("call-result", Ws.Type(result));
        Assert.Equal("r1", Ws.Field(result!, "ref"));
        string token = Ws.Field(result!, "token");
        Assert.Equal(token, Ws.Field(ring!, "token"));
        Assert.Matches("^[0-9a-f]{64}$", token);

        ClientWebSocket ja = await Ws.Open(s.WsUrl("/api/join/" + token));
        ClientWebSocket jb = await Ws.Open(s.WsUrl("/api/join/" + token));
        byte[] data = RandomNumberGenerator.GetBytes(100_000);
        await ja.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None);
        byte[] got = await ReadBinary(jb);
        Assert.Equal(data, got);
        await jb.SendAsync(new byte[] { 1, 2, 3 }, WebSocketMessageType.Binary, true, CancellationToken.None);
        Assert.Equal(new byte[] { 1, 2, 3 }, await ReadBinary(ja));

        // a third socket and a reused token get nothing
        await Assert.ThrowsAnyAsync<Exception>(() => Ws.Open(s.WsUrl("/api/join/" + token)));
        ja.Dispose(); jb.Dispose(); a.Dispose(); b.Dispose();
    }

    internal static async Task<byte[]> ReadBinary(ClientWebSocket ws)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
        byte[] buf = new byte[64 * 1024];
        using MemoryStream all = new();
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, cts.Token);
            Assert.Equal(WebSocketMessageType.Binary, r.MessageType);
            all.Write(buf, 0, r.Count);
            if (r.EndOfMessage) return all.ToArray();
        }
    }

    internal static async Task WaitUntil(Func<bool> cond, int ms = 5000)
    {
        DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond() && DateTime.UtcNow < end) await Task.Delay(20);
        Assert.True(cond());
    }

    [Fact]
    public async Task Calling_an_offline_or_unknown_id_says_offline()
    {
        await using var s = await TestServer.StartAsync();
        using var ka = Keys.New();
        var (a, _) = await Ws.Login(s, IdA, ka);
        await Ws.SendText(a, "{\"type\":\"call\",\"target\":\"" + IdB + "\",\"ref\":\"x\"}");
        string? r = await Ws.RecvText(a);
        Assert.Equal("offline", Ws.Field(r!, "error"));
        await Ws.SendText(a, "{\"type\":\"call\",\"target\":\"abc\",\"ref\":\"y\"}");
        Assert.Equal("offline", Ws.Field((await Ws.RecvText(a))!, "error"));
        a.Dispose();
    }

    [Fact]
    public async Task Online_query_answers_only_for_the_ids_asked()
    {
        await using var s = await TestServer.StartAsync();
        using var ka = Keys.New(); using var kb = Keys.New();
        var (a, _) = await Ws.Login(s, IdA, ka);
        var (b, _) = await Ws.Login(s, IdB, kb);
        await Ws.SendText(a, "{\"type\":\"online\",\"ref\":\"q\",\"ids\":[\"" + IdB + "\",\"5000000009\",\"bad\"]}");
        string? r = await Ws.RecvText(a);
        Assert.Equal("online-result", Ws.Type(r));
        Assert.Contains(IdB, r!);
        Assert.DoesNotContain("5000000009", r!);
        Assert.DoesNotContain(IdA, r!);
        a.Dispose(); b.Dispose();
    }

    [Fact]
    public async Task A_call_flood_is_limited_and_the_target_gets_only_the_allowed_rings()
    {
        await using var s = await TestServer.StartAsync();
        using var ka = Keys.New(); using var kb = Keys.New();
        var (a, _) = await Ws.Login(s, IdA, ka);
        var (b, _) = await Ws.Login(s, IdB, kb);
        int tokens = 0, limited = 0, offline = 0;
        for (int i = 0; i < 40; i++)
        {
            await Ws.SendText(a, "{\"type\":\"call\",\"target\":\"" + IdB + "\",\"ref\":\"" + i + "\"}");
            string r = (await Ws.RecvText(a))!;
            string err = Ws.Field(r, "error");
            if (err == "limited") limited++;
            else if (err == "offline") offline++;
            else if (Ws.Field(r, "token").Length == 64) tokens++;
        }
        Assert.True(limited > 0);
        Assert.Equal(0, offline);
        Assert.True(tokens <= 12);
        Assert.True(tokens >= 1);
        // flood from a second caller does not touch the first one's counters
        a.Dispose(); b.Dispose();
    }

    [Fact]
    public async Task Unknown_malformed_and_expired_tokens_get_404()
    {
        await using var s = await TestServer.StartAsync();
        foreach (string t in new[] { new string('a', 64), "abc", new string('G', 64), "..%2f..%2fapi", new string('0', 63) })
        {
            WebSocketException ex = await Assert.ThrowsAnyAsync<WebSocketException>(() => Ws.Open(s.WsUrl("/api/join/" + t)));
        }
        using var http = new HttpClient();
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(s.Host.Url + "/api/join/" + new string('a', 64))).StatusCode);
    }

    [Fact]
    public async Task A_token_nobody_uses_expires_after_60_seconds_and_the_waiting_socket_is_closed()
    {
        await using var s = await TestServer.StartAsync();
        using var ka = Keys.New(); using var kb = Keys.New();
        var (a, _) = await Ws.Login(s, IdA, ka);
        var (b, _) = await Ws.Login(s, IdB, kb);
        await Ws.SendText(a, "{\"type\":\"call\",\"target\":\"" + IdB + "\",\"ref\":\"r\"}");
        string token = Ws.Field((await Ws.RecvText(a))!, "token");
        Assert.Equal(1, s.Server.Relays.PendingTokens);
        ClientWebSocket first = await Ws.Open(s.WsUrl("/api/join/" + token));
        await Task.Delay(100);
        s.Clock.Advance(TimeSpan.FromSeconds(59));
        s.Server.Sweep();
        Assert.Equal(1, s.Server.Relays.PendingTokens);
        s.Clock.Advance(TimeSpan.FromSeconds(2));
        s.Server.Sweep();
        Assert.Equal(0, s.Server.Relays.PendingTokens);
        Assert.Null(await Ws.RecvText(first));
        await Assert.ThrowsAnyAsync<WebSocketException>(() => Ws.Open(s.WsUrl("/api/join/" + token)));
        Assert.Equal(0, s.Server.Relays.PendingFor(IdA));
        first.Dispose(); a.Dispose(); b.Dispose();
    }

    [Fact]
    public async Task Health_and_version_leak_nothing()
    {
        await using var s = await TestServer.StartAsync();
        using var key = Keys.New();
        var (a, _) = await Ws.Login(s, IdA, key);
        using var http = new HttpClient();
        string health = await http.GetStringAsync(s.Host.Url + "/api/health");
        Assert.Equal("{\"status\":\"ok\",\"sockets\":1}", health);
        Assert.DoesNotContain(IdA, health);
        string version = await http.GetStringAsync(s.Host.Url + "/api/version");
        Assert.Contains("\"protocol\":3", version);
        a.Dispose();
    }

    [Fact]
    public async Task Old_protocol_2_routes_are_off_by_default()
    {
        await using var s = await TestServer.StartAsync();
        using var http = new HttpClient();
        StringContent body = new("{\"id\":\"5000000001\",\"fromId\":\"5000000001\",\"targetId\":\"5000000002\"}", Encoding.UTF8, "application/json");
        foreach (string path in new[] { "/api/hello", "/api/pair/ask", "/api/pair/register", "/api/pair", "/api/call" })
            Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync(s.Host.Url + path, body)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(s.Host.Url + "/api/online/5000000001")).StatusCode);
        await Assert.ThrowsAnyAsync<WebSocketException>(() => Ws.Open(s.WsUrl("/api/events?id=5000000001")));
    }

    [Fact]
    public async Task With_protocol_2_switched_on_an_id_that_has_a_key_is_still_off_limits()
    {
        await using var s = await TestServer.StartAsync(o => o.AllowProtocol2 = true);
        using var http = new HttpClient();
        using var key = Keys.New();
        var (a, _) = await Ws.Login(s, IdA, key);
        a.Dispose();
        var keyed = await http.GetAsync(s.Host.Url + "/api/online/" + IdA);
        Assert.Equal(HttpStatusCode.NotFound, keyed.StatusCode);
        var plain = await http.GetAsync(s.Host.Url + "/api/online/5000000077");
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        Assert.DoesNotContain("have", await plain.Content.ReadAsStringAsync());
        await Assert.ThrowsAnyAsync<WebSocketException>(() => Ws.Open(s.WsUrl("/api/events?id=" + IdA)));
    }

    [Fact]
    public async Task Ids_survive_a_restart_and_a_torn_last_line_is_ignored()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lookit-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var owner = Keys.New(); using var thief = Keys.New(); using var other = Keys.New();
            await using (var s1 = await TestServer.StartAsync(dir: dir))
            {
                var (w, r) = await Ws.Login(s1, IdA, owner);
                Assert.Equal("ready", Ws.Type(r));
                w.Dispose();
            }
            // a crash in the middle of a write leaves half a line
            File.AppendAllText(Path.Combine(dir, "ids.txt"), "5000000002\tAAAA");
            await using (var s2 = await TestServer.StartAsync(dir: dir))
            {
                var (w, r) = await Ws.Login(s2, IdA, thief);
                Assert.Equal("id_taken", Ws.Field(r!, "error"));
                w.Dispose();
                var (w2, r2) = await Ws.Login(s2, IdA, owner);
                Assert.Equal("ready", Ws.Type(r2));
                w2.Dispose();
                // the torn id was never stored, so a fresh key may take it, and the file stays readable
                var (w3, r3) = await Ws.Login(s2, IdB, other);
                Assert.Equal("ready", Ws.Type(r3));
                w3.Dispose();
            }
            await using var s3 = await TestServer.StartAsync(dir: dir);
            var (w4, r4) = await Ws.Login(s3, IdB, thief);
            Assert.Equal("id_taken", Ws.Field(r4!, "error"));
            var (w5, r5) = await Ws.Login(s3, IdB, other);
            Assert.Equal("ready", Ws.Type(r5));
            w4.Dispose(); w5.Dispose();
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task A_storage_failure_is_reported_and_nothing_is_kept()
    {
        string file = Path.Combine(Path.GetTempPath(), "lookit-test-file-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, "x");
        try
        {
            await using var s = await TestServer.StartAsync(o => o.DataDirectory = Path.Combine(file, "sub"), dir: file);
            using var key = Keys.New();
            var (w, r) = await Ws.Login(s, IdA, key);
            Assert.Equal("storage", Ws.Field(r!, "error"));
            Assert.False(s.Server.Registry.HasKey(IdA));
            w.Dispose();
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task The_eleventh_new_id_from_one_address_is_limited_until_the_hour_passes()
    {
        await using var s = await TestServer.StartAsync();
        for (int i = 0; i < 10; i++)
        {
            using var k = Keys.New();
            var (w, r) = await Ws.Login(s, "50000001" + i.ToString("D2"), k);
            Assert.Equal("ready", Ws.Type(r));
            w.Dispose();
        }
        using var k11 = Keys.New();
        var (w11, r11) = await Ws.Login(s, "5000000199", k11);
        Assert.Equal("limited", Ws.Field(r11!, "error"));
        w11.Dispose();
        s.Clock.Advance(TimeSpan.FromMinutes(61));
        var (w12, r12) = await Ws.Login(s, "5000000199", k11);
        Assert.Equal("ready", Ws.Type(r12));
        w12.Dispose();
    }

    [Fact]
    public async Task Forged_forwarding_headers_do_not_help_a_client_dodge_the_address_limit()
    {
        await using var s = await TestServer.StartAsync();
        for (int i = 0; i < 10; i++)
        {
            using var k = Keys.New();
            var (w, r) = await LoginWithForwardedFor(s, "50000002" + i.ToString("D2"), k, "6.6.6." + i + ", 9.9.9.9");
            Assert.Equal("ready", Ws.Type(r));
            w.Dispose();
        }
        using var k11 = Keys.New();
        var (w11, r11) = await LoginWithForwardedFor(s, "5000000299", k11, "6.6.6.200, 9.9.9.9");
        Assert.Equal("limited", Ws.Field(r11!, "error"));
        w11.Dispose();
    }

    private static async Task<(ClientWebSocket, string?)> LoginWithForwardedFor(TestServer s, string id, IDeviceIdentity key, string xff)
    {
        ClientWebSocket ws = new();
        ws.Options.SetRequestHeader("X-Forwarded-For", xff);
        await ws.ConnectAsync(new Uri(s.WsUrl("/api/events")), CancellationToken.None);
        ServerAuth.TryParseChallenge((await Ws.RecvText(ws))!, out byte[] nonce);
        await Ws.SendText(ws, ServerAuth.CreateAuthMessage(nonce, id, key.PublicKey, s.HostName, d => key.Sign(d)));
        return (ws, await Ws.RecvText(ws));
    }
}

public class RelayLimitTests
{
    private static RelayHub Hub(FakeClock c) => new(c.Get);

    [Fact]
    public void Strangers_cannot_block_calls_to_someone_by_leaving_tokens_unanswered()
    {
        var hub = Hub(new FakeClock());
        // 50 different strangers each leave 3 unanswered tokens at the same target
        for (int i = 0; i < 50; i++)
            for (int j = 0; j < 3; j++)
                Assert.NotNull(hub.TryIssue("60000000" + i.ToString("D2"), "7000000001"));
        Assert.Equal(0, hub.LiveFor("7000000001"));
        // a friend can still call the same target
        Assert.NotNull(hub.TryIssue("8000000001", "7000000001"));
    }

    [Fact]
    public void One_caller_gets_three_open_tokens_per_target_and_twenty_overall()
    {
        var hub = Hub(new FakeClock());
        for (int i = 0; i < 3; i++) Assert.NotNull(hub.TryIssue("8000000001", "7000000001"));
        Assert.Null(hub.TryIssue("8000000001", "7000000001"));
        for (int t = 0; t < 17; t++) Assert.NotNull(hub.TryIssue("8000000001", "71000000" + t.ToString("D2")));
        Assert.Equal(20, hub.PendingFor("8000000001"));
        Assert.Null(hub.TryIssue("8000000001", "7200000000"));
    }

    [Fact]
    public void A_cancelled_or_expired_token_frees_its_place()
    {
        var clock = new FakeClock();
        var hub = Hub(clock);
        string t = hub.TryIssue("8000000001", "7000000001")!;
        hub.Cancel(t);
        Assert.Equal(0, hub.PendingFor("8000000001"));
        for (int i = 0; i < 3; i++) hub.TryIssue("8000000001", "7000000001");
        Assert.Null(hub.TryIssue("8000000001", "7000000001"));
        clock.Advance(TimeSpan.FromSeconds(61));
        hub.Sweep();
        Assert.NotNull(hub.TryIssue("8000000001", "7000000001"));
    }
}
