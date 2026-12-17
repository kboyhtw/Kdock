using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kdock.Wire;
using Xunit;

namespace Lookit.Security.Tests;

public class HandshakeTests
{
    [Fact]
    public void Happy_path_gives_same_check_number_peer_info_and_working_channels()
    {
        using var a = Keys.New();
        using var b = Keys.New();
        var (ri, rr) = Hs.Run(a, b);
        Assert.Equal(ri.CheckText, rr.CheckText);
        Assert.Equal(ri.CheckNumber, rr.CheckNumber);
        Assert.Matches(@"^\d{3} \d{3}$", ri.CheckText);
        Assert.Equal("4100000002", ri.Peer.Id);
        Assert.Equal(b.PublicKey, ri.Peer.PublicKey);
        Assert.Equal(b.Fingerprint, ri.Peer.Fingerprint);
        Assert.Equal(DeviceKind.Phone, ri.Peer.Kind);
        Assert.Equal("Beta", ri.Peer.Name);
        Assert.Equal("4100000001", rr.Peer.Id);
        Assert.Equal(a.Fingerprint, rr.Peer.Fingerprint);

        WirePacket p = ri.Channel.Open(rr.Channel.Seal(WirePacket.Text("MSG", "hello")).AsSpan(4));
        Assert.Equal("hello", Encoding.UTF8.GetString(p.Data));
    }

    [Fact]
    public void Two_runs_never_share_keys()
    {
        using var a = Keys.New();
        using var b = Keys.New();
        var one = Hs.Run(a, b);
        var two = Hs.Run(a, b);
        byte[] f1 = one.Initiator.Channel.Seal(WirePacket.Text("x", "same"));
        byte[] f2 = two.Initiator.Channel.Seal(WirePacket.Text("x", "same"));
        Assert.NotEqual(f1, f2);
    }

    [Fact]
    public void Independent_rederivation_from_raw_primitives_matches_the_vector_file()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(VectorGenerator.VectorsPath));
        JsonElement root = doc.RootElement;
        byte[] H(JsonElement e, string n) => Convert.FromHexString(e.GetProperty(n).GetString()!);
        byte[] Cat(params byte[][] parts) => parts.SelectMany(x => x).ToArray();
        byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
        JsonElement ini = root.GetProperty("initiator"), res = root.GetProperty("responder");
        byte[] hs1 = H(root.GetProperty("hs1"), "data"), hs2 = H(root.GetProperty("hs2"), "data");
        byte[] eI = H(ini, "ephemeralPublicKey"), nI = H(ini, "nonce");
        Assert.Equal(65, eI.Length);

        // hs1 = 0x03 || SHA256("lookit-commit-v3" || eI || nI)
        Assert.Equal(33, hs1.Length);
        Assert.Equal(3, hs1[0]);
        Assert.Equal(SHA256.HashData(Cat(Ascii("lookit-commit-v3"), eI, nI)), hs1[1..]);
        // hs2 = 0x03 || eR || nR
        Assert.Equal(3, hs2[0]);
        Assert.Equal(H(res, "ephemeralPublicKey"), hs2[1..66]);
        Assert.Equal(H(res, "nonce"), hs2[66..]);

        byte[] t = SHA256.HashData(Cat(Ascii("lookit-hs-v3"), hs1, hs2, eI, nI));
        Assert.Equal(H(root, "T"), t);

        byte[] rPub = H(res, "ephemeralPublicKey");
        ECParameters mine = new() { Curve = ECCurve.NamedCurves.nistP256, D = H(ini, "ephemeralPrivateKey"), Q = new ECPoint { X = eI[1..33], Y = eI[33..] } };
        ECParameters theirs = new() { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = rPub[1..33], Y = rPub[33..] } };
        using ECDiffieHellman ecdh = ECDiffieHellman.Create(mine);
        using ECDiffieHellman other = ECDiffieHellman.Create(theirs);
        byte[] z = ecdh.DeriveRawSecretAgreement(other.PublicKey);
        Assert.Equal(H(root, "Z"), z);

        byte[] prk = HKDF.Extract(HashAlgorithmName.SHA256, z, t);
        Assert.Equal(H(root, "PRK"), prk);
        byte[] Expand(string label, int n) => HKDF.Expand(HashAlgorithmName.SHA256, prk, n, Ascii(label));
        JsonElement keys = root.GetProperty("keys");
        Assert.Equal(H(keys, "hsI2R"), Expand("lookit hs i2r", 32));
        Assert.Equal(H(keys, "hsR2I"), Expand("lookit hs r2i", 32));
        Assert.Equal(H(keys, "dataI2R"), Expand("lookit data i2r", 32));
        Assert.Equal(H(keys, "dataR2I"), Expand("lookit data r2i", 32));
        byte[] check = Expand("lookit check", 8);
        Assert.Equal(H(keys, "check8"), check);
        Assert.Equal((int)(BinaryPrimitives.ReadUInt64BigEndian(check) % 1_000_000UL), root.GetProperty("checkNumber").GetInt32());

        // box(I): AES-256-GCM, hs key of the sender direction, 12 zero bytes nonce, no AAD, ct || tag
        JsonElement boxI = root.GetProperty("boxInitiator");
        byte[] plain = H(boxI, "plaintext"), box = H(boxI, "box");
        using (AesGcm gcm = new(Expand("lookit hs i2r", 32), 16))
        {
            byte[] ct = new byte[plain.Length], tag = new byte[16];
            gcm.Encrypt(new byte[12], plain, ct, tag);
            Assert.Equal(box, Cat(ct, tag));
        }
        // plaintext layout: id(10) || pub(65) || kind || nameLen || name || sig(64)
        Assert.Equal("4000000001", Encoding.ASCII.GetString(plain, 0, 10));
        Assert.Equal(H(ini, "identityPublicKey"), plain[10..75]);
        byte[] beforeSig = plain[..^64];
        Assert.Equal(H(boxI, "plaintextBeforeSig"), beforeSig);
        byte[] signed = Cat(Ascii("lookit-sig-v3"), new[] { (byte)'I' }, t, SHA256.HashData(beforeSig));
        Assert.Equal(H(boxI, "signedMessage"), signed);
        Assert.True(P256.Verify(plain[10..75], signed, plain[^64..]));

        // first data frame, initiator to responder: nonce = 4 zero bytes || counter BE, no AAD
        JsonElement f0 = root.GetProperty("framesInitiatorToResponder")[0];
        byte[] fp = H(f0, "plainPayload"), fs = H(f0, "sealedPayload");
        using (AesGcm gcm = new(Expand("lookit data i2r", 32), 16))
        {
            byte[] outp = new byte[fp.Length];
            gcm.Decrypt(new byte[12], fs[..^16], fs[^16..], outp);
            Assert.Equal(fp, outp);
        }
    }

    // ---------------------------------------------------------------- attacks on single messages

    private static SecureHandshake Ini(IDeviceIdentity k, string name = "A") => new(HandshakeRole.Initiator, k, "4100000001", DeviceKind.Pc, name);
    private static SecureHandshake Res(IDeviceIdentity k, string name = "B") => new(HandshakeRole.Responder, k, "4100000002", DeviceKind.Phone, name);

    private static WirePacket Flip(WirePacket p, int index)
    {
        byte[] d = (byte[])p.Data.Clone();
        d[index < 0 ? d.Length - 1 : index] ^= 0x01;
        return p with { Data = d };
    }

    private static void Expect(Action act)
    {
        HandshakeException ex = Assert.Throws<HandshakeException>(act);
        Assert.Equal(HandshakeFailure.Failed, ex.Reason);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(20)] [InlineData(32)]
    public void Altered_hs1_is_caught(int index)
    {
        using var a = Keys.New(); using var b = Keys.New();
        using var hi = Ini(a); using var hr = Res(b);
        WirePacket altered = Flip(hi.Start(), index);
        if (index == 0) { Expect(() => hr.Receive(altered)); return; }
        // The responder cannot see a changed commit; the initiator's reveal in hs3 then does not match it.
        WirePacket hs3 = hi.Receive(hr.Receive(altered)!)!;
        Expect(() => hr.Receive(hs3));
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(40)] [InlineData(66)] [InlineData(97)]
    public void Altered_hs2_fails(int index)
    {
        using var a = Keys.New(); using var b = Keys.New();
        using var hi = Ini(a); using var hr = Res(b);
        WirePacket altered = Flip(hr.Receive(hi.Start())!, index);
        // Either the initiator rejects it now, or the responder cannot open the resulting hs3.
        WirePacket? hs3 = null;
        try { hs3 = hi.Receive(altered); }
        catch (HandshakeException) { return; }
        Expect(() => hr.Receive(hs3!));
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(65)] [InlineData(97)] [InlineData(130)] [InlineData(-1)]
    public void Altered_hs3_fails(int index)
    {
        using var a = Keys.New(); using var b = Keys.New();
        using var hi = Ini(a); using var hr = Res(b);
        WirePacket hs3 = hi.Receive(hr.Receive(hi.Start())!)!;
        Expect(() => hr.Receive(Flip(hs3, index)));
    }

    [Theory]
    [InlineData(0)] [InlineData(5)] [InlineData(-1)]
    public void Altered_hs4_fails(int index)
    {
        using var a = Keys.New(); using var b = Keys.New();
        using var hi = Ini(a); using var hr = Res(b);
        WirePacket hs4 = hr.Receive(hi.Receive(hr.Receive(hi.Start())!)!)!;
        Expect(() => hi.Receive(Flip(hs4, index)));
    }

    [Fact]
    public void Truncated_and_oversize_messages_fail()
    {
        using var a = Keys.New(); using var b = Keys.New();
        using var hi = Ini(a);
        WirePacket hs1 = hi.Start();
        using var r1 = Res(b);
        Expect(() => r1.Receive(hs1 with { Data = hs1.Data[..10] }));
        using var r2 = Res(b);
        Expect(() => r2.Receive(hs1 with { Data = hs1.Data.Concat(new byte[5]).ToArray() }));
        using var r3 = Res(b);
        Expect(() => r3.Receive(hs1 with { Data = new byte[5000] }));
    }

    [Fact]
    public void Wrong_order_plain_frames_and_a_dead_state_machine_all_fail()
    {
        using var a = Keys.New(); using var b = Keys.New();
        // collect valid messages from one run
        using var i0 = Ini(a); using var r0 = Res(b);
        WirePacket m1 = i0.Start(), m2 = r0.Receive(m1)!, m3 = i0.Receive(m2)!, m4 = r0.Receive(m3)!;

        using (var r = Res(b))
        {
            Expect(() => r.Receive(m3));                    // hs3 before hs1
            Expect(() => r.Receive(m1));                    // dead after one failure
        }
        using (var i = Ini(a))
        {
            i.Start();
            Expect(() => i.Receive(m4));                    // hs4 before hs2
        }
        using (var r = Res(b))
            Expect(() => r.Receive(WirePacket.Text("MSG", "hello")));
        using (var r = Res(b))
            Expect(() => r.Receive(m1 with { Type = WirePacketType.String }));
        using (var i = Ini(a))
        {
            i.Start();
            Assert.Throws<InvalidOperationException>(() => i.Start());
        }
        using (var r = Res(b))
            Assert.Throws<InvalidOperationException>(() => r.Start());   // responders never start
        using (var r = Res(b))
            Assert.Throws<InvalidOperationException>(() => _ = r.Result); // not finished
    }

    [Fact]
    public void Reflected_messages_fail()
    {
        using var a = Keys.New(); using var b = Keys.New();
        using var hi = Ini(a);
        WirePacket hs1 = hi.Start();
        Expect(() => hi.Receive(hs1));                       // own hs1 as hs2
        using var i2 = Ini(a); using var r2 = Res(b);
        WirePacket hs3 = i2.Receive(r2.Receive(i2.Start())!)!;
        Expect(() => i2.Receive(new WirePacket(WirePacketType.Binary, Protocol.Hs4, hs3.Data))); // own hs3 as hs4
    }

    [Fact]
    public void Replayed_hs3_from_an_earlier_session_fails()
    {
        using var a = Keys.New(); using var b = Keys.New();
        using var oi = Ini(a); using var or = Res(b);
        WirePacket oldHs3 = oi.Receive(or.Receive(oi.Start())!)!;
        using var hi = Ini(a); using var hr = Res(b);
        hi.Receive(hr.Receive(hi.Start())!);
        Expect(() => hr.Receive(oldHs3));
    }

    [Fact]
    public void Off_curve_and_zero_ephemeral_keys_are_refused()
    {
        using var a = Keys.New(); using var b = Keys.New();
        using var hi = Ini(a); using var hr = Res(b);
        WirePacket hs2 = hr.Receive(hi.Start())!;
        byte[] bad = (byte[])hs2.Data.Clone();
        bad[1 + 64] ^= 0xff;
        Expect(() => hi.Receive(hs2 with { Data = bad }));
        using var i2 = Ini(a);
        i2.Start();
        byte[] zero = new byte[1 + 65 + 32];
        zero[0] = 3;
        Expect(() => i2.Receive(new WirePacket(WirePacketType.Binary, Protocol.Hs2, zero)));
    }

    // ---------------------------------------------------------------- who is on the other end

    [Fact]
    public void A_middleman_with_own_keys_gets_through_but_check_numbers_and_keys_expose_him()
    {
        using var alice = Keys.New(); using var bob = Keys.New(); using var mallory = Keys.New();
        using var hi = Ini(alice, "Alice");
        using var mR = Res(mallory, "Bob");
        using var mI = Ini(mallory, "Alice");
        using var hb = Res(bob, "Bob");
        WirePacket a2 = mR.Receive(hi.Start())!;
        hi.Receive(mR.Receive(hi.Receive(a2)!)!);
        WirePacket b3 = mI.Receive(hb.Receive(mI.Start())!)!;
        mI.Receive(hb.Receive(b3)!);
        Assert.NotEqual(hi.Result.CheckText, hb.Result.CheckText);
        Assert.NotEqual(bob.Fingerprint, hi.Result.Peer.Fingerprint);
        Assert.Equal(mallory.Fingerprint, hi.Result.Peer.Fingerprint);
        Assert.Equal(mallory.Fingerprint, hb.Result.Peer.Fingerprint);
    }

    [Fact]
    public void Same_id_with_a_new_key_shows_a_different_fingerprint()
    {
        using var a = Keys.New(); using var b1 = Keys.New(); using var b2 = Keys.New();
        var first = Hs.Run(a, b1);
        var second = Hs.Run(a, b2);
        Assert.Equal(first.Initiator.Peer.Id, second.Initiator.Peer.Id);
        Assert.NotEqual(first.Initiator.Peer.Fingerprint, second.Initiator.Peer.Fingerprint);
    }

    [Fact]
    public void Long_and_odd_names_are_cut_cleanly_and_control_characters_removed()
    {
        using var a = Keys.New(); using var b = Keys.New();
        string longName = new string('é', 100) + "\u0007\r\n";
        using var hi = Ini(a, longName); using var hr = Res(b);
        hi.Receive(hr.Receive(hi.Start())!);
        // run a second complete pair so the responder sees the initiator's name
        using var i2 = Ini(a, longName); using var r2 = Res(b);
        WirePacket hs3 = i2.Receive(r2.Receive(i2.Start())!)!;
        r2.Receive(hs3);
        string seen = r2.Result.Peer.Name;
        Assert.True(Encoding.UTF8.GetByteCount(seen) <= Protocol.MaxDeviceNameBytes);
        Assert.DoesNotContain('\u0007', seen);
        Assert.DoesNotContain('\n', seen);
        Assert.StartsWith("éé", seen);
    }
}
