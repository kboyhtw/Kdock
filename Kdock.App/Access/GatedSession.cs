using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Kdock.Wire;

namespace Kdock.App.Access;

/// <summary>
/// A secure link plus its rights. Every incoming packet passes the gate here, before any handler or queue.
/// Until the receiver said yes only access: packets are processed and nothing else is sent.
/// </summary>
public sealed class GatedSession : IWireSession
{
    private const int MaxHeld = 256;

    private readonly IWireSession _inner;
    private readonly Channel<string> _access = Channel.CreateBounded<string>(new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly object _eventGate = new();
    private readonly Queue<WirePacket> _early = new();   // passed the gate, no handler yet
    private readonly Queue<WirePacket> _out = new();     // passed the gate, waiting for delivery in order
    private readonly Queue<WirePacket> _held = new();    // came right after access:ok, before we activated
    private Action<WirePacket>? _handlers;
    private bool _draining;
    private bool _holding;
    private int _closed;

    public GatedSession(IWireSession inner, bool weDialled, string address)
    {
        _inner = inner;
        WeDialled = weDialled;
        Address = address;
        Key = inner.Peer?.Fingerprint ?? string.Empty;
        _inner.PacketReceived += OnRaw;
        _inner.StatusChanged += OnInnerStatus;
        _inner.ProtocolMismatch += () => ProtocolMismatch?.Invoke();
    }

    public LinkAccess Access { get; } = new();
    public bool WeDialled { get; }
    public string Address { get; }
    /// <summary>The peer's key fingerprint (what we trust, not what it claims).</summary>
    public string Key { get; }
    /// <summary>What the receiver decided: once, always or full. Empty until then.</summary>
    public string GrantedLevel { get; internal set; } = string.Empty;
    /// <summary>The rights this link got back from a link of the same key that dropped within ten minutes. Null for a fresh link.</summary>
    public LinkAccess.State? RestoredFrom { get; internal set; }
    /// <summary>True when we closed it on purpose (Disconnect, Remove, Block): nothing of it comes back.</summary>
    public bool Cut { get; internal set; }
    public ChannelReader<string> AccessMessages => _access.Reader;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public bool IsConnected => _inner.IsConnected;
    public bool ProtocolMatched => _inner.ProtocolMatched;
    public string PeerDeskId => _inner.PeerDeskId;
    public PeerInfo? Peer => _inner.Peer;
    public int CheckNumber => _inner.CheckNumber;
    public string CheckText => _inner.CheckText;

    public event Action<string>? StatusChanged;
    public event Action? ProtocolMismatch;
    private Action? _closedHandlers;
    private bool _closedRaised;

    /// <summary>Raised exactly once. A handler added after the link closed runs at once.</summary>
    public event Action? Closed
    {
        add
        {
            bool now;
            lock (_closedGate)
            {
                now = _closedRaised;
                if (!now)
                    _closedHandlers += value;
            }
            if (now)
                value?.Invoke();
        }
        remove
        {
            lock (_closedGate)
                _closedHandlers -= value;
        }
    }
    private readonly object _closedGate = new();

    /// <summary>Packets that passed the gate. Packets that came before the first subscriber are held and delivered to it.</summary>
    public event Action<WirePacket>? PacketReceived
    {
        add
        {
            bool drain = false;
            lock (_eventGate)
            {
                _handlers += value;
                while (_early.Count > 0)
                    _out.Enqueue(_early.Dequeue());
                if (_out.Count > 0 && !_draining)
                    drain = _draining = true;
            }
            if (drain)
                Drain();
        }
        remove
        {
            lock (_eventGate)
                _handlers -= value;
        }
    }

    public void Start() => _inner.Start();

    public Task SendAsync(WirePacket packet, CancellationToken cancellationToken = default)
    {
        bool isAccess = packet.Instruction.StartsWith("access:", StringComparison.Ordinal);
        if (!Access.Negotiated && !isAccess)
            throw new InvalidOperationException("Not allowed yet.");
        if (!isAccess)
            AccessGate.NoteOutgoing(Access, packet);
        return _inner.SendAsync(packet, cancellationToken);
    }

    public void Close() => _inner.Close();

    public ValueTask DisposeAsync()
    {
        _inner.PacketReceived -= OnRaw;
        _inner.StatusChanged -= OnInnerStatus;
        RaiseClosed();
        return _inner.DisposeAsync();
    }

    /// <summary>Dialler: the receiver said yes. Packets that came right behind the answer now go through the gate, in order.</summary>
    internal void Activate()
    {
        bool drain = false;
        lock (_eventGate)
        {
            // All in one lock: a packet arriving right now must queue behind the held ones.
            Access.Negotiated = true;
            _holding = false;
            while (_held.TryDequeue(out WirePacket? packet))
            {
                if (AccessGate.Check(Access, packet))
                    (_handlers == null ? _early : _out).Enqueue(packet);
            }
            if (_out.Count > 0 && !_draining)
                drain = _draining = true;
        }
        if (drain)
            Drain();
    }

    private void OnRaw(WirePacket packet)
    {
        string instruction = packet.Instruction ?? string.Empty;
        bool isAccess = instruction.StartsWith("access:", StringComparison.Ordinal);
        lock (_eventGate)
        {
            if (!Access.Negotiated)
            {
                if (isAccess)
                {
                    // From here on the receiver has said yes: what follows must not get lost while we read the answer.
                    if (WeDialled && instruction.StartsWith("access:ok:", StringComparison.Ordinal))
                        _holding = true;
                    _access.Writer.TryWrite(instruction);
                }
                else if (_holding && _held.Count < MaxHeld)
                    _held.Enqueue(packet);
                return;
            }
        }
        Pass(packet);
    }

    private readonly HashSet<string> _cancelledUploads = new(StringComparer.Ordinal);

    /// <summary>
    /// An upload we will not take (no files right, or rights lost when this app restarted) is told to stop,
    /// once per id: otherwise the sender keeps pushing the whole file into a gate that drops every piece.
    /// </summary>
    private void CancelRefusedUpload(string instruction)
    {
        string[] p = instruction.Split(':');
        string id = p[0] switch
        {
            "Put" when p.Length > 1 => p[1],
            "files" when p.Length > 2 && p[1] is "put" or "inbox" => p[2],
            _ => string.Empty,
        };
        if (!PathGuard.IsSafeId(id) || !_inner.IsConnected)
            return;
        lock (_cancelledUploads)
        {
            if (_cancelledUploads.Count > 256 || !_cancelledUploads.Add(id))
                return;
        }
        Diag.Log("gate: told the sender to stop upload " + id);
        _ = _inner.SendAsync(WirePacket.Text("transfer:cancel", id)).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private void Pass(WirePacket packet)
    {
        if (!AccessGate.Check(Access, packet))
        {
            Diag.Log("gate refused " + (packet.Instruction ?? ""));
            CancelRefusedUpload(packet.Instruction ?? "");
            return;
        }
        bool drain = false;
        lock (_eventGate)
        {
            if (_handlers == null)
            {
                if (_early.Count < MaxHeld)
                    _early.Enqueue(packet);
                return;
            }
            _out.Enqueue(packet);
            if (!_draining)
                drain = _draining = true;
        }
        if (drain)
            Drain();
    }

    /// <summary>Hands packets to the handlers in order, outside any lock.</summary>
    private void Drain()
    {
        while (true)
        {
            WirePacket packet;
            Action<WirePacket>? handlers;
            lock (_eventGate)
            {
                if (!_out.TryDequeue(out packet!))
                {
                    _draining = false;
                    return;
                }
                handlers = _handlers;
            }
            try { handlers?.Invoke(packet); }
            catch (Exception) { /* one bad handler must not stop the link */ }
        }
    }

    private void OnInnerStatus(string status)
    {
        StatusChanged?.Invoke(status);
        if (!_inner.IsConnected)
            RaiseClosed();
    }

    private void RaiseClosed()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _access.Writer.TryComplete();
            Action? handlers;
            lock (_closedGate)
            {
                _closedRaised = true;
                handlers = _closedHandlers;
                _closedHandlers = null;
            }
            handlers?.Invoke();
        }
    }
}
