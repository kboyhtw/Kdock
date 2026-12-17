namespace Kdock.Wire;

public static class Protocol
{
    public const int Current = 3;
    public const string Product = "1.0.0";
    public const int BeaconPort = 12606;
    public const int MeetingPort = 12605;
    public const int LanPort = 12604;
    public const string Hello = "hello";
    public const string Message = "MSG";
    public const string ChatFile = "chatfile";
    public const string Permit = "permit";
    public const string PermitAnswer = "permit-answer";

    // Protocol 3 handshake (spec section 2).
    public const string Hs1 = "hs1";
    public const string Hs2 = "hs2";
    public const string Hs3 = "hs3";
    public const string Hs4 = "hs4";

    /// <summary>Any plain frame larger than this closes the link before the handshake has finished.</summary>
    public const int HandshakeFrameMaxBytes = 4096;
    /// <summary>AES-GCM tag size added to every sealed frame.</summary>
    public const int TagBytes = 16;
    /// <summary>Largest sealed payload on the wire (20 MiB plus the tag).</summary>
    public const int SealedPayloadMaxBytes = WireFrameCodec.MaximumPayloadLength + TagBytes;
    public const int MaxDeviceNameBytes = 64;
    public const int DeskIdLength = 10;

    public const int LanHandshakeSeconds = 10;
    public const int ServerHandshakeSeconds = 30;
    public const int MaxUnfinishedLanLinks = 16;
    public const int MaxUnfinishedLanLinksPerAddress = 4;

    public static readonly TimeSpan LanHandshakeTimeout = TimeSpan.FromSeconds(LanHandshakeSeconds);
    public static readonly TimeSpan ServerHandshakeTimeout = TimeSpan.FromSeconds(ServerHandshakeSeconds);

    /// <summary>The plain hello text, without any desk ID: "hello:3:1.0.0".</summary>
    public static string HelloText() => $"{Hello}:{Current}:{Product}";
}
