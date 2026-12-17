using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Kdock.Wire;

/// <summary>Thrown when a sealed frame is altered, repeated, reordered, missing or not sealed at all. The link must be closed.</summary>
public sealed class SecureChannelException : Exception
{
    public SecureChannelException(string message) : base(message) { }
}

/// <summary>
/// The encrypted data phase (spec section 3). Every outer frame's payload is AES-256-GCM of the ordinary WirePacket payload
/// with nonce = 4 zero bytes || uint64 BE counter, one counter per direction, no AAD.
///
/// Threading: <see cref="Seal"/> may be called from many threads, but the counter order is the order frames get sealed, so the
/// caller must hold ONE lock around "Seal + write to the socket" so that the wire order equals the counter order.
/// <see cref="Open"/> must be called by a single reader, in the order frames arrive. After the first failure the channel is
/// dead: every later call throws <see cref="SecureChannelException"/>. Dispose zeroes the keys.
/// </summary>
public sealed class SecureChannel : IDisposable
{
    private readonly AesGcm _send;
    private readonly AesGcm _receive;
    private readonly object _sendLock = new();
    private readonly object _receiveLock = new();
    private ulong _sendCounter;
    private ulong _receiveCounter;
    private bool _failed;
    private bool _disposed;

    /// <summary>Builds a channel from two 32 byte keys (they are copied into the cipher; the arrays are not kept).</summary>
    public SecureChannel(byte[] sendKey, byte[] receiveKey)
    {
        if (sendKey.Length != 32 || receiveKey.Length != 32)
            throw new ArgumentException("Keys must be 32 bytes.");
        _send = new AesGcm(sendKey, Protocol.TagBytes);
        _receive = new AesGcm(receiveKey, Protocol.TagBytes);
    }

    public ulong SendCounter { get { lock (_sendLock) return _sendCounter; } }
    public ulong ReceiveCounter { get { lock (_receiveLock) return _receiveCounter; } }
    public bool IsFailed => _failed;

    /// <summary>Returns one ready buffer: int32 LE length || ciphertext || tag. One allocation, one in-place encryption.</summary>
    public byte[] Seal(WirePacket packet)
    {
        int plainLength = WireFrameCodec.PayloadLength(packet);
        if (plainLength > WireFrameCodec.MaximumPayloadLength)
            throw new ArgumentException("Packet is too large.", nameof(packet));
        byte[] frame = new byte[4 + plainLength + Protocol.TagBytes];
        BinaryPrimitives.WriteInt32LittleEndian(frame, plainLength + Protocol.TagBytes);
        WireFrameCodec.WritePayload(packet, frame.AsSpan(4, plainLength));
        Span<byte> nonce = stackalloc byte[12];
        lock (_sendLock)
        {
            if (_disposed || _failed)
                throw new SecureChannelException("The link is closed.");
            if (_sendCounter == ulong.MaxValue)
                throw new SecureChannelException("The link is used up.");
            nonce.Clear();
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _sendCounter);
            Span<byte> body = frame.AsSpan(4, plainLength);
            _send.Encrypt(nonce, body, body, frame.AsSpan(4 + plainLength, Protocol.TagBytes));
            _sendCounter++;
        }
        return frame;
    }

    /// <summary>Opens one received payload (without the length prefix). Any problem kills the channel.</summary>
    public WirePacket Open(ReadOnlySpan<byte> payload)
    {
        Span<byte> nonce = stackalloc byte[12];
        lock (_receiveLock)
        {
            if (_disposed || _failed)
                throw new SecureChannelException("The link is closed.");
            if (payload.Length < Protocol.TagBytes + 9 || payload.Length > Protocol.SealedPayloadMaxBytes)
                throw Fail();
            byte[] plain = new byte[payload.Length - Protocol.TagBytes];
            nonce.Clear();
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _receiveCounter);
            try
            {
                _receive.Decrypt(nonce, payload[..^Protocol.TagBytes], payload[^Protocol.TagBytes..], plain);
            }
            catch (CryptographicException)
            {
                throw Fail();
            }
            if (!WireFrameCodec.TryDecode(plain, out WirePacket packet))
                throw Fail();
            _receiveCounter++;
            return packet;
        }
    }

    private SecureChannelException Fail()
    {
        _failed = true;
        return new SecureChannelException("The link failed.");
    }

    public void Dispose()
    {
        lock (_sendLock)
            lock (_receiveLock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _send.Dispose();
                _receive.Dispose();
            }
    }
}
