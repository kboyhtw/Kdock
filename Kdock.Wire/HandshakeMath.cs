using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Kdock.Wire;

/// <summary>The pure functions of the protocol 3 handshake (spec section 2). Internal; the state machine and the known-answer tests use it.</summary>
internal static class HandshakeMath
{
    public const int PublicLength = P256.PublicKeyLength; // 65
    public const int NonceLength = 32;
    public const int CommitLength = 32;
    public const int SignatureLength = P256.SignatureLength; // 64
    public const int TagLength = Protocol.TagBytes;
    public const int IdLength = Protocol.DeskIdLength;
    public const byte Version = 3;
    public const byte RoleInitiator = (byte)'I';
    public const byte RoleResponder = (byte)'R';

    /// <summary>id + pub + kind + nameLen + sig, with an empty name.</summary>
    public const int MinPlaintext = IdLength + PublicLength + 2 + SignatureLength;
    public const int MaxPlaintext = MinPlaintext + Protocol.MaxDeviceNameBytes;

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    public static byte[] Concat(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b = default, ReadOnlySpan<byte> c = default, ReadOnlySpan<byte> d = default, ReadOnlySpan<byte> e = default)
    {
        byte[] result = new byte[a.Length + b.Length + c.Length + d.Length + e.Length];
        int o = 0;
        a.CopyTo(result.AsSpan(o)); o += a.Length;
        b.CopyTo(result.AsSpan(o)); o += b.Length;
        c.CopyTo(result.AsSpan(o)); o += c.Length;
        d.CopyTo(result.AsSpan(o)); o += d.Length;
        e.CopyTo(result.AsSpan(o));
        return result;
    }

    public static byte[] Commit(ReadOnlySpan<byte> ephemeral, ReadOnlySpan<byte> nonce)
        => SHA256.HashData(Concat(Ascii("lookit-commit-v3"), ephemeral, nonce));

    public static byte[] Hs1Data(ReadOnlySpan<byte> commit) => Concat(new byte[] { Version }, commit);
    public static byte[] Hs2Data(ReadOnlySpan<byte> ephemeralR, ReadOnlySpan<byte> nonceR) => Concat(new byte[] { Version }, ephemeralR, nonceR);

    public static byte[] Transcript(ReadOnlySpan<byte> hs1Data, ReadOnlySpan<byte> hs2Data, ReadOnlySpan<byte> ephemeralI, ReadOnlySpan<byte> nonceI)
        => SHA256.HashData(Concat(Ascii("lookit-hs-v3"), hs1Data, hs2Data, ephemeralI, nonceI));

    public static byte[] Prk(ReadOnlySpan<byte> sharedX, ReadOnlySpan<byte> transcript)
        => HKDF.Extract(HashAlgorithmName.SHA256, sharedX.ToArray(), transcript.ToArray());

    internal sealed class Keys
    {
        public byte[] HsI2R = null!, HsR2I = null!, DataI2R = null!, DataR2I = null!, Check = null!;

        public void Wipe()
        {
            CryptographicOperations.ZeroMemory(HsI2R);
            CryptographicOperations.ZeroMemory(HsR2I);
            CryptographicOperations.ZeroMemory(DataI2R);
            CryptographicOperations.ZeroMemory(DataR2I);
        }
    }

    public static Keys Derive(byte[] prk) => new()
    {
        HsI2R = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Ascii("lookit hs i2r")),
        HsR2I = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Ascii("lookit hs r2i")),
        DataI2R = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Ascii("lookit data i2r")),
        DataR2I = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Ascii("lookit data r2i")),
        Check = HKDF.Expand(HashAlgorithmName.SHA256, prk, 8, Ascii("lookit check"))
    };

    public static int CheckNumber(ReadOnlySpan<byte> check8) => (int)(BinaryPrimitives.ReadUInt64BigEndian(check8) % 1_000_000UL);

    public static string CheckText(int number) => number.ToString("D6").Insert(3, " ");

    /// <summary>id || pub || kind || nameLen || name (everything the signature covers by hash).</summary>
    public static byte[] PlaintextBeforeSig(string id, ReadOnlySpan<byte> pub, DeviceKind kind, ReadOnlySpan<byte> name)
    {
        if (id.Length != IdLength || name.Length > Protocol.MaxDeviceNameBytes || pub.Length != PublicLength)
            throw new ArgumentException("Bad identity fields.");
        return Concat(Ascii(id), pub, new byte[] { (byte)kind, (byte)name.Length }, name);
    }

    /// <summary>"lookit-sig-v3" || role || T || SHA256(plaintext before sig).</summary>
    public static byte[] SigMessage(byte role, ReadOnlySpan<byte> transcript, ReadOnlySpan<byte> plaintextBeforeSig)
        => Concat(Ascii("lookit-sig-v3"), new byte[] { role }, transcript, SHA256.HashData(plaintextBeforeSig));

    /// <summary>AES-256-GCM, 12 zero bytes nonce, no AAD. Output = ciphertext || tag.</summary>
    public static byte[] SealBox(byte[] key, ReadOnlySpan<byte> plaintext)
    {
        byte[] output = new byte[plaintext.Length + TagLength];
        using AesGcm aes = new(key, TagLength);
        aes.Encrypt(new byte[12], plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length, TagLength));
        return output;
    }

    /// <summary>Returns null when the box is the wrong size or fails authentication.</summary>
    public static byte[]? OpenBox(byte[] key, ReadOnlySpan<byte> box)
    {
        if (box.Length < MinPlaintext + TagLength || box.Length > MaxPlaintext + TagLength)
            return null;
        byte[] plaintext = new byte[box.Length - TagLength];
        try
        {
            using AesGcm aes = new(key, TagLength);
            aes.Decrypt(new byte[12], box[..^TagLength], box[^TagLength..], plaintext);
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public static byte[] DataNonce(ulong counter)
    {
        byte[] nonce = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), counter);
        return nonce;
    }
}
