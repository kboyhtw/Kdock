using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kdock.Wire;

namespace Lookit.Security.Tests;

/// <summary>
/// Builds tests/vectors/v3.json, the known-answer file the phone (Dart) tests read too.
/// Everything is deterministic from the labels below, except the two ECDSA signatures: those are read from the committed file
/// (and checked to be valid for the recomputed message) so the file stays byte for byte stable. All keys here are throwaway
/// test keys derived from public labels. Never use them for anything real.
/// </summary>
internal static class VectorGenerator
{
    public static string VectorsDirectory([CallerFilePath] string here = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "vectors"));

    public static string VectorsPath => Path.Combine(VectorsDirectory(), "v3.json");

    public sealed record Party(string Id, DeviceKind Kind, string Name, byte[] IdentityPrivate, byte[] IdentityPublic, byte[] EphPrivate, byte[] EphPublic, byte[] Nonce)
    {
        public byte[] NameBytes => Encoding.UTF8.GetBytes(Name);
    }

    public static Party MakeParty(string label, string id, DeviceKind kind, string name)
    {
        byte[] idPriv = P256Math.Scalar("lookit v3 test vector identity " + label);
        byte[] ephPriv = P256Math.Scalar("lookit v3 test vector ephemeral " + label);
        return new Party(id, kind, name, idPriv, P256Math.PublicFromPrivate(idPriv), ephPriv, P256Math.PublicFromPrivate(ephPriv),
            P256Math.Scalar("lookit v3 test vector nonce " + label));
    }

    public static Party Initiator() => MakeParty("initiator", "4000000001", DeviceKind.Pc, "Test PC");
    public static Party Responder() => MakeParty("responder", "4000000002", DeviceKind.Phone, "Test phone é");

    public static ECDiffieHellman EphemeralKey(Party p)
    {
        ECParameters parameters = P256.ToParameters(p.EphPublic);
        parameters.D = p.EphPrivate;
        return ECDiffieHellman.Create(parameters);
    }

    private static string Hex(ReadOnlySpan<byte> b) => Convert.ToHexString(b).ToLowerInvariant();

    public static byte[] FromHex(string hex) => Convert.FromHexString(hex);

    public static string Build(byte[]? signatureI, byte[]? signatureR, out byte[] usedSigI, out byte[] usedSigR)
    {
        Party i = Initiator(), r = Responder();
        using ECDiffieHellman ephI = EphemeralKey(i), ephR = EphemeralKey(r);

        byte[] commit = HandshakeMath.Commit(i.EphPublic, i.Nonce);
        byte[] hs1 = HandshakeMath.Hs1Data(commit);
        byte[] hs2 = HandshakeMath.Hs2Data(r.EphPublic, r.Nonce);
        byte[] t = HandshakeMath.Transcript(hs1, hs2, i.EphPublic, i.Nonce);
        using ECDiffieHellman peerR = ECDiffieHellman.Create(P256.ToParameters(r.EphPublic));
        byte[] z = ephI.DeriveRawSecretAgreement(peerR.PublicKey);
        byte[] prk = HandshakeMath.Prk(z, t);
        HandshakeMath.Keys keys = HandshakeMath.Derive(prk);
        int check = HandshakeMath.CheckNumber(keys.Check);

        (byte[] before, byte[] sigMsg, byte[] sig, byte[] plain, byte[] box) Box(Party p, byte role, byte[] hsKey, byte[]? fixedSig)
        {
            byte[] beforeSig = HandshakeMath.PlaintextBeforeSig(p.Id, p.IdentityPublic, p.Kind, p.NameBytes);
            byte[] message = HandshakeMath.SigMessage(role, t, beforeSig);
            byte[] signature = fixedSig;
            if (signature == null || !P256.Verify(p.IdentityPublic, message, signature))
            {
                using MemoryDeviceIdentity identity = new(p.IdentityPrivate, p.IdentityPublic);
                signature = identity.Sign(message);
            }
            byte[] plaintext = HandshakeMath.Concat(beforeSig, signature);
            return (beforeSig, message, signature, plaintext, HandshakeMath.SealBox(hsKey, plaintext));
        }

        var boxI = Box(i, HandshakeMath.RoleInitiator, keys.HsI2R, signatureI);
        var boxR = Box(r, HandshakeMath.RoleResponder, keys.HsR2I, signatureR);
        usedSigI = boxI.sig;
        usedSigR = boxR.sig;
        byte[] hs3 = HandshakeMath.Concat(i.EphPublic, i.Nonce, boxI.box);
        byte[] hs4 = boxR.box;

        using MemoryStream ms = new();
        using (Utf8JsonWriter w = new(ms, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 3);
            w.WriteString("warning", "Throwaway test keys derived from public labels. Never use any of these keys for anything real.");
            w.WriteString("notes", "All hex is lowercase. Frames are 'outer frames': int32 LE length then payload. A WirePacket payload is: type(1) || int32 LE instructionLength || int32 LE dataLength || instruction UTF-8 || data. Packet types: 0 Binary, 1 String, 2 Image. Signatures are raw 64 byte r||s; they are random per signing, so these two are fixed values that verify.");

            w.WriteStartObject("labels");
            foreach ((string k, string v) in new[] {
                ("commit", "lookit-commit-v3"), ("transcript", "lookit-hs-v3"), ("signature", "lookit-sig-v3"),
                ("hsI2R", "lookit hs i2r"), ("hsR2I", "lookit hs r2i"), ("dataI2R", "lookit data i2r"), ("dataR2I", "lookit data r2i"), ("check", "lookit check") })
                w.WriteString(k, v);
            w.WriteEndObject();

            WriteParty(w, "initiator", i);
            WriteParty(w, "responder", r);

            byte[] helloFrame = WireFrameCodec.Encode(WirePacket.Text(Protocol.HelloText()));
            w.WriteStartObject("hello");
            w.WriteString("text", Protocol.HelloText());
            w.WriteString("frame", Hex(helloFrame));
            w.WriteEndObject();

            w.WriteString("commit", Hex(commit));
            WriteMessage(w, "hs1", Protocol.Hs1, hs1);
            WriteMessage(w, "hs2", Protocol.Hs2, hs2);
            WriteMessage(w, "hs3", Protocol.Hs3, hs3);
            WriteMessage(w, "hs4", Protocol.Hs4, hs4);
            w.WriteString("T", Hex(t));
            w.WriteString("Z", Hex(z));
            w.WriteString("PRK", Hex(prk));
            w.WriteStartObject("keys");
            w.WriteString("hsI2R", Hex(keys.HsI2R));
            w.WriteString("hsR2I", Hex(keys.HsR2I));
            w.WriteString("dataI2R", Hex(keys.DataI2R));
            w.WriteString("dataR2I", Hex(keys.DataR2I));
            w.WriteString("check8", Hex(keys.Check));
            w.WriteEndObject();
            w.WriteNumber("checkNumber", check);
            w.WriteString("checkText", HandshakeMath.CheckText(check));

            WriteBox(w, "boxInitiator", boxI);
            WriteBox(w, "boxResponder", boxR);

            WriteFrames(w, "framesInitiatorToResponder", keys.DataI2R, new[]
            {
                WirePacket.Text(Protocol.Message, "Hello Lookit"),
                WirePacket.Binary("remote:frame", Enumerable.Range(0, 64).Select(n => (byte)n).ToArray()),
                WirePacket.Text("access:cancel")
            });
            WriteFrames(w, "framesResponderToInitiator", keys.DataR2I, new[]
            {
                WirePacket.Text("access:ok:once"),
                new WirePacket(WirePacketType.Image, "remote:cursor", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94, 95, 96, 97, 98, 99, 100 }),
                WirePacket.Text("ping")
            });
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray()) + "\n";
    }

    private static void WriteParty(Utf8JsonWriter w, string name, Party p)
    {
        w.WriteStartObject(name);
        w.WriteString("id", p.Id);
        w.WriteNumber("kind", (int)p.Kind);
        w.WriteString("name", p.Name);
        w.WriteString("nameUtf8", Hex(p.NameBytes));
        w.WriteString("identityPrivateKey", Hex(p.IdentityPrivate));
        w.WriteString("identityPublicKey", Hex(p.IdentityPublic));
        w.WriteString("fingerprint", P256.Fingerprint(p.IdentityPublic));
        w.WriteString("ephemeralPrivateKey", Hex(p.EphPrivate));
        w.WriteString("ephemeralPublicKey", Hex(p.EphPublic));
        w.WriteString("nonce", Hex(p.Nonce));
        w.WriteEndObject();
    }

    private static void WriteMessage(Utf8JsonWriter w, string name, string instruction, byte[] data)
    {
        w.WriteStartObject(name);
        w.WriteString("instruction", instruction);
        w.WriteNumber("packetType", 0);
        w.WriteString("data", Hex(data));
        w.WriteString("outerFrame", Hex(WireFrameCodec.Encode(WirePacket.Binary(instruction, data))));
        w.WriteEndObject();
    }

    private static void WriteBox(Utf8JsonWriter w, string name, (byte[] before, byte[] sigMsg, byte[] sig, byte[] plain, byte[] box) b)
    {
        w.WriteStartObject(name);
        w.WriteString("plaintextBeforeSig", Hex(b.before));
        w.WriteString("signedMessage", Hex(b.sigMsg));
        w.WriteString("signature", Hex(b.sig));
        w.WriteString("plaintext", Hex(b.plain));
        w.WriteString("box", Hex(b.box));
        w.WriteEndObject();
    }

    private static void WriteFrames(Utf8JsonWriter w, string name, byte[] dataKey, WirePacket[] packets)
    {
        w.WriteStartArray(name);
        for (int n = 0; n < packets.Length; n++)
        {
            WirePacket packet = packets[n];
            byte[] plain = new byte[WireFrameCodec.PayloadLength(packet)];
            WireFrameCodec.WritePayload(packet, plain);
            byte[] nonce = HandshakeMath.DataNonce((ulong)n);
            byte[] sealedPayload = new byte[plain.Length + 16];
            using (AesGcm aes = new(dataKey, 16))
                aes.Encrypt(nonce, plain, sealedPayload.AsSpan(0, plain.Length), sealedPayload.AsSpan(plain.Length));
            byte[] outer = new byte[4 + sealedPayload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(outer, sealedPayload.Length);
            sealedPayload.CopyTo(outer, 4);
            w.WriteStartObject();
            w.WriteNumber("counter", n);
            w.WriteString("nonce", Hex(nonce));
            w.WriteStartObject("packet");
            w.WriteNumber("type", (int)packet.Type);
            w.WriteString("instruction", packet.Instruction);
            w.WriteString("data", Hex(packet.Data));
            w.WriteEndObject();
            w.WriteString("plainPayload", Hex(plain));
            w.WriteString("sealedPayload", Hex(sealedPayload));
            w.WriteString("outerFrame", Hex(outer));
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    /// <summary>Reads the two signatures of the committed file, if there is one.</summary>
    public static (byte[]? i, byte[]? r) ReadCommittedSignatures(string path)
    {
        if (!File.Exists(path))
            return (null, null);
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        return (FromHex(doc.RootElement.GetProperty("boxInitiator").GetProperty("signature").GetString()!),
                FromHex(doc.RootElement.GetProperty("boxResponder").GetProperty("signature").GetString()!));
    }

    /// <summary>Writes the file to a temporary name and renames it when complete.</summary>
    public static void WriteFile(string path, string text)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}
