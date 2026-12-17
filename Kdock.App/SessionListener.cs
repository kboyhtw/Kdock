using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Kdock.Wire;

namespace Kdock.App;

public sealed class SessionAcceptedEventArgs : EventArgs
{
    public required IWireSession Session { get; init; }
    public required string RemoteAddress { get; init; }
}

public sealed class SessionListener : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private Task? _acceptTask;
    private readonly LocalDevice _local;
    private readonly object _limitGate = new();
    private readonly Dictionary<string, int> _unfinishedByAddress = new(StringComparer.OrdinalIgnoreCase);
    private int _unfinished;

    public SessionListener(LocalDevice local, int port = Protocol.LanPort, IPAddress? address = null)
    {
        _local = local;
        _listener = new TcpListener(address ?? IPAddress.Any, port);
    }

    public event EventHandler<SessionAcceptedEventArgs>? SessionAccepted;
    public event Action<string>? StatusChanged;

    public bool IsListening { get; private set; }

    public int Port => _listener.LocalEndpoint is IPEndPoint endpoint ? endpoint.Port : 0;

    public void Start()
    {
        if (IsListening)
            return;
        try
        {
            _listener.Start();
            IsListening = true;
            _acceptTask = AcceptLoopAsync(_stop.Token);
            StatusChanged?.Invoke($"Listening on port {((IPEndPoint)_listener.LocalEndpoint).Port}.");
        }
        catch (SocketException ex)
        {
            StatusChanged?.Invoke($"LAN listener unavailable: {ex.Message}");
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                _ = HandleClientAsync(client, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                if (!cancellationToken.IsCancellationRequested)
                    StatusChanged?.Invoke($"LAN listener error: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        string remoteAddress = client.Client.RemoteEndPoint?.ToString() ?? string.Empty;
        string host = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? remoteAddress;
        if (!TryEnter(host))
        {
            client.Dispose();
            return;
        }
        bool entered = true;
        try
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Protocol.LanHandshakeTimeout);
            SessionTransport session = await SessionTransport.AcceptAsync(client, _local, limit.Token).ConfigureAwait(false);
            Leave(host);
            entered = false;
            SessionAccepted?.Invoke(this, new SessionAcceptedEventArgs { Session = session, RemoteAddress = remoteAddress });
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Rejected LAN session from {remoteAddress}: {ex.Message}");
            client.Dispose();
        }
        finally
        {
            if (entered)
                Leave(host);
        }
    }

    /// <summary>Links that have not finished the secure step are limited in total and per address.</summary>
    private bool TryEnter(string host)
    {
        lock (_limitGate)
        {
            _unfinishedByAddress.TryGetValue(host, out int perAddress);
            if (_unfinished >= Protocol.MaxUnfinishedLanLinks || perAddress >= Protocol.MaxUnfinishedLanLinksPerAddress)
                return false;
            _unfinished++;
            _unfinishedByAddress[host] = perAddress + 1;
            return true;
        }
    }

    private void Leave(string host)
    {
        lock (_limitGate)
        {
            _unfinished = Math.Max(0, _unfinished - 1);
            if (_unfinishedByAddress.TryGetValue(host, out int perAddress))
            {
                if (perAddress <= 1) _unfinishedByAddress.Remove(host);
                else _unfinishedByAddress[host] = perAddress - 1;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        if (_acceptTask != null)
        {
            try { await _acceptTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _stop.Dispose();
    }
}
