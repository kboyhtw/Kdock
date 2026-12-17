#nullable enable
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kdock.Wire;

/// <summary>
/// The login a device performs on the server's /api/events socket (spec section 4). Client and server both use this
/// class so the signed bytes cannot drift apart. No dependencies on the rest of Kdock.Wire (the server compiles this
/// file as a link).
/// </summary>
public static class ServerAuth
{
    public const int Version = 3;
    public const int NonceLength = 32;
    public const string SignatureLabel = "lookit-server-v3";

    /// <summary>Host as the client dialled it: lowercase, no port. IPv6 literals keep their brackets.</summary>
    public static string NormalizeHost(string host)
    {
        string h = (host ?? string.Empty).Trim().ToLowerInvariant();
        if (h.StartsWith('['))
        {
            int close = h.IndexOf(']');
            return close > 0 ? h.Substring(0, close + 1) : h;
        }
        int colon = h.IndexOf(':');
        return colon >= 0 ? h.Substring(0, colon) : h;
    }

    /// <summary>"lookit-server-v3" || nonce || id ASCII || SHA256(host UTF-8).</summary>
    public static byte[] SignedBytes(ReadOnlySpan<byte> nonce, string id, string host)
    {
        byte[] label = Encoding.ASCII.GetBytes(SignatureLabel);
        byte[] idBytes = Encoding.ASCII.GetBytes(id);
        byte[] hostHash = SHA256.HashData(Encoding.UTF8.GetBytes(NormalizeHost(host)));
        byte[] result = new byte[label.Length + nonce.Length + idBytes.Length + hostHash.Length];
        int o = 0;
        label.CopyTo(result, o); o += label.Length;
        nonce.CopyTo(result.AsSpan(o)); o += nonce.Length;
        idBytes.CopyTo(result, o); o += idBytes.Length;
        hostHash.CopyTo(result, o);
        return result;
    }

    public static bool IsValidId(string? id)
    {
        if (id == null || id.Length != 10)
            return false;
        foreach (char c in id)
            if (c < '0' || c > '9')
                return false;
        return true;
    }

    /// <summary>Client side: the JSON text of the auth message. <paramref name="sign"/> must return a raw 64 byte signature.</summary>
    public static string CreateAuthMessage(ReadOnlySpan<byte> nonce, string id, ReadOnlySpan<byte> publicKey, string host, Func<byte[], byte[]> sign)
    {
        string normalized = NormalizeHost(host);
        byte[] signature = sign(SignedBytes(nonce, id, normalized));
        return JsonSerializer.Serialize(new
        {
            type = "auth",
            v = Version,
            id,
            key = Convert.ToBase64String(publicKey),
            host = normalized,
            sig = Convert.ToBase64String(signature)
        });
    }

    /// <summary>Server side: true when the signature is valid for this nonce, id and host and the key is a real P-256 point.</summary>
    public static bool Verify(ReadOnlySpan<byte> nonce, string id, string host, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signature)
    {
        if (nonce.Length != NonceLength || !IsValidId(id))
            return false;
        return P256.Verify(publicKey, SignedBytes(nonce, id, host), signature);
    }

    /// <summary>Client side: reads the "challenge" message. Returns false for anything else.</summary>
    public static bool TryParseChallenge(string json, out byte[] nonce)
    {
        nonce = Array.Empty<byte>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || root.GetProperty("type").GetString() != "challenge"
                || root.GetProperty("v").GetInt32() != Version)
                return false;
            byte[] n = Convert.FromBase64String(root.GetProperty("nonce").GetString() ?? "");
            if (n.Length != NonceLength)
                return false;
            nonce = n;
            return true;
        }
        catch (Exception ex) when (ex is JsonException || ex is FormatException || ex is KeyNotFoundException || ex is InvalidOperationException)
        {
            return false;
        }
    }
}
