using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Kdock.App;
using Kdock.Wire;

namespace Lookit.Interop;

/// <summary>
/// A bare protocol 3 link (handshake + sealed frames) without any app logic. It answers "echo" packets by sending them back
/// and counts "push" packets, so the Dart side can test big frames and speed against the real C# channel.
/// </summary>
internal static class Raw
{
    private static TcpListener? _listener;
    private static Link? _link;
    private static readonly MemoryDeviceIdentity Identity = new();

    public static int Listen()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync();
                _link = await Link.CreateAsync(client, HandshakeRole.Responder);
                Console.Out.WriteLine("EV RAWLINK check=\"" + _link.Check + "\" peer=" + _link.PeerId);
                Console.Out.Flush();
            }
            catch (Exception ex)
            {
                Console.Out.WriteLine("EV RAWFAIL " + ex.GetType().Name);
                Console.Out.Flush();
            }
        });
        return ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public static string Dial(int port, LocalDevice local)
    {
        TcpClient client = new();
        client.Connect(IPAddress.Loopback, port);
        _link = Link.CreateAsync(client, HandshakeRole.Initiator).GetAwaiter().GetResult();
        return $"check=\"{_link.Check}\" peer={_link.PeerId}";
    }

    /// <summary>"size count": sends count packets of size bytes, waits for each to come back, compares.</summary>
    public static string SendEcho(string arg)
    {
        string[] a = arg.Split(' ');
        int size = int.Parse(a[0]);
        int count = int.Parse(a[1]);
        Link l = _link ?? throw new InvalidOperationException("no link");
        for (int i = 0; i < count; i++)
        {
            byte[] data = new byte[size];
            new Random(i + size).NextBytes(data);
            l.SendAsync(WirePacket.Binary("echo", data)).GetAwaiter().GetResult();
            WirePacket back = l.Next(TimeSpan.FromSeconds(60));
            if (back.Instruction != "echo" || !back.Data.AsSpan().SequenceEqual(data))
                return "ok=false";
        }
        return "ok=true";
    }

    /// <summary>"size count": pushes count packets, then asks for the total the other side counted.</summary>
    public static string Push(string arg)
    {
        string[] a = arg.Split(' ');
        int size = int.Parse(a[0]);
        int count = int.Parse(a[1]);
        Link l = _link ?? throw new InvalidOperationException("no link");
        byte[] data = new byte[size];
        new Random(5).NextBytes(data);
        Stopwatch sw = Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
            l.SendAsync(WirePacket.Binary("push", data)).GetAwaiter().GetResult();
        l.SendAsync(WirePacket.Text("pushdone")).GetAwaiter().GetResult();
        WirePacket done = l.Next(TimeSpan.FromSeconds(120));
        sw.Stop();
        return $"reply={done.Instruction} ms={sw.ElapsedMilliseconds}";
    }

    public static void Close()
    {
        _link?.Dispose();
        _link = null;
        _listener?.Stop();
    }

    private sealed class Link : IDisposable
    {
        private readonly TcpClient _client;
        private readonly NetworkStream _stream;
        private readonly SecureChannel _channel;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly Channel<WirePacket> _queue = Channel.CreateUnbounded<WirePacket>();
        private long _pushed;
        public string Check { get; }
        public string PeerId { get; }

        private Link(TcpClient client, HandshakeResult result)
        {
            _client = client;
            _stream = client.GetStream();
            _channel = result.Channel;
            Check = result.CheckText;
            PeerId = result.Peer.Id;
            _ = Task.Run(ReadLoop);
        }

        public static async Task<Link> CreateAsync(TcpClient client, HandshakeRole role)
        {
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            HandshakeResult result = await SecureHandshakeRunner.RunAsync(
                role, Identity, role == HandshakeRole.Initiator ? "4300000001" : "4300000002", DeviceKind.Pc, "Raw",
                async (p, ct) => { await stream.WriteAsync(WireFrameCodec.Encode(p), ct); await stream.FlushAsync(ct); },
                (max, ct) => WireFrameCodec.ReadAsync(stream, max, ct),
                TimeSpan.FromSeconds(10));
            return new Link(client, result);
        }

        public async Task SendAsync(WirePacket p)
        {
            await _lock.WaitAsync();
            try
            {
                byte[] frame = _channel.Seal(p);
                await _stream.WriteAsync(frame);
            }
            finally { _lock.Release(); }
        }

        public WirePacket Next(TimeSpan timeout)
        {
            using CancellationTokenSource cts = new(timeout);
            return _queue.Reader.ReadAsync(cts.Token).AsTask().GetAwaiter().GetResult();
        }

        private async Task ReadLoop()
        {
            try
            {
                while (true)
                {
                    byte[]? payload = await WireFrameCodec.ReadRawAsync(_stream, Protocol.SealedPayloadMaxBytes, default);
                    if (payload == null) break;
                    WirePacket p = _channel.Open(payload);
                    if (p.Instruction == "echo" && _echoBack)
                        await SendAsync(p);
                    else if (p.Instruction == "push")
                        _pushed += p.Data.Length;
                    else if (p.Instruction == "pushdone")
                        await SendAsync(WirePacket.Text("pushed:" + _pushed));
                    else
                        _queue.Writer.TryWrite(p);
                }
            }
            catch (Exception)
            {
            }
            Console.Out.WriteLine("EV RAWCLOSED");
            Console.Out.Flush();
            _queue.Writer.TryComplete();
        }

        // The side that listens echoes; the side that dialled expects the echo back.
        private bool _echoBack => _channel != null && Role == HandshakeRole.Responder;
        public HandshakeRole Role => ReferenceEquals(_listener, null) ? HandshakeRole.Initiator : HandshakeRole.Responder;

        public void Dispose()
        {
            try { _client.Close(); } catch { }
            _channel.Dispose();
        }
    }
}
