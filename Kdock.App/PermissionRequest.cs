using System;

namespace Kdock.App;

public sealed class PermissionRequest
{
    public string Id { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Description => Kind switch
    {
        "files" => "Browse your files",
        "watch" => "Watch your screen",
        "share" => "Look at my screen",
        _ => Kind
    };
    private readonly object _gate = new();
    private string _result = "Pending";

    public string Result
    {
        get { lock (_gate) return _result; }
        set
        {
            bool resolved;
            lock (_gate)
            {
                resolved = _result == "Pending" && value != "Pending";
                _result = value;
            }
            if (resolved)
                Resolved?.Invoke();
        }
    }

    public bool IsPending => Result == "Pending";

    /// <summary>Raised once, when the question leaves "Pending" (answered here, answered in another window, or ended).</summary>
    public event Action? Resolved;

    /// <summary>Takes the right to answer. Only the first caller gets true, so two windows can never answer the same question.</summary>
    public bool TryClaim()
    {
        lock (_gate)
        {
            if (_result != "Pending")
                return false;
            _result = "Answering";
        }
        Resolved?.Invoke();
        return true;
    }
    public IWireSession? ReplySession { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
}
