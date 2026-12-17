extern alias meeting;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Kdock.Wire;
using meeting::Kdock;
using Xunit;
using Xunit.Abstractions;

namespace Lookit.Security.Tests;

public class LimitTests
{
    [Fact]
    public void Rate_limiter_counts_a_sliding_window_with_a_fake_clock()
    {
        var clock = new FakeClock();
        var limiter = new RateLimiter(clock.Get, TimeSpan.FromMinutes(1), 3);
        Assert.True(limiter.TryAcquire("a"));
        Assert.True(limiter.TryAcquire("a"));
        Assert.True(limiter.TryAcquire("a"));
        Assert.False(limiter.TryAcquire("a"));
        Assert.True(limiter.TryAcquire("b"));                 // other keys are separate
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.False(limiter.TryAcquire("a"));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(limiter.TryAcquire("a"));
        Assert.True(limiter.CanAcquire("a"));
        for (int i = 0; i < 10; i++) Assert.True(limiter.CanAcquire("a")); // CanAcquire does not count
    }

    [Fact]
    public void Rate_limiter_memory_is_bounded_and_pruned()
    {
        var clock = new FakeClock();
        var limiter = new RateLimiter(clock.Get, TimeSpan.FromMinutes(1), 1, 100);
        for (int i = 0; i < 5000; i++) limiter.TryAcquire("k" + i);
        Assert.True(limiter.TrackedKeys <= 100);
        clock.Advance(TimeSpan.FromMinutes(2));
        limiter.Prune();
        Assert.Equal(0, limiter.TrackedKeys);
    }

    private static IdRegistry Registry(string dir, FakeClock clock) =>
        new(dir, clock.Get, new RateLimiter(clock.Get, TimeSpan.FromHours(1), 10), new RateLimiter(clock.Get, TimeSpan.FromHours(1), 200));

    [Fact]
    public void Id_registry_limits_new_ids_per_address_and_in_total()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lookit-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new FakeClock();
            var reg = Registry(dir, clock);
            byte[] key = Keys.New().PublicKey;
            for (int i = 0; i < 10; i++) Assert.Equal(BindResult.Created, reg.Bind("60000000" + i.ToString("D2"), key, "addr1"));
            Assert.Equal(BindResult.Limited, reg.Bind("6000000099", key, "addr1"));
            Assert.Equal(BindResult.Known, reg.Bind("6000000000", key, "addr1"));    // an id it already has is not "new"
            Assert.Equal(BindResult.Taken, reg.Bind("6000000000", Keys.New().PublicKey, "addr2"));
            Assert.Equal(BindResult.Created, reg.Bind("6000000098", key, "addr2"));
            clock.Advance(TimeSpan.FromMinutes(61));
            Assert.Equal(BindResult.Created, reg.Bind("6000000099", key, "addr1"));

            // total: 200 per hour over all addresses
            int created = 0;
            for (int a = 0; a < 30; a++)
                for (int i = 0; i < 10; i++)
                    if (reg.Bind("61" + a.ToString("D4") + i.ToString("D4"), key, "x" + a) == BindResult.Created) created++;
            Assert.True(created < 300);
            Assert.Equal(BindResult.Limited, reg.Bind("6999999999", key, "fresh"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Id_registry_reloads_from_disk_and_survives_garbage_lines()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lookit-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new FakeClock();
            byte[] key = Keys.New().PublicKey, other = Keys.New().PublicKey;
            Assert.Equal(BindResult.Created, Registry(dir, clock).Bind("6000000001", key, "a"));
            File.AppendAllText(Path.Combine(dir, "ids.txt"), "garbage line\n6000000002\tnot-base64\t2030\n6000000003\tAAAA");
            var again = Registry(dir, clock);
            Assert.True(again.HasKey("6000000001"));
            Assert.False(again.HasKey("6000000003"));
            Assert.Equal(BindResult.Taken, again.Bind("6000000001", other, "a"));
            Assert.Equal(BindResult.Created, again.Bind("6000000004", key, "a"));
            var third = Registry(dir, clock);
            Assert.True(third.HasKey("6000000004"));
            Assert.True(third.HasKey("6000000001"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private static string R(string remote, string xff, int hops = 0) => ClientAddress.Resolve(IPAddress.Parse(remote), xff, hops);

    [Fact]
    public void Client_address_ignores_forged_headers_from_public_connections()
    {
        Assert.Equal(R("8.8.8.8", ""), R("8.8.8.8", "1.2.3.4"));
        Assert.Equal(R("8.8.8.8", ""), R("8.8.8.8", "1.2.3.4, 5.6.7.8"));
        Assert.NotEqual(R("8.8.8.8", ""), R("8.8.4.4", ""));
        Assert.Equal("unknown", ClientAddress.Resolve(null!, "1.2.3.4", 0));
    }

    [Fact]
    public void Client_address_behind_a_local_proxy_reads_the_header_from_the_right()
    {
        // The client wrote the left side; the proxy appended the real address on the right.
        string real = R("9.9.9.9", "");
        Assert.Equal(real, R("127.0.0.1", "6.6.6.6, 9.9.9.9"));
        Assert.Equal(real, R("10.0.0.2", "6.6.6.6, 9.9.9.9, 10.1.1.1"));
        Assert.Equal(real, R("127.0.0.1", "9.9.9.9"));
        Assert.Equal(R("127.0.0.1", ""), R("127.0.0.1", "garbage"));
        Assert.Equal(R("127.0.0.1", ""), R("127.0.0.1", "10.0.0.9"));
        Assert.Equal(real, R("127.0.0.1", "9.9.9.9:5555"));
    }

    [Fact]
    public void Client_address_trusted_hops_pick_the_nth_entry_from_the_right()
    {
        Assert.Equal(R("2.2.2.2", ""), R("8.8.8.8", "1.1.1.1, 2.2.2.2", 1));
        Assert.Equal(R("1.1.1.1", ""), R("8.8.8.8", "1.1.1.1, 2.2.2.2", 2));
        Assert.Equal(R("8.8.8.8", ""), R("8.8.8.8", "1.1.1.1", 3));
    }

    [Fact]
    public void Client_address_counts_ipv6_by_slash_64_and_unmaps_ipv4()
    {
        Assert.Equal(R("2001:db8:1:2::1", ""), R("2001:db8:1:2:aaaa:bbbb:cccc:dddd", ""));
        Assert.NotEqual(R("2001:db8:1:2::1", ""), R("2001:db8:1:3::1", ""));
        Assert.Equal(R("8.8.8.8", ""), R("::ffff:8.8.8.8", ""));
    }
}

public class EndToEndTests
{
    private readonly ITestOutputHelper _out;
    public EndToEndTests(ITestOutputHelper output) { _out = output; }

    private static Func<WirePacket, CancellationToken, Task> Send(ClientWebSocket ws) =>
        (p, ct) => Ws.SendFrame(ws, WireFrameCodec.Encode(p), ct);

    private static Func<int, CancellationToken, Task<WirePacket?>> Receive(ClientWebSocket ws) =>
        (max, ct) => Ws.ReadPlain(ws, max, ct);

    [Fact]
    public async Task Two_secure_channels_through_the_real_relay_carry_64_KB_and_4_MB_frames_intact()
    {
        await using var s = await TestServer.StartAsync();
        using var ka = Keys.New(); using var kb = Keys.New();
        const string idA = "5100000001", idB = "5100000002";
        var (a, ra) = await Ws.Login(s, idA, ka);
        var (b, rb) = await Ws.Login(s, idB, kb);
        Assert.Equal("ready", Ws.Type(ra));
        Assert.Equal("ready", Ws.Type(rb));
        await Ws.SendText(a, "{\"type\":\"call\",\"target\":\"" + idB + "\",\"ref\":\"1\"}");
        string token = Ws.Field((await Ws.RecvText(a))!, "token");
        Assert.Equal(token, Ws.Field((await Ws.RecvText(b))!, "token"));

        ClientWebSocket ja = await Ws.Open(s.WsUrl("/api/join/" + token));
        ClientWebSocket jb = await Ws.Open(s.WsUrl("/api/join/" + token));
        var ta = SecureHandshakeRunner.RunAsync(HandshakeRole.Initiator, ka, idA, DeviceKind.Pc, "PC A", Send(ja), Receive(ja), Protocol.ServerHandshakeTimeout);
        var tb = SecureHandshakeRunner.RunAsync(HandshakeRole.Responder, kb, idB, DeviceKind.Phone, "Phone B", Send(jb), Receive(jb), Protocol.ServerHandshakeTimeout);
        var resA = await ta; var resB = await tb;
        Assert.Equal(resA.CheckText, resB.CheckText);
        Assert.Equal(kb.Fingerprint, resA.Peer.Fingerprint);
        Assert.Equal(ka.Fingerprint, resB.Peer.Fingerprint);

        foreach (int size in new[] { 64 * 1024, 4 * 1024 * 1024 })
        {
            byte[] data = RandomNumberGenerator.GetBytes(size);
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
            await Ws.SendFrame(ja, resA.Channel.Seal(WirePacket.Binary("file", data)), cts.Token);
            byte[]? payload = await Ws.ReadFramePayload(jb, Protocol.SealedPayloadMaxBytes, cts.Token);
            WirePacket got = resB.Channel.Open(payload!);
            Assert.Equal("file", got.Instruction);
            Assert.True(data.AsSpan().SequenceEqual(got.Data));

            byte[] back = RandomNumberGenerator.GetBytes(size);
            await Ws.SendFrame(jb, resB.Channel.Seal(WirePacket.Binary("file", back)), cts.Token);
            WirePacket got2 = resA.Channel.Open((await Ws.ReadFramePayload(ja, Protocol.SealedPayloadMaxBytes, cts.Token))!);
            Assert.True(back.AsSpan().SequenceEqual(got2.Data));
        }

        // the relay cannot tamper unnoticed: a frame altered in flight kills the link
        byte[] frame = resA.Channel.Seal(WirePacket.Text("MSG", "hi"));
        frame[10] ^= 1;
        await Ws.SendFrame(ja, frame, CancellationToken.None);
        byte[]? bad = await Ws.ReadFramePayload(jb, Protocol.SealedPayloadMaxBytes, CancellationToken.None);
        Assert.Throws<SecureChannelException>(() => resB.Channel.Open(bad!));

        ja.Dispose(); jb.Dispose(); a.Dispose(); b.Dispose();
        await ServerLoginTests.WaitUntil(() => s.Server.Relays.LiveFor(idA) == 0);
    }

    [Fact]
    public async Task A_man_in_the_middle_relay_with_other_keys_is_visible_in_the_peer_key()
    {
        // The server cannot join the handshake without being the other party, so it can only be seen as a different peer key.
        await using var s = await TestServer.StartAsync();
        using var ka = Keys.New(); using var kb = Keys.New(); using var km = Keys.New();
        const string idA = "5200000001", idB = "5200000002";
        var (a, _) = await Ws.Login(s, idA, ka);
        var (b, _) = await Ws.Login(s, idB, kb);
        await Ws.SendText(a, "{\"type\":\"call\",\"target\":\"" + idB + "\",\"ref\":\"1\"}");
        string token = Ws.Field((await Ws.RecvText(a))!, "token");
        await Ws.RecvText(b);
        ClientWebSocket ja = await Ws.Open(s.WsUrl("/api/join/" + token));
        ClientWebSocket jb = await Ws.Open(s.WsUrl("/api/join/" + token));
        // B's end uses Mallory's key instead of B's
        var ta = SecureHandshakeRunner.RunAsync(HandshakeRole.Initiator, ka, idA, DeviceKind.Pc, "A", Send(ja), Receive(ja), TimeSpan.FromSeconds(10));
        var tb = SecureHandshakeRunner.RunAsync(HandshakeRole.Responder, km, idB, DeviceKind.Phone, "B", Send(jb), Receive(jb), TimeSpan.FromSeconds(10));
        var resA = await ta; await tb;
        Assert.NotEqual(kb.Fingerprint, resA.Peer.Fingerprint);   // the App compares this with the pinned fingerprint of B
        ja.Dispose(); jb.Dispose(); a.Dispose(); b.Dispose();
    }

    [Fact]
    public async Task A_first_frame_over_4096_bytes_is_refused_before_it_is_read_whole()
    {
        await using var s = await TestServer.StartAsync();
        using var ka = Keys.New(); using var kb = Keys.New();
        const string idA = "5300000001", idB = "5300000002";
        var (a, _) = await Ws.Login(s, idA, ka);
        var (b, _) = await Ws.Login(s, idB, kb);
        await Ws.SendText(a, "{\"type\":\"call\",\"target\":\"" + idB + "\",\"ref\":\"1\"}");
        string token = Ws.Field((await Ws.RecvText(a))!, "token");
        await Ws.RecvText(b);
        ClientWebSocket ja = await Ws.Open(s.WsUrl("/api/join/" + token));
        ClientWebSocket jb = await Ws.Open(s.WsUrl("/api/join/" + token));
        // B behaves badly: after the hello it sends a 6 KB frame in place of hs1
        var ta = SecureHandshakeRunner.RunAsync(HandshakeRole.Responder, ka, idA, DeviceKind.Pc, "A", Send(ja), Receive(ja), TimeSpan.FromSeconds(10));
        await Ws.SendFrame(jb, WireFrameCodec.Encode(WirePacket.Text(Protocol.HelloText())), CancellationToken.None);
        await Ws.SendFrame(jb, WireFrameCodec.Encode(WirePacket.Binary("hs1", new byte[6000])), CancellationToken.None);
        var ex = await Assert.ThrowsAsync<HandshakeException>(() => ta);
        Assert.Equal(HandshakeFailure.Failed, ex.Reason);
        ja.Dispose(); jb.Dispose(); a.Dispose(); b.Dispose();
    }
}
