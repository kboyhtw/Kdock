#nullable enable
using System;
using System.Numerics;
using System.Security.Cryptography;

namespace Kdock.Wire;

/// <summary>
/// P-256 helpers shared by the device handshake and the server login. Public keys are the 65 byte
/// uncompressed point (0x04 || X || Y). Signatures are ECDSA/SHA-256 in raw 64 byte r||s form.
/// This file has no other dependencies on purpose: Kdock.Meeting compiles it as a linked file.
/// </summary>
public static class P256
{
    public const int PublicKeyLength = 65;
    public const int SignatureLength = 64;

    private static readonly BigInteger Prime = BigInteger.Parse("0FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF", System.Globalization.NumberStyles.HexNumber);
    private static readonly BigInteger B = BigInteger.Parse("05AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B", System.Globalization.NumberStyles.HexNumber);

    /// <summary>True when the bytes are a well formed point that lies on the curve (and is not the point at infinity).</summary>
    public static bool IsValidPublicKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != PublicKeyLength || key[0] != 0x04)
            return false;
        BigInteger x = new BigInteger(key.Slice(1, 32), isUnsigned: true, isBigEndian: true);
        BigInteger y = new BigInteger(key.Slice(33, 32), isUnsigned: true, isBigEndian: true);
        if (x >= Prime || y >= Prime)
            return false;
        BigInteger left = BigInteger.ModPow(y, 2, Prime);
        BigInteger right = ((BigInteger.ModPow(x, 3, Prime) - 3 * x + B) % Prime + Prime) % Prime;
        return left == right;
    }

    public static ECParameters ToParameters(ReadOnlySpan<byte> key)
    {
        if (!IsValidPublicKey(key))
            throw new CryptographicException("Not a valid P-256 public key.");
        return new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = key.Slice(1, 32).ToArray(), Y = key.Slice(33, 32).ToArray() }
        };
    }

    public static byte[] ToUncompressed(ECParameters parameters)
    {
        byte[] x = parameters.Q.X!, y = parameters.Q.Y!;
        byte[] result = new byte[PublicKeyLength];
        result[0] = 0x04;
        x.CopyTo(result, 1 + 32 - x.Length);
        y.CopyTo(result, 33 + 32 - y.Length);
        return result;
    }

    /// <summary>Verifies a raw r||s signature. Any malformed input simply returns false.</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != SignatureLength || !IsValidPublicKey(publicKey))
            return false;
        try
        {
            using ECDsa ecdsa = ECDsa.Create(ToParameters(publicKey));
            return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static string Fingerprint(ReadOnlySpan<byte> publicKey)
    {
        return Convert.ToHexString(SHA256.HashData(publicKey)).ToLowerInvariant();
    }
}
