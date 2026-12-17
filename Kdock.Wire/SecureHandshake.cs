using System.Security.Cryptography;
using System.Text;

namespace Kdock.Wire;

public enum HandshakeRole
{
    /// <summary>The side that dialled (TCP connect, or made the call through the server).</summary>
    Initiator,
    /// <summary>The side that accepted (TCP accept, or got the ring).</summary>
    Responder
}

public enum HandshakeFailure
{
    Failed,
    VersionMismatch,
    Timeout
}

/// <summary>The handshake could not be completed. Details are for logs only; never send them to the peer.</summary>
public sealed class HandshakeException : Exception
{
    public HandshakeException(HandshakeFailure reason, string message, Exception? inner = null) : base(message, inner)
    {
        Reason = reason;
    }

    public HandshakeFailure Reason { get; }
}

/// <summary>The other device, as proven by its signature in the handshake.</summary>
public sealed record PeerInfo(string Id, byte[] PublicKey, string Fingerprint, DeviceKind Kind, string Name);

/// <summary>Result of a finished handshake. The caller owns <see cref="Channel"/> and must dispose it.</summary>
public sealed record HandshakeResult(PeerInfo Peer, int CheckNumber, string CheckText, SecureChannel Channel);

/// <summary>
/// Transport independent state machine for the protocol 3 handshake (spec section 2). Feed every received frame to
/// <see cref="Receive"/> and send what it returns; an initiator calls <see cref="Start"/> first. Only the expected next
/// message is accepted. Any problem throws <see cref="HandshakeException"/> (reason Failed) and the object is dead:
/// close the link without telling the peer why. Not thread safe: one reader drives it.
/// </summary>
public sealed class SecureHandshake : IDisposable
{
    private enum Step { New, WaitHs2, WaitHs4, WaitHs1, WaitHs3, Done, Failed }

    private readonly HandshakeRole _role;
    private readonly IDeviceIdentity _identity;
    private readonly string _ownId;
    private readonly DeviceKind _kind;
    private readonly byte[] _ownNameBytes;

    private Step _step = Step.New;
    private ECDiffieHellman? _ephemeral;
    private byte[] _ownE = Array.Empty<byte>();
    private byte[] _ownN = Array.Empty<byte>();
    private byte[] _peerCommit = Array.Empty<byte>();
    private byte[] _hs1Data = Array.Empty<byte>();
    private byte[] _hs2Data = Array.Empty<byte>();
    private byte[] _transcript = Array.Empty<byte>();
    private HandshakeMath.Keys? _keys;
    private HandshakeResult? _result;
    // Fixed values for the known-answer tests only.
    private readonly ECDiffieHellman? _fixedEphemeral;
    private readonly byte[]? _fixedNonce;

    public SecureHandshake(HandshakeRole role, IDeviceIdentity identity, string ownId, DeviceKind kind, string ownName)
        : this(role, identity, ownId, kind, ownName, null, null)
    {
    }

    internal SecureHandshake(HandshakeRole role, IDeviceIdentity identity, string ownId, DeviceKind kind, string ownName, ECDiffieHellman? fixedEphemeral, byte[]? fixedNonce)
    {
        if (!ServerAuth.IsValidId(ownId))
            throw new ArgumentException("A desk ID is 10 digits.", nameof(ownId));
        if (kind != DeviceKind.Pc && kind != DeviceKind.Phone)
            throw new ArgumentException("Unknown device kind.", nameof(kind));
        _role = role;
        _identity = identity;
        _ownId = ownId;
        _kind = kind;
        _ownNameBytes = TrimName(ownName ?? string.Empty);
        _fixedEphemeral = fixedEphemeral;
        _fixedNonce = fixedNonce;
    }

    public HandshakeRole Role => _role;
    public bool IsComplete => _step == Step.Done;
    public HandshakeResult Result => _result ?? throw new InvalidOperationException("The handshake is not finished.");

    /// <summary>Cuts a name to at most 64 UTF-8 bytes without splitting a character.</summary>
    private static byte[] TrimName(string name)
    {
        string text = name.Trim();
        while (Encoding.UTF8.GetByteCount(text) > Protocol.MaxDeviceNameBytes)
            text = text.Substring(0, text.Length - (char.IsLowSurrogate(text[^1]) && text.Length > 1 ? 2 : 1));
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>Initiator only: the first message (hs1) to send, after the plain hello exchange.</summary>
    public WirePacket Start()
    {
        if (_role != HandshakeRole.Initiator || _step != Step.New)
            throw new InvalidOperationException();
        MakeEphemeral();
        byte[] commit = HandshakeMath.Commit(_ownE, _ownN);
        _hs1Data = HandshakeMath.Hs1Data(commit);
        _step = Step.WaitHs2;
        return WirePacket.Binary(Protocol.Hs1, _hs1Data);
    }

    /// <summary>Processes one received frame. Returns the frame to send back, or null when there is nothing to send.</summary>
    public WirePacket? Receive(WirePacket packet)
    {
        try
        {
            if (packet == null || packet.Type != WirePacketType.Binary)
                throw Bad();
            byte[] data = packet.Data ?? Array.Empty<byte>();
            switch (_step)
            {
                case Step.New when _role == HandshakeRole.Responder:
                    _step = Step.WaitHs1;
                    return Receive(packet);
                case Step.WaitHs1 when packet.Instruction == Protocol.Hs1:
                    return OnHs1(data);
                case Step.WaitHs2 when packet.Instruction == Protocol.Hs2:
                    return OnHs2(data);
                case Step.WaitHs3 when packet.Instruction == Protocol.Hs3:
                    return OnHs3(data);
                case Step.WaitHs4 when packet.Instruction == Protocol.Hs4:
                    OnHs4(data);
                    return null;
                default:
                    throw Bad();
            }
        }
        catch (HandshakeException)
        {
            Kill();
            throw;
        }
        catch (Exception ex) when (ex is CryptographicException || ex is ArgumentException || ex is FormatException || ex is DecoderFallbackException)
        {
            Kill();
            throw new HandshakeException(HandshakeFailure.Failed, "The handshake failed.", ex);
        }
    }

    private static HandshakeException Bad() => new(HandshakeFailure.Failed, "The handshake failed.");

    private void MakeEphemeral()
    {
        _ephemeral = _fixedEphemeral ?? ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        _ownE = P256.ToUncompressed(_ephemeral.ExportParameters(false));
        _ownN = _fixedNonce != null ? (byte[])_fixedNonce.Clone() : RandomNumberGenerator.GetBytes(HandshakeMath.NonceLength);
    }

    // ---- responder ----

    private WirePacket OnHs1(byte[] data)
    {
        if (data.Length != 1 + HandshakeMath.CommitLength || data[0] != HandshakeMath.Version)
            throw Bad();
        _hs1Data = data;
        _peerCommit = data.AsSpan(1).ToArray();
        MakeEphemeral();
        _hs2Data = HandshakeMath.Hs2Data(_ownE, _ownN);
        _step = Step.WaitHs3;
        return WirePacket.Binary(Protocol.Hs2, _hs2Data);
    }

    private WirePacket OnHs3(byte[] data)
    {
        int head = HandshakeMath.PublicLength + HandshakeMath.NonceLength;
        if (data.Length < head + HandshakeMath.MinPlaintext + HandshakeMath.TagLength || data.Length > head + HandshakeMath.MaxPlaintext + HandshakeMath.TagLength)
            throw Bad();
        byte[] eI = data.AsSpan(0, HandshakeMath.PublicLength).ToArray();
        byte[] nI = data.AsSpan(HandshakeMath.PublicLength, HandshakeMath.NonceLength).ToArray();
        byte[] expected = HandshakeMath.Commit(eI, nI);
        if (!CryptographicOperations.FixedTimeEquals(expected, _peerCommit))
            throw Bad();
        if (!P256.IsValidPublicKey(eI))
            throw Bad();

        _transcript = HandshakeMath.Transcript(_hs1Data, _hs2Data, eI, nI);
        DeriveKeys(eI);

        byte[]? plaintext = HandshakeMath.OpenBox(_keys!.HsI2R, data.AsSpan(head));
        if (plaintext == null)
            throw Bad();
        PeerInfo peer = ParsePeer(plaintext, HandshakeMath.RoleInitiator);

        byte[] hs4 = BuildBox(HandshakeMath.RoleResponder, _keys.HsR2I);
        Finish(peer, sendKey: _keys.DataR2I, receiveKey: _keys.DataI2R);
        return WirePacket.Binary(Protocol.Hs4, hs4);
    }

    // ---- initiator ----

    private WirePacket OnHs2(byte[] data)
    {
        if (data.Length != 1 + HandshakeMath.PublicLength + HandshakeMath.NonceLength || data[0] != HandshakeMath.Version)
            throw Bad();
        byte[] eR = data.AsSpan(1, HandshakeMath.PublicLength).ToArray();
        if (!P256.IsValidPublicKey(eR))
            throw Bad();
        _hs2Data = data;
        _transcript = HandshakeMath.Transcript(_hs1Data, _hs2Data, _ownE, _ownN);
        DeriveKeys(eR);
        byte[] box = BuildBox(HandshakeMath.RoleInitiator, _keys!.HsI2R);
        _step = Step.WaitHs4;
        return WirePacket.Binary(Protocol.Hs3, HandshakeMath.Concat(_ownE, _ownN, box));
    }

    private void OnHs4(byte[] data)
    {
        byte[]? plaintext = HandshakeMath.OpenBox(_keys!.HsR2I, data);
        if (plaintext == null)
            throw Bad();
        PeerInfo peer = ParsePeer(plaintext, HandshakeMath.RoleResponder);
        Finish(peer, sendKey: _keys.DataI2R, receiveKey: _keys.DataR2I);
    }

    // ---- shared ----

    private void DeriveKeys(byte[] peerEphemeral)
    {
        using ECDiffieHellman peer = ECDiffieHellman.Create(P256.ToParameters(peerEphemeral));
        byte[] z = _ephemeral!.DeriveRawSecretAgreement(peer.PublicKey);
        byte[] prk = HandshakeMath.Prk(z, _transcript);
        _keys = HandshakeMath.Derive(prk);
        CryptographicOperations.ZeroMemory(z);
        CryptographicOperations.ZeroMemory(prk);
    }

    private byte[] BuildBox(byte role, byte[] hsKey)
    {
        byte[] before = HandshakeMath.PlaintextBeforeSig(_ownId, _identity.PublicKey, _kind, _ownNameBytes);
        byte[] signature = _identity.Sign(HandshakeMath.SigMessage(role, _transcript, before));
        if (signature.Length != HandshakeMath.SignatureLength)
            throw new CryptographicException("The identity returned a bad signature.");
        return HandshakeMath.SealBox(hsKey, HandshakeMath.Concat(before, signature));
    }

    private PeerInfo ParsePeer(byte[] plaintext, byte peerRole)
    {
        if (plaintext.Length < HandshakeMath.MinPlaintext)
            throw Bad();
        int o = 0;
        string id = Encoding.ASCII.GetString(plaintext, o, HandshakeMath.IdLength);
        o += HandshakeMath.IdLength;
        if (!ServerAuth.IsValidId(id))
            throw Bad();
        byte[] pub = plaintext.AsSpan(o, HandshakeMath.PublicLength).ToArray();
        o += HandshakeMath.PublicLength;
        byte kind = plaintext[o++];
        int nameLength = plaintext[o++];
        if ((kind != (byte)DeviceKind.Pc && kind != (byte)DeviceKind.Phone)
            || nameLength > Protocol.MaxDeviceNameBytes
            || plaintext.Length != o + nameLength + HandshakeMath.SignatureLength)
            throw Bad();
        string name = new UTF8Encoding(false, true).GetString(plaintext, o, nameLength);
        o += nameLength;
        if (!P256.IsValidPublicKey(pub))
            throw Bad();
        byte[] before = plaintext.AsSpan(0, o).ToArray();
        byte[] signature = plaintext.AsSpan(o, HandshakeMath.SignatureLength).ToArray();
        if (!P256.Verify(pub, HandshakeMath.SigMessage(peerRole, _transcript, before), signature))
            throw Bad();
        return new PeerInfo(id, pub, P256.Fingerprint(pub), (DeviceKind)kind, CleanName(name));
    }

    /// <summary>The name is untrusted text from the other device: control characters become spaces.</summary>
    private static string CleanName(string name)
    {
        StringBuilder sb = new(name.Length);
        foreach (char c in name)
            sb.Append(char.IsControl(c) ? ' ' : c);
        return sb.ToString().Trim();
    }

    private void Finish(PeerInfo peer, byte[] sendKey, byte[] receiveKey)
    {
        int number = HandshakeMath.CheckNumber(_keys!.Check);
        _result = new HandshakeResult(peer, number, HandshakeMath.CheckText(number), new SecureChannel(sendKey, receiveKey));
        _step = Step.Done;
        Wipe();
    }

    private void Kill()
    {
        _step = Step.Failed;
        Wipe();
    }

    private void Wipe()
    {
        _keys?.Wipe();
        if (_ephemeral != null && !ReferenceEquals(_ephemeral, _fixedEphemeral))
            _ephemeral.Dispose();
        _ephemeral = null;
    }

    public void Dispose()
    {
        Wipe();
        if (_step != Step.Done)
            _step = Step.Failed;
    }
}
