using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Kdock.Wire;
using Xunit;
using Xunit.Abstractions;

namespace Lookit.Security.Tests;

public class ChannelTests
{
    private static (SecureChannel A, SecureChannel B) Pair()
    {
        using var a = Keys.New(); using var b = Keys.New();
        var (ri, rr) = Hs.Run(a, b);
        return (ri.Channel, rr.Channel);
    }

    private static byte[] Payload(byte[] outer) => outer.AsSpan(4).ToArray();

    [Fact]
    public void Frames_round_trip_in_both_directions_with_counters()
    {
        var (a, b) = Pair();
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal("m" + i, b.Open(Payload(a.Seal(WirePacket.Text("m" + i, "x")))).Instruction);
            Assert.Equal("r" + i, a.Open(Payload(b.Seal(WirePacket.Text("r" + i, "y")))).Instruction);
        }
        Assert.Equal(5UL, a.SendCounter);
        Assert.Equal(5UL, b.ReceiveCounter);
        byte[] outer = a.Seal(WirePacket.Binary("z", new byte[100]));
        Assert.Equal(outer.Length - 4, BinaryPrimitives.ReadInt32LittleEndian(outer));
        Assert.Equal(WireFrameCodec.PayloadLength(WirePacket.Binary("z", new byte[100])) + 16, outer.Length - 4);
    }

    [Fact]
    public void An_altered_frame_kills_the_link()
    {
        var (a, b) = Pair();
        byte[] p = Payload(a.Seal(WirePacket.Text("m", "x")));
        byte[] good = Payload(a.Seal(WirePacket.Text("m2", "x")));
        p[3] ^= 1;
        Assert.Throws<SecureChannelException>(() => b.Open(p));
        Assert.True(b.IsFailed);
        Assert.Throws<SecureChannelException>(() => b.Open(good));
        Assert.Throws<SecureChannelException>(() => b.Seal(WirePacket.Text("x")));
    }

    [Fact]
    public void An_altered_tag_kills_the_link()
    {
        var (a, b) = Pair();
        byte[] p = Payload(a.Seal(WirePacket.Text("m", "x")));
        p[^1] ^= 0x80;
        Assert.Throws<SecureChannelException>(() => b.Open(p));
    }

    [Fact]
    public void A_repeated_frame_is_refused()
    {
        var (a, b) = Pair();
        byte[] p = Payload(a.Seal(WirePacket.Text("m", "x")));
        b.Open(p);
        Assert.Throws<SecureChannelException>(() => b.Open(p));
    }

    [Fact]
    public void Reordered_frames_are_refused()
    {
        var (a, b) = Pair();
        byte[] first = Payload(a.Seal(WirePacket.Text("1")));
        byte[] second = Payload(a.Seal(WirePacket.Text("2")));
        Assert.Throws<SecureChannelException>(() => b.Open(second));
        Assert.Throws<SecureChannelException>(() => b.Open(first));
    }

    [Fact]
    public void A_dropped_frame_is_noticed_at_the_next_one()
    {
        var (a, b) = Pair();
        a.Seal(WirePacket.Text("lost"));
        byte[] next = Payload(a.Seal(WirePacket.Text("next")));
        Assert.Throws<SecureChannelException>(() => b.Open(next));
    }

    [Fact]
    public void A_plain_frame_is_refused()
    {
        var (_, b) = Pair();
        byte[] plain = WireFrameCodec.Encode(WirePacket.Text("MSG", "hello")).AsSpan(4).ToArray();
        Assert.Throws<SecureChannelException>(() => b.Open(plain));
    }

    [Fact]
    public void Short_empty_and_oversize_payloads_are_refused()
    {
        foreach (int n in new[] { 0, 1, 15, 16, 24 })
        {
            var (_, b) = Pair();
            Assert.Throws<SecureChannelException>(() => b.Open(new byte[n]));
        }
        var (_, c) = Pair();
        Assert.Throws<SecureChannelException>(() => c.Open(new byte[Protocol.SealedPayloadMaxBytes + 1]));
    }

    [Fact]
    public void A_frame_reflected_back_to_its_sender_is_refused()
    {
        var (a, _) = Pair();
        byte[] p = Payload(a.Seal(WirePacket.Text("m")));
        Assert.Throws<SecureChannelException>(() => a.Open(p));
    }

    [Fact]
    public void A_disposed_channel_refuses_work()
    {
        var (a, _) = Pair();
        a.Dispose();
        Assert.ThrowsAny<Exception>(() => a.Seal(WirePacket.Text("m")));
        Assert.ThrowsAny<Exception>(() => a.Open(new byte[40]));
        a.Dispose();
    }

    [Fact]
    public void Concurrent_sealing_under_one_lock_keeps_counters_in_order()
    {
        var (a, b) = Pair();
        object gate = new();
        List<byte[]> written = new();
        Parallel.For(0, 400, i =>
        {
            // Seal and the socket write share one lock (spec section 3); the list add stands in for the write.
            lock (gate) written.Add(a.Seal(WirePacket.Text("m", i.ToString())));
        });
        foreach (byte[] f in written)
            b.Open(Payload(f));
        Assert.Equal(400UL, b.ReceiveCounter);
    }

    [Fact]
    public void Concurrent_sealing_without_an_outer_lock_is_still_safe_but_may_arrive_out_of_order()
    {
        var (a, b) = Pair();
        byte[][] frames = new byte[200][];
        Parallel.For(0, 200, i => frames[i] = a.Seal(WirePacket.Text("m", i.ToString())));
        Assert.Equal(200, frames.Select(f => Convert.ToHexString(f)).Distinct().Count());
        Assert.Equal(200UL, a.SendCounter);
    }

    [Fact]
    public void The_largest_frame_works_and_one_byte_more_is_refused()
    {
        var (a, b) = Pair();
        int max = WireFrameCodec.MaximumPayloadLength;
        int overhead = WireFrameCodec.PayloadLength(WirePacket.Binary("f", Array.Empty<byte>()));
        WirePacket big = WirePacket.Binary("f", new byte[max - overhead]);
        Assert.Equal(max - overhead, b.Open(Payload(a.Seal(big))).Data.Length);
        Assert.Throws<ArgumentException>(() => a.Seal(WirePacket.Binary("f", new byte[max - overhead + 1])));
    }
}

public class RunnerTests
{
    private static (Func<WirePacket, CancellationToken, Task> Send, Func<int, CancellationToken, Task<WirePacket?>> Receive) Pipe(Channel<WirePacket> inbox, Channel<WirePacket> outbox, Action<int>? seenMax = null) =>
        ((p, ct) => outbox.Writer.WriteAsync(p, ct).AsTask(),
         async (max, ct) => { seenMax?.Invoke(max); return await inbox.Reader.ReadAsync(ct); });

    [Fact]
    public async Task Both_sides_complete_over_delegates()
    {
        using var a = Keys.New(); using var b = Keys.New();
        var toB = Channel.CreateUnbounded<WirePacket>();
        var toA = Channel.CreateUnbounded<WirePacket>();
        int maxSeen = -1;
        var pa = Pipe(toA, toB, m => maxSeen = m);
        var pb = Pipe(toB, toA);
        var ta = SecureHandshakeRunner.RunAsync(HandshakeRole.Initiator, a, "4100000001", DeviceKind.Pc, "A", pa.Send, pa.Receive, TimeSpan.FromSeconds(10));
        var tb = SecureHandshakeRunner.RunAsync(HandshakeRole.Responder, b, "4100000002", DeviceKind.Phone, "B", pb.Send, pb.Receive, TimeSpan.FromSeconds(10));
        var ra = await ta; var rb = await tb;
        Assert.Equal(ra.CheckText, rb.CheckText);
        Assert.Equal(Protocol.HandshakeFrameMaxBytes, maxSeen);
        Assert.Equal("B", ra.Peer.Name);
    }

    [Fact]
    public async Task Other_version_is_reported_as_version_mismatch()
    {
        using var a = Keys.New();
        var ex = await Assert.ThrowsAsync<HandshakeException>(() => SecureHandshakeRunner.RunAsync(
            HandshakeRole.Initiator, a, "4100000001", DeviceKind.Pc, "A",
            (p, ct) => Task.CompletedTask,
            (m, ct) => Task.FromResult<WirePacket?>(WirePacket.Text("hello:2:1.0.0")),
            TimeSpan.FromSeconds(5)));
        Assert.Equal(HandshakeFailure.VersionMismatch, ex.Reason);
    }

    [Fact]
    public async Task Silence_is_reported_as_timeout()
    {
        using var a = Keys.New();
        var ex = await Assert.ThrowsAsync<HandshakeException>(() => SecureHandshakeRunner.RunAsync(
            HandshakeRole.Initiator, a, "4100000001", DeviceKind.Pc, "A",
            (p, ct) => Task.CompletedTask,
            async (m, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; },
            TimeSpan.FromMilliseconds(300)));
        Assert.Equal(HandshakeFailure.Timeout, ex.Reason);
    }

    [Fact]
    public async Task Closed_stream_oversize_and_plain_messages_are_failures()
    {
        using var a = Keys.New();
        var ex = await Assert.ThrowsAsync<HandshakeException>(() => SecureHandshakeRunner.RunAsync(
            HandshakeRole.Initiator, a, "4100000001", DeviceKind.Pc, "A",
            (p, ct) => Task.CompletedTask, (m, ct) => Task.FromResult<WirePacket?>(null), TimeSpan.FromSeconds(5)));
        Assert.Equal(HandshakeFailure.Failed, ex.Reason);
        var ex2 = await Assert.ThrowsAsync<HandshakeException>(() => SecureHandshakeRunner.RunAsync(
            HandshakeRole.Initiator, a, "4100000001", DeviceKind.Pc, "A",
            (p, ct) => Task.CompletedTask, (m, ct) => throw new InvalidDataException("oversize"), TimeSpan.FromSeconds(5)));
        Assert.Equal(HandshakeFailure.Failed, ex2.Reason);
        var ex3 = await Assert.ThrowsAsync<HandshakeException>(() => SecureHandshakeRunner.RunAsync(
            HandshakeRole.Responder, a, "4100000001", DeviceKind.Pc, "A",
            (p, ct) => Task.CompletedTask, (m, ct) => Task.FromResult<WirePacket?>(WirePacket.Text("MSG", "hi")), TimeSpan.FromSeconds(5)));
        Assert.Equal(HandshakeFailure.Failed, ex3.Reason);
    }

    [Fact]
    public async Task Caller_cancel_is_not_a_timeout()
    {
        using var a = Keys.New();
        using CancellationTokenSource cts = new(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SecureHandshakeRunner.RunAsync(
            HandshakeRole.Initiator, a, "4100000001", DeviceKind.Pc, "A",
            (p, ct) => Task.CompletedTask,
            async (m, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; },
            TimeSpan.FromSeconds(30), cts.Token));
    }
}

public class IdentityTests
{
    [Fact]
    public void Memory_identity_signs_and_verifies()
    {
        using var id = Keys.New();
        Assert.Equal(65, id.PublicKey.Length);
        Assert.Equal(0x04, id.PublicKey[0]);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(id.PublicKey)).ToLowerInvariant(), id.Fingerprint);
        byte[] sig = id.Sign(new byte[] { 1, 2, 3 });
        Assert.Equal(64, sig.Length);
        Assert.True(P256.Verify(id.PublicKey, new byte[] { 1, 2, 3 }, sig));
        Assert.False(P256.Verify(id.PublicKey, new byte[] { 1, 2, 4 }, sig));
        sig[10] ^= 1;
        Assert.False(P256.Verify(id.PublicKey, new byte[] { 1, 2, 3 }, sig));
    }

    [Fact]
    public void Cng_identity_persists_and_survives_a_creation_race()
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Combine(Path.GetTempPath(), "lookit-cng-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.NotEqual(CngDeviceIdentity.KeyName(null), CngDeviceIdentity.KeyName(dir));
            byte[][] keys = new byte[8][];
            Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            {
                using CngDeviceIdentity id = CngDeviceIdentity.OpenOrCreate(dir);
                keys[i] = id.PublicKey;
                Assert.True(P256.Verify(id.PublicKey, new byte[] { 9 }, id.Sign(new byte[] { 9 })));
            });
            Assert.All(keys, k => Assert.Equal(keys[0], k));
            using CngDeviceIdentity again = CngDeviceIdentity.OpenOrCreate(dir);
            Assert.Equal(keys[0], again.PublicKey);
        }
        finally
        {
            CngDeviceIdentity.DeleteKey(dir);
        }
    }

    [Fact]
    public void Cng_private_key_cannot_be_exported()
    {
        if (!OperatingSystem.IsWindows()) return;
        string dir = Path.Combine(Path.GetTempPath(), "lookit-cng-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using CngDeviceIdentity id = CngDeviceIdentity.OpenOrCreate(dir);
            using CngKey key = CngKey.Open(CngDeviceIdentity.KeyName(dir));
            Assert.ThrowsAny<CryptographicException>(() => key.Export(CngKeyBlobFormat.EccPrivateBlob));
        }
        finally { CngDeviceIdentity.DeleteKey(dir); }
    }

    [Fact]
    public void P256_refuses_bad_points()
    {
        using var id = Keys.New();
        Assert.True(P256.IsValidPublicKey(id.PublicKey));
        Assert.False(P256.IsValidPublicKey(new byte[65]));
        Assert.False(P256.IsValidPublicKey(id.PublicKey[..64]));
        Assert.False(P256.IsValidPublicKey(Array.Empty<byte>()));
        byte[] compressed = (byte[])id.PublicKey.Clone(); compressed[0] = 0x02;
        Assert.False(P256.IsValidPublicKey(compressed));
        byte[] off = (byte[])id.PublicKey.Clone(); off[64] ^= 1;
        Assert.False(P256.IsValidPublicKey(off));
        byte[] big = new byte[65]; big[0] = 4; Array.Fill(big, (byte)0xff, 1, 64);
        Assert.False(P256.IsValidPublicKey(big));
        Assert.False(P256.Verify(off, new byte[1], new byte[64]));
        Assert.False(P256.Verify(id.PublicKey, new byte[1], new byte[63]));
        Assert.False(P256.Verify(id.PublicKey, new byte[1], new byte[64]));
    }

    [Fact]
    public void Server_login_message_binds_nonce_id_and_host()
    {
        using var id = Keys.New();
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        string msg = ServerAuth.CreateAuthMessage(nonce, "4100000001", id.PublicKey, "Example.COM:8080", d => id.Sign(d));
        using JsonDocument d = JsonDocument.Parse(msg);
        byte[] key = Convert.FromBase64String(d.RootElement.GetProperty("key").GetString()!);
        byte[] sig = Convert.FromBase64String(d.RootElement.GetProperty("sig").GetString()!);
        Assert.True(ServerAuth.Verify(nonce, "4100000001", "example.com", key, sig));
        Assert.False(ServerAuth.Verify(nonce, "4100000001", "other.com", key, sig));
        Assert.False(ServerAuth.Verify(nonce, "4100000002", "example.com", key, sig));
        Assert.False(ServerAuth.Verify(RandomNumberGenerator.GetBytes(32), "4100000001", "example.com", key, sig));
        Assert.False(ServerAuth.IsValidId("123"));
        Assert.False(ServerAuth.IsValidId("12345678901"));
        Assert.False(ServerAuth.IsValidId("12345678a0"));
        Assert.True(ServerAuth.IsValidId("1234567890"));
    }
}

public class SpeedCheck
{
    private readonly ITestOutputHelper _out;
    public SpeedCheck(ITestOutputHelper output) { _out = output; }

    [Fact]
    public void Seal_and_open_speed_is_printed_not_asserted()
    {
        using var a = Keys.New(); using var b = Keys.New();
        var (ri, rr) = Hs.Run(a, b);
        foreach (int size in new[] { 64 * 1024, 256 * 1024 })
        {
            WirePacket p = WirePacket.Binary("file", RandomNumberGenerator.GetBytes(size));
            int rounds = 300;
            Stopwatch sw = Stopwatch.StartNew();
            for (int i = 0; i < rounds; i++)
                rr.Channel.Open(ri.Channel.Seal(p).AsSpan(4));
            sw.Stop();
            double mb = (double)size * rounds / (1024 * 1024) / sw.Elapsed.TotalSeconds;
            string line = $"SPEED seal+open {size / 1024} KB frames: {mb:F0} MB/s";
            _out.WriteLine(line);
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "lookit-speed.txt"), line + Environment.NewLine);
        }
    }
}
