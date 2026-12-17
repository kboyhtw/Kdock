using System.Globalization;

namespace Kdock.Wire;

/// <summary>Runs the whole plain hello exchange plus the handshake over two delegates, with the spec limits and a total timeout.</summary>
public static class SecureHandshakeRunner
{
    /// <summary>
    /// <paramref name="send"/> writes one plain frame. <paramref name="receive"/> reads one plain frame and must refuse (throw) a
    /// frame whose payload is larger than the given number of bytes BEFORE allocating it; it returns null at end of stream.
    /// Throws <see cref="HandshakeException"/> with reason VersionMismatch (the other side said hello with another version),
    /// Timeout (the total time ran out) or Failed (anything else). Caller cancellation throws OperationCanceledException.
    /// On success the caller owns the returned channel.
    /// </summary>
    public static async Task<HandshakeResult> RunAsync(
        HandshakeRole role,
        IDeviceIdentity identity,
        string ownId,
        DeviceKind kind,
        string ownName,
        Func<WirePacket, CancellationToken, Task> send,
        Func<int, CancellationToken, Task<WirePacket?>> receive,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        CancellationToken token = limit.Token;
        using SecureHandshake handshake = new(role, identity, ownId, kind, ownName);
        HandshakeResult? result = null;
        try
        {
            await send(WirePacket.Text(Protocol.HelloText()), token).ConfigureAwait(false);
            WirePacket hello = await ReceiveChecked(receive, token).ConfigureAwait(false);
            CheckHello(hello);

            if (role == HandshakeRole.Initiator)
                await send(handshake.Start(), token).ConfigureAwait(false);

            while (!handshake.IsComplete)
            {
                WirePacket packet = await ReceiveChecked(receive, token).ConfigureAwait(false);
                WirePacket? reply = handshake.Receive(packet);
                if (reply != null)
                    await send(reply, token).ConfigureAwait(false);
            }

            result = handshake.Result;
            return result;
        }
        catch (HandshakeException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HandshakeException(HandshakeFailure.Timeout, "The handshake took too long.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new HandshakeException(HandshakeFailure.Failed, "The handshake failed.", ex);
        }
        finally
        {
            // On any failure after the channel exists (cannot normally happen), do not leak keys.
            if (result == null && handshake.IsComplete)
                handshake.Result.Channel.Dispose();
        }
    }

    private static async Task<WirePacket> ReceiveChecked(Func<int, CancellationToken, Task<WirePacket?>> receive, CancellationToken token)
    {
        WirePacket? packet = await receive(Protocol.HandshakeFrameMaxBytes, token).ConfigureAwait(false);
        if (packet == null)
            throw new HandshakeException(HandshakeFailure.Failed, "The link closed.");
        if (WireFrameCodec.PayloadLength(packet) > Protocol.HandshakeFrameMaxBytes)
            throw new HandshakeException(HandshakeFailure.Failed, "A frame was too large.");
        return packet;
    }

    /// <summary>"hello:3:&lt;product&gt;" is the only accepted form of version 3. Another version number is a mismatch.</summary>
    private static void CheckHello(WirePacket packet)
    {
        string text = packet.Type == WirePacketType.String ? packet.Instruction : string.Empty;
        string[] parts = text.Split(':');
        if (parts.Length < 2 || !string.Equals(parts[0], Protocol.Hello, StringComparison.OrdinalIgnoreCase))
            throw new HandshakeException(HandshakeFailure.Failed, "The first frame was not a hello.");
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int version) || version != Protocol.Current)
            throw new HandshakeException(HandshakeFailure.VersionMismatch, "The other side uses another version.");
        if (parts.Length != 3)
            throw new HandshakeException(HandshakeFailure.Failed, "The hello had the wrong form.");
    }
}
