using System.Numerics;
using System.Security.Cryptography;

namespace Lookit.Security.Tests;

/// <summary>Computes the public point of a P-256 private scalar (affine double and add). Only for building deterministic test keys.</summary>
internal static class P256Math
{
    private static readonly BigInteger P = BigInteger.Parse("0FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF", System.Globalization.NumberStyles.HexNumber);
    private static readonly BigInteger N = BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", System.Globalization.NumberStyles.HexNumber);
    private static readonly BigInteger Gx = BigInteger.Parse("06B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296", System.Globalization.NumberStyles.HexNumber);
    private static readonly BigInteger Gy = BigInteger.Parse("04FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5", System.Globalization.NumberStyles.HexNumber);

    private static BigInteger Mod(BigInteger v) => ((v % P) + P) % P;
    private static BigInteger Inv(BigInteger v) => BigInteger.ModPow(Mod(v), P - 2, P);

    private static (BigInteger x, BigInteger y)? Add((BigInteger x, BigInteger y)? a, (BigInteger x, BigInteger y)? b)
    {
        if (a == null) return b;
        if (b == null) return a;
        var (x1, y1) = a.Value;
        var (x2, y2) = b.Value;
        BigInteger l;
        if (x1 == x2)
        {
            if (Mod(y1 + y2) == 0) return null;
            l = Mod(3 * x1 * x1 - 3) * Inv(2 * y1) % P;
        }
        else
            l = Mod(y2 - y1) * Inv(x2 - x1) % P;
        BigInteger x3 = Mod(l * l - x1 - x2);
        return (x3, Mod(l * (x1 - x3) - y1));
    }

    public static byte[] PublicFromPrivate(byte[] d)
    {
        BigInteger k = new(d, isUnsigned: true, isBigEndian: true);
        if (k <= 0 || k >= N) throw new ArgumentException("bad scalar");
        (BigInteger, BigInteger)? result = null;
        (BigInteger, BigInteger)? add = (Gx, Gy);
        while (k > 0)
        {
            if (!k.IsEven) result = Add(result, add);
            add = Add(add, add);
            k >>= 1;
        }
        byte[] pub = new byte[65];
        pub[0] = 4;
        result!.Value.Item1.TryWriteBytes(pub.AsSpan(1, 32), out int w1, isUnsigned: true, isBigEndian: true);
        result.Value.Item2.TryWriteBytes(pub.AsSpan(33, 32), out int w2, isUnsigned: true, isBigEndian: true);
        // right align (numbers shorter than 32 bytes)
        if (w1 < 32) { Array.Copy(pub, 1, pub, 1 + 32 - w1, w1); Array.Clear(pub, 1, 32 - w1); }
        if (w2 < 32) { Array.Copy(pub, 33, pub, 33 + 32 - w2, w2); Array.Clear(pub, 33, 32 - w2); }
        return pub;
    }

    public static byte[] Scalar(string label) => SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(label));
}
