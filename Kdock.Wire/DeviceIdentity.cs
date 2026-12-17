using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;

namespace Kdock.Wire;

public enum DeviceKind : byte
{
    Pc = 1,
    Phone = 2
}

/// <summary>A device's long term ECDSA P-256 key. Public key = 65 byte uncompressed point; signatures are raw 64 byte r||s.</summary>
public interface IDeviceIdentity
{
    byte[] PublicKey { get; }
    /// <summary>SHA-256 of the public key, lowercase hex.</summary>
    string Fingerprint { get; }
    byte[] Sign(ReadOnlySpan<byte> data);
}

/// <summary>A key held in memory only. For tests and tools; real devices use <see cref="CngDeviceIdentity"/> or the phone keystore.</summary>
public sealed class MemoryDeviceIdentity : IDeviceIdentity, IDisposable
{
    private readonly ECDsa _key;
    private readonly object _gate = new();

    public MemoryDeviceIdentity()
    {
        _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        PublicKey = P256.ToUncompressed(_key.ExportParameters(false));
        Fingerprint = P256.Fingerprint(PublicKey);
    }

    /// <summary>Loads a key from its private scalar and public point (used for the fixed test vectors).</summary>
    public MemoryDeviceIdentity(ReadOnlySpan<byte> privateScalar, ReadOnlySpan<byte> publicKey)
    {
        ECParameters p = P256.ToParameters(publicKey);
        p.D = privateScalar.ToArray();
        _key = ECDsa.Create(p);
        PublicKey = publicKey.ToArray();
        Fingerprint = P256.Fingerprint(PublicKey);
    }

    public byte[] PublicKey { get; }
    public string Fingerprint { get; }

    public byte[] Sign(ReadOnlySpan<byte> data)
    {
        lock (_gate)
            return _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public void Dispose() => _key.Dispose();
}

/// <summary>
/// The PC's persisted key: a CNG key in the Microsoft Software Key Storage Provider, current user, not exportable.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class CngDeviceIdentity : IDeviceIdentity, IDisposable
{
    public const string BaseKeyName = "Lookit Device Key v3";

    private readonly CngKey _key;
    private readonly ECDsaCng _ecdsa;
    private readonly object _gate = new();

    private CngDeviceIdentity(CngKey key)
    {
        _key = key;
        _ecdsa = new ECDsaCng(key);
        PublicKey = P256.ToUncompressed(_ecdsa.ExportParameters(false));
        Fingerprint = P256.Fingerprint(PublicKey);
    }

    public byte[] PublicKey { get; }
    public string Fingerprint { get; }

    /// <summary>Key name for a data folder: the base name, or with a data directory plus "-" and the first 16 hex of SHA-256 of the full lowercase path.</summary>
    public static string KeyName(string? dataDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
            return BaseKeyName;
        string full = Path.GetFullPath(dataDirectory).ToLowerInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full))).ToLowerInvariant();
        return BaseKeyName + "-" + hash.Substring(0, 16);
    }

    /// <summary>Opens the key, creating it on first use. Two processes creating at the same time end up with the same key.</summary>
    public static CngDeviceIdentity OpenOrCreate(string? dataDirectory = null)
    {
        string name = KeyName(dataDirectory);
        CngProvider provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        // The software key provider lets a second Create silently replace the first key, so creation is serialised with a named
        // mutex (works across processes of the same user session). Whoever comes second finds the key and opens it.
        string mutexName = "Local\\LookitKey-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))).Substring(0, 24);
        using Mutex mutex = new(false, mutexName);
        try { mutex.WaitOne(TimeSpan.FromSeconds(20)); }
        catch (AbandonedMutexException) { }
        try
        {
            return OpenOrCreateLocked(name, provider);
        }
        finally
        {
            try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }
    }

    private static CngDeviceIdentity OpenOrCreateLocked(string name, CngProvider provider)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (CngKey.Exists(name, provider, CngKeyOpenOptions.None))
                    return new CngDeviceIdentity(CngKey.Open(name, provider, CngKeyOpenOptions.None));
                CngKeyCreationParameters parameters = new()
                {
                    Provider = provider,
                    ExportPolicy = CngExportPolicies.None,
                    KeyCreationOptions = CngKeyCreationOptions.None // current user, not machine wide
                };
                return new CngDeviceIdentity(CngKey.Create(CngAlgorithm.ECDsaP256, name, parameters));
            }
            catch (CryptographicException) when (attempt < 4)
            {
                // The other process created it between Exists and Create, or is still finishing: try again and open it.
                Thread.Sleep(50 * (attempt + 1));
            }
        }
        throw new CryptographicException("Could not open the device key.");
    }

    /// <summary>Deletes the key (used by tests and when a desk is reset). A missing key is not an error.</summary>
    public static void DeleteKey(string? dataDirectory = null)
    {
        string name = KeyName(dataDirectory);
        CngProvider provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        if (!CngKey.Exists(name, provider, CngKeyOpenOptions.None))
            return;
        using CngKey key = CngKey.Open(name, provider, CngKeyOpenOptions.None);
        key.Delete();
    }

    public byte[] Sign(ReadOnlySpan<byte> data)
    {
        lock (_gate)
            return _ecdsa.SignData(data.ToArray(), HashAlgorithmName.SHA256);
    }

    public void Dispose()
    {
        _ecdsa.Dispose();
        _key.Dispose();
    }
}
