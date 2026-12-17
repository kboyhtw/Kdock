using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kdock.App.Access;

public enum AccessChoice { Deny, Once, Always, Full }

public enum PermitChoice { Deny, Allow, AllowControl }

public sealed class IncomingRequest
{
    public string Shown { get; init; } = string.Empty;
    public string Id { get; init; } = string.Empty;
    public string OwnName { get; init; } = string.Empty;
    public string Address { get; init; } = string.Empty;
    public int CheckNumber { get; init; }
    public string CheckText { get; init; } = string.Empty;
    /// <summary>True when this ID was known with another key. The question is then a red warning and cannot be answered with Always.</summary>
    public bool KeyChanged { get; init; }
    /// <summary>True when this device was never seen before. The big check number is shown only then, or when the key changed.</summary>
    public bool FirstContact { get; init; }
}

/// <summary>Everything the app asks the user. The windows implement it; tests use a fake.</summary>
public interface IAccessPrompter
{
    /// <summary>Incoming question. Must return Deny if the token is cancelled (timeout or the other side gave up).</summary>
    Task<AccessChoice> AskIncomingAsync(IncomingRequest request, CancellationToken cancellationToken);

    /// <summary>Waiting window on the dialling side. cancel is called when the user presses Cancel. Dispose closes it.</summary>
    IDisposable ShowWaiting(string shown, int checkNumber, string checkText, Action cancel);

    /// <summary>Dialler found another key than the one it knows. True means "Connect anyway".</summary>
    Task<bool> ConfirmChangedKeyAsync(string shown, string id, CancellationToken cancellationToken);

    /// <summary>A permit question from a connected device (files, watch, control, share).</summary>
    Task<PermitChoice> AskPermitAsync(string shown, string kind, CancellationToken cancellationToken);

    /// <summary>Confirmation before Full access is set. Default answer is Cancel.</summary>
    Task<bool> ConfirmFullAsync(string shown, CancellationToken cancellationToken);

    /// <summary>A small notice while a device is connected. Dispose closes it. disconnect is called when the user presses Disconnect.</summary>
    IDisposable ShowConnected(string shown, Action disconnect);

    /// <summary>"Save a name for this device?" Returns the name, or null for Not now.</summary>
    Task<string?> AskNameAsync(string id, string ownName, CancellationToken cancellationToken);

    /// <summary>A short plain message such as "Your Lookit ID changed".</summary>
    void Notify(string text);
}
