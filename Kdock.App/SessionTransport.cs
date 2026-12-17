using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Kdock.Wire;

namespace Kdock.App;

/// <summary>A link between two PCs on the local network. Everything after the first hello is sealed.</summary>
public sealed class SessionTransport : IWireSession
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(60);
    private readonly CancellationTokenSource _stop = new();
    private SecureChannel? _channel;
    private Task? _receiveTask;
    private int _closed;
    private int _started;

    private SessionTransport(TcpClient client)
    {
        _client = client;
        _client.NoDelay = true;
        _stream = client.GetStream();
        RemoteAddress = client.Client.RemoteEndPoint?.ToString() ?? string.Empty;
    }

    public string RemoteAddress { get; }
    public PeerInfo? Peer { get; private set; }
    public int CheckNumber { get; private set; }
    public string CheckText { get; private set; } = string.Empty;
    public string PeerDeskId => Peer?.Id ?? string.Empty;
    public bool IsConnected => _channel != null && _client.Connected && _stream.CanWrite && Volatile.Read(ref _closed) == 0;
    public bool ProtocolMatched => _channel != null;

    public event Action<WirePacket>? PacketReceived;
    public event Action<string>? StatusChanged;
    public event Action? ProtocolMismatch;

    public static async Task<SessionTransport> ConnectAsync(string host, int port, LocalDevice local, CancellationToken cancellationToken = default)
    {
        TcpClient client = new();
        try
        {
            await client.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }
        SessionTransport session = new(client);
        await session.HandshakeAsync(HandshakeRole.Initiator, local, cancellationToken).ConfigureAwait(false);
        return session;
    }

    internal static async Task<SessionTransport> AcceptAsync(TcpClient client, LocalDevice local, CancellationToken cancellationToken = default)
    {
        SessionTransport session = new(client);
        await session.HandshakeAsync(HandshakeRole.Responder, local, cancellationToken).ConfigureAwait(false);
        return session;
    }

    private async Task HandshakeAsync(HandshakeRole role, LocalDevice local, CancellationToken cancellationToken)
    {
        try
        {
            HandshakeResult result = await SecureHandshakeRunner.RunAsync(
                role, local.Identity, local.DeskId, local.Kind, local.Name,
                async (packet, token) =>
                {
                    byte[] frame = WireFrameCodec.Encode(packet);
                    await _stream.WriteAsync(frame.AsMemory(), token).ConfigureAwait(false);
                    await _stream.FlushAsync(token).ConfigureAwait(false);
                },
                (max, token) => WireFrameCodec.ReadAsync(_stream, max, token),
                Protocol.LanHandshakeTimeout,
                cancellationToken).ConfigureAwait(false);
            Peer = result.Peer;
            CheckNumber = result.CheckNumber;
            CheckText = result.CheckText;
            _channel = result.Channel;
        }
        catch (HandshakeException ex)
        {
            Abort();
            if (ex.Reason == HandshakeFailure.VersionMismatch)
            {
                ProtocolMismatch?.Invoke();
                throw new InvalidOperationException("Update " + Brand.Name + " on both PCs.");
            }
            throw new InvalidOperationException(ex.Reason == HandshakeFailure.Timeout
                ? "The other device did not answer in time."
                : "Could not make a safe link with the other device.");
        }
        catch
        {
            Abort();
            throw;
        }
    }

    /// <summary>Starts delivering packets. Call it after the packet handler is attached, so no packet is lost.</summary>
    public void Start()
    {
        if (_channel == null || Interlocked.Exchange(ref _started, 1) != 0)
            return;
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_stop.Token));
    }

    public async Task SendAsync(WirePacket packet, CancellationToken cancellationToken = default)
    {
        SecureChannel? channel = _channel;
        if (channel == null || !IsConnected)
            throw new InvalidOperationException("The session is not connected.");

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The caller may cancel while it waits for its turn. Once the frame is sealed it must be written whole,
            // or the other side loses a frame or the counter jumps: from here only the link itself can stop the write.
            byte[] frame = channel.Seal(packet);
            if (!IsBulk(packet.Instruction))
                Diag.Log("tx " + Short(packet.Instruction));
            using CancellationTokenSource write = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            write.CancelAfter(SendTimeout);
            await _stream.WriteAsync(frame.AsMemory(), write.Token).ConfigureAwait(false);
            await _stream.FlushAsync(write.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SecureChannelException or OperationCanceledException or System.IO.IOException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            Diag.Log($"link: send of {packet.Instruction} failed: {ex.GetType().Name} {ex.Message}");
            Close();
            throw new InvalidOperationException("The session is not connected.");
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
            while (!cancellationToken.IsCancellationRequested)
            {
                byte[]? payload = await WireFrameCodec.ReadRawAsync(_stream, Protocol.SealedPayloadMaxBytes, cancellationToken).ConfigureAwait(false);
                if (payload == null)
                {
                    Diag.Log("link: the other side closed the connection");
                    break;
                }
                WirePacket packet = channel.Open(payload);
                if (!IsBulk(packet.Instruction))
                    Diag.Log("rx " + Short(packet.Instruction));
                PacketReceived?.Invoke(packet);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // A bad frame, a failed seal or a broken socket all end the link.
            Diag.Log("link: receive ended by " + ex);
        }
        finally
        {
            Close("Disconnected.");
        }
    }

    public void Close() => Close("Disconnected.");

    /// <summary>File pieces and screen pictures: too many to log one by one (each line is a disk write).</summary>
    private static bool IsBulk(string? instruction) => instruction != null &&
        (instruction.StartsWith("Put:", StringComparison.Ordinal) || instruction.StartsWith("File:", StringComparison.Ordinal)
         || instruction.StartsWith("ClipFile:", StringComparison.Ordinal) || instruction.StartsWith("remote:", StringComparison.Ordinal)
         || instruction.StartsWith("files:chunk", StringComparison.Ordinal));

    private static string Short(string? instruction) => instruction == null ? "" : instruction.Length > 80 ? instruction[..80] : instruction;

    private void Abort()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        try { _client.Close(); } catch { }
    }

    private void Close(string status)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        Diag.Log("link: closed here (" + status + ") from" + Environment.NewLine + Environment.StackTrace);
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        try { _stream.Close(); } catch { }
        try { _client.Close(); } catch { }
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
        _stream.Dispose();
        _client.Dispose();
    }
}
