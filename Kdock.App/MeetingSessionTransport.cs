using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Kdock.Wire;

namespace Kdock.App;

/// <summary>A link relayed through the server. The server sees only sealed bytes.</summary>
public sealed class MeetingSessionTransport : IWireSession
{
    private readonly ClientWebSocket _socket;
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(60);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private SecureChannel? _channel;
    private Task? _receiveTask;
    private int _closed;
    private int _started;

    private MeetingSessionTransport(ClientWebSocket socket)
    {
        _socket = socket;
    }

    public bool IsConnected => _channel != null && _socket.State == WebSocketState.Open && Volatile.Read(ref _closed) == 0;
    public bool ProtocolMatched => _channel != null;
    public PeerInfo? Peer { get; private set; }
    public int CheckNumber { get; private set; }
    public string CheckText { get; private set; } = string.Empty;
    public string PeerDeskId => Peer?.Id ?? string.Empty;

    public event Action<WirePacket>? PacketReceived;
    public event Action<string>? StatusChanged;
    public event Action? ProtocolMismatch;

    /// <param name="initiator">True for the side that called, false for the side that was rung.</param>
    public static async Task<MeetingSessionTransport> ConnectAsync(Uri uri, LocalDevice local, bool initiator, CancellationToken cancellationToken = default)
    {
        ClientWebSocket socket = new();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.HttpVersion = HttpVersion.Version11;
        socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        MeetingSessionTransport session = new(socket);
        try
        {
            await socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
            await session.HandshakeAsync(initiator ? HandshakeRole.Initiator : HandshakeRole.Responder, local, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try { socket.Abort(); } catch { }
            socket.Dispose();
            throw;
        }
        return session;
    }

    private async Task HandshakeAsync(HandshakeRole role, LocalDevice local, CancellationToken cancellationToken)
    {
        try
        {
            HandshakeResult result = await SecureHandshakeRunner.RunAsync(
                role, local.Identity, local.DeskId, local.Kind, local.Name,
                (packet, token) => _socket.SendAsync(WireFrameCodec.Encode(packet), WebSocketMessageType.Binary, true, token),
                ReceiveHandshakeFrameAsync,
                Protocol.ServerHandshakeTimeout,
                cancellationToken).ConfigureAwait(false);
            Peer = result.Peer;
            CheckNumber = result.CheckNumber;
            CheckText = result.CheckText;
            _channel = result.Channel;
        }
        catch (HandshakeException ex)
        {
            if (ex.Reason == HandshakeFailure.VersionMismatch)
            {
                ProtocolMismatch?.Invoke();
                throw new InvalidOperationException("Update " + Brand.Name + " on both PCs.");
            }
            throw new InvalidOperationException(ex.Reason == HandshakeFailure.Timeout
                ? "The other device did not answer in time."
                : "Could not make a safe link with the other device.");
        }
    }

    /// <summary>Starts delivering packets. Call it after the packet handler is attached, so no packet is lost.</summary>
    public void Start()
    {
        if (_channel == null || Interlocked.Exchange(ref _started, 1) != 0)
            return;
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_stop.Token));
    }

    /// <summary>Reads one whole message and refuses it if it is larger than max (frame prefix plus payload) without growing past that.</summary>
    private async Task<WirePacket?> ReceiveHandshakeFrameAsync(int maxPayload, CancellationToken token)
    {
        byte[]? message = await ReadMessageAsync(maxPayload + 4, token).ConfigureAwait(false);
        if (message == null)
            return null;
        if (message.Length < 4)
            throw new InvalidDataException("Short frame.");
        int length = BinaryPrimitives.ReadInt32LittleEndian(message);
        if (length <= 0 || length > maxPayload || message.Length != 4 + length)
            throw new InvalidDataException("Bad frame length.");
        return WireFrameCodec.TryDecode(message.AsSpan(4), out WirePacket packet) ? packet : throw new InvalidDataException("Bad frame.");
    }

    private async Task<byte[]?> ReadMessageAsync(int maxBytes, CancellationToken token)
    {
        byte[] buffer = new byte[16 * 1024];
        using MemoryStream message = new();
        while (true)
        {
            ValueWebSocketReceiveResult result = await _socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (message.Length + result.Count > maxBytes)
                throw new InvalidDataException("The message is too large.");
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return message.ToArray();
        }
    }

    public async Task SendAsync(WirePacket packet, CancellationToken cancellationToken = default)
    {
        SecureChannel? channel = _channel;
        if (channel == null || !IsConnected)
            throw new InvalidOperationException("The meeting session is not connected.");

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // See SessionTransport: after Seal the write belongs to the link, not to the caller.
            byte[] frame = channel.Seal(packet);
            using CancellationTokenSource write = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            write.CancelAfter(SendTimeout);
            await _socket.SendAsync(frame, WebSocketMessageType.Binary, true, write.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SecureChannelException or OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            Close();
            throw new InvalidOperationException("The meeting session is not connected.");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        SecureChannel channel = _channel!;
        try
        {
            while (!cancellationToken.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                byte[]? message = await ReadMessageAsync(4 + Protocol.SealedPayloadMaxBytes, cancellationToken).ConfigureAwait(false);
                if (message == null)
                    break;
                if (message.Length < 4)
                    break;
                int length = BinaryPrimitives.ReadInt32LittleEndian(message);
                if (length <= 0 || length != message.Length - 4)
                    break;
                WirePacket packet = channel.Open(message.AsSpan(4));
                PacketReceived?.Invoke(packet);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            // A bad frame, a failed seal or a broken socket all end the link.
        }
        finally
        {
            Close("Disconnected.");
        }
    }

    public void Close() => Close("Disconnected.");

    private void Close(string status)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        try { _socket.Abort(); } catch { }
        StatusChanged?.Invoke(status);
    }

    public async ValueTask DisposeAsync()
    {
        Close("Disconnected.");
        if (_receiveTask != null)
        {
            try { await _receiveTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _channel?.Dispose();
        _sendLock.Dispose();
        _stop.Dispose();
        _socket.Dispose();
    }
}
