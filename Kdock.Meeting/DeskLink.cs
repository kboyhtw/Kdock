using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Kdock
{
    /// <summary>One connected event socket with a bounded outgoing queue (a slow or dead client cannot make the server grow).</summary>
    internal sealed class DeskLink
    {
        private readonly Channel<byte[]> _outbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(BrokerLimits.OutboxMessages)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true
        });

        public DeskLink(WebSocket socket)
        {
            Socket = socket;
        }

        public WebSocket Socket { get; }
        public bool IsOpen => Socket != null && Socket.State == WebSocketState.Open;

        /// <summary>False when the queue is full or closed.</summary>
        public bool Enqueue(byte[] message) => _outbox.Writer.TryWrite(message);

        public void Close()
        {
            try { _outbox.Writer.TryComplete(); } catch { }
        }

        /// <summary>Drops this socket at once (a valid reconnect took its place).</summary>
        public void Replace()
        {
            Close();
            try { Socket.Abort(); } catch { }
        }

        public async Task SendLoop(CancellationToken cancellationToken)
        {
            try
            {
                await foreach (byte[] message in _outbox.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (Socket.State != WebSocketState.Open)
                        break;
                    await Socket.SendAsync(new ArraySegment<byte>(message), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }
    }
}
