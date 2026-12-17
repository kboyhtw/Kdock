using System.Text.Json;
using Kdock.Wire;
using Xunit;

namespace Lookit.Security.Tests;

public class VectorTests
{
    [Fact]
    public void Committed_file_matches_the_generator()
    {
        string path = VectorGenerator.VectorsPath;
        bool regenerate = Environment.GetEnvironmentVariable("LOOKIT_REGEN_VECTORS") == "1";
        (byte[]? sigI, byte[]? sigR) = regenerate ? (null, null) : VectorGenerator.ReadCommittedSignatures(path);
        string text = VectorGenerator.Build(sigI, sigR, out _, out _);
        if (!File.Exists(path) || regenerate)
        {
            VectorGenerator.WriteFile(path, text);
            return;
        }
        Assert.Equal(text.ReplaceLineEndings("\n"), File.ReadAllText(path).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Committed_signatures_verify()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(VectorGenerator.VectorsPath));
        JsonElement root = doc.RootElement;
        foreach ((string box, string party) in new[] { ("boxInitiator", "initiator"), ("boxResponder", "responder") })
        {
            byte[] pub = VectorGenerator.FromHex(root.GetProperty(party).GetProperty("identityPublicKey").GetString()!);
            byte[] msg = VectorGenerator.FromHex(root.GetProperty(box).GetProperty("signedMessage").GetString()!);
            byte[] sig = VectorGenerator.FromHex(root.GetProperty(box).GetProperty("signature").GetString()!);
            Assert.True(P256.Verify(pub, msg, sig));
        }
    }

    [Fact]
    public void State_machine_reproduces_every_vector_byte_and_opens_the_frames()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(VectorGenerator.VectorsPath));
        JsonElement root = doc.RootElement;
        byte[] H(JsonElement e, string name) => VectorGenerator.FromHex(e.GetProperty(name).GetString()!);

        var i = VectorGenerator.Initiator();
        var r = VectorGenerator.Responder();
        // Fixed signatures are not reproducible by signing again, so wrap the identities to return the committed ones.
        using var idI = new FixedSigIdentity(new MemoryDeviceIdentity(i.IdentityPrivate, i.IdentityPublic), H(root.GetProperty("boxInitiator"), "signature"));
        using var idR = new FixedSigIdentity(new MemoryDeviceIdentity(r.IdentityPrivate, r.IdentityPublic), H(root.GetProperty("boxResponder"), "signature"));
        using var ephI = VectorGenerator.EphemeralKey(i);
        using var ephR = VectorGenerator.EphemeralKey(r);
        using var hi = new SecureHandshake(HandshakeRole.Initiator, idI, i.Id, i.Kind, i.Name, ephI, i.Nonce);
        using var hr = new SecureHandshake(HandshakeRole.Responder, idR, r.Id, r.Kind, r.Name, ephR, r.Nonce);

        WirePacket hs1 = hi.Start();
        Assert.Equal(H(root.GetProperty("hs1"), "data"), hs1.Data);
        WirePacket hs2 = hr.Receive(hs1)!;
        Assert.Equal(H(root.GetProperty("hs2"), "data"), hs2.Data);
        WirePacket hs3 = hi.Receive(hs2)!;
        Assert.Equal(H(root.GetProperty("hs3"), "data"), hs3.Data);
        WirePacket hs4 = hr.Receive(hs3)!;
        Assert.Equal(H(root.GetProperty("hs4"), "data"), hs4.Data);
        Assert.Null(hi.Receive(hs4));

        Assert.Equal(root.GetProperty("checkNumber").GetInt32(), hi.Result.CheckNumber);
        Assert.Equal(hi.Result.CheckText, hr.Result.CheckText);
        Assert.Equal(root.GetProperty("checkText").GetString(), hi.Result.CheckText);
        Assert.Equal(r.Id, hi.Result.Peer.Id);
        Assert.Equal(r.Name, hi.Result.Peer.Name);
        Assert.Equal(DeviceKind.Phone, hi.Result.Peer.Kind);
        Assert.Equal(i.Id, hr.Result.Peer.Id);

        // The sealed frames: the initiator's channel opens what the responder sealed in the file, and the other way round.
        foreach (JsonElement f in root.GetProperty("framesResponderToInitiator").EnumerateArray())
        {
            byte[] sealedPayload = H(f, "sealedPayload");
            WirePacket p = hi.Result.Channel.Open(sealedPayload);
            Assert.Equal(f.GetProperty("packet").GetProperty("instruction").GetString(), p.Instruction);
            Assert.Equal(H(f.GetProperty("packet"), "data"), p.Data);
            Assert.Equal(f.GetProperty("outerFrame").GetString(), Convert.ToHexString(hr.Result.Channel.Seal(p)).ToLowerInvariant());
        }
        foreach (JsonElement f in root.GetProperty("framesInitiatorToResponder").EnumerateArray())
        {
            WirePacket p = hr.Result.Channel.Open(H(f, "sealedPayload"));
            Assert.Equal(f.GetProperty("packet").GetProperty("instruction").GetString(), p.Instruction);
            Assert.Equal(f.GetProperty("outerFrame").GetString(), Convert.ToHexString(hi.Result.Channel.Seal(p)).ToLowerInvariant());
        }
    }
}

/// <summary>Returns a fixed signature (which must be valid for the data the handshake asks to sign).</summary>
internal sealed class FixedSigIdentity : IDeviceIdentity, IDisposable
{
    private readonly MemoryDeviceIdentity _inner;
    private readonly byte[] _signature;
    public FixedSigIdentity(MemoryDeviceIdentity inner, byte[] signature) { _inner = inner; _signature = signature; }
    public byte[] PublicKey => _inner.PublicKey;
    public string Fingerprint => _inner.Fingerprint;
    public byte[] Sign(ReadOnlySpan<byte> data) => _signature;
    public void Dispose() => _inner.Dispose();
}
