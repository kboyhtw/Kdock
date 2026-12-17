using System;
using System.Threading;
using System.Threading.Tasks;
using Kdock.Wire;

namespace Kdock.App;

/// <summary>Who we are on a link: our key, our desk ID and the name we show to the other side.</summary>
public sealed class LocalDevice
{
    public LocalDevice(IDeviceIdentity identity, string deskId, string name)
    {
        Identity = identity;
        DeskId = deskId;
        Name = name;
    }

    public IDeviceIdentity Identity { get; }
    public string DeskId { get; set; }
    public string Name { get; set; }
    public DeviceKind Kind => DeviceKind.Pc;
}

public interface IWireSession : IAsyncDisposable
{
    bool IsConnected { get; }
    bool ProtocolMatched { get; }
    /// <summary>The desk ID the other side proved with its key (not a claim).</summary>
    string PeerDeskId { get; }
    /// <summary>Verified peer data (id, key, fingerprint, kind, own name). Null until the secure link is up.</summary>
    PeerInfo? Peer { get; }
    /// <summary>The number both screens show so the user can compare them.</summary>
    int CheckNumber { get; }
    string CheckText { get; }
    event Action<WirePacket>? PacketReceived;
    event Action<string>? StatusChanged;
    event Action? ProtocolMismatch;
    Task SendAsync(WirePacket packet, CancellationToken cancellationToken = default);
    /// <summary>Starts delivering packets. Attach the handler first.</summary>
    void Start();
    /// <summary>Closes the link now.</summary>
    void Close();
}
