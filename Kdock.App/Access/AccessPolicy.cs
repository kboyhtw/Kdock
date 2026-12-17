using System;
using System.Collections.Generic;

namespace Kdock.App.Access;

/// <summary>
/// Session grants (in memory only), the five-minute mute after Deny, the ignore after Disconnect
/// and the limits on open questions. Pure and clock driven so it can be tested.
/// </summary>
public sealed class AccessPolicy
{
    public static readonly TimeSpan GraceAfterDrop = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MuteTime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan IgnoreAfterDisconnect = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan QuestionTime = TimeSpan.FromSeconds(60);
    public const int MaxOpenQuestions = 3;

    private sealed class Grant
    {
        public int Live;
        public DateTime? DroppedAt;
    }

    private readonly object _gate = new();
    private readonly IClock _clock;
    private readonly Dictionary<string, Grant> _grants = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _mutedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _mutedIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _ignored = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _open = new(StringComparer.OrdinalIgnoreCase);

    public AccessPolicy(IClock? clock = null) => _clock = clock ?? SystemClock.Instance;

    /// <summary>The user said "Allow" once: this key may connect without a question while the link lives and for ten minutes after it drops.</summary>
    public void GrantSession(string key)
    {
        lock (_gate)
        {
            if (!_grants.TryGetValue(key, out Grant? g))
                _grants[key] = g = new Grant();
            // Counts as dropped until the link is really open, so a link that fails to open cannot leave an endless grant.
            g.DroppedAt = g.Live > 0 ? null : _clock.UtcNow;
        }
    }

    public bool HasGrant(string key)
    {
        lock (_gate)
        {
            if (!_grants.TryGetValue(key, out Grant? g))
                return false;
            if (g.Live > 0 || g.DroppedAt == null)
                return true;
            if (_clock.UtcNow - g.DroppedAt.Value <= GraceAfterDrop)
                return true;
            _grants.Remove(key);
            return false;
        }
    }

    public void LinkOpened(string key)
    {
        lock (_gate)
        {
            if (_grants.TryGetValue(key, out Grant? g))
            {
                g.Live++;
                g.DroppedAt = null;
            }
        }
    }

    public void LinkClosed(string key)
    {
        lock (_gate)
        {
            if (_grants.TryGetValue(key, out Grant? g))
            {
                g.Live = Math.Max(0, g.Live - 1);
                if (g.Live == 0)
                    g.DroppedAt = _clock.UtcNow;
            }
        }
    }

    private readonly Dictionary<string, (DateTime At, LinkAccess.State State)> _saved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A link dropped by itself: keep what it was allowed so the same key gets it back within ten minutes.</summary>
    public void RememberRights(string key, LinkAccess.State state)
    {
        lock (_gate)
            _saved[key] = (_clock.UtcNow, state);
    }

    /// <summary>The rights of the last dropped link of this key, if it dropped less than ten minutes ago. Taken once.</summary>
    public LinkAccess.State? RecallRights(string key)
    {
        lock (_gate)
        {
            if (!_saved.Remove(key, out var saved))
                return null;
            return _clock.UtcNow - saved.At <= GraceAfterDrop ? saved.State : null;
        }
    }

    /// <summary>Our own dial to this key ends the "ignore redials" time.</summary>
    public void ClearIgnore(string key)
    {
        lock (_gate)
            _ignored.Remove(key);
    }

    /// <summary>Disconnect or Remove: the grant ends now.</summary>
    public void Forget(string key)
    {
        lock (_gate)
        {
            _saved.Remove(key);
            _grants.Remove(key);
            _mutedKeys.Remove(key);
        }
    }

    /// <summary>After our Disconnect an ask-level redial from the same key is ignored for a short time.</summary>
    public void IgnoreRedials(string key)
    {
        lock (_gate)
            _ignored[key] = _clock.UtcNow + IgnoreAfterDisconnect;
    }

    public bool IsIgnored(string key)
    {
        lock (_gate)
            return _ignored.TryGetValue(key, out DateTime until) && until > _clock.UtcNow;
    }

    public void MuteAfterDeny(string key, string id)
    {
        lock (_gate)
        {
            DateTime until = _clock.UtcNow + MuteTime;
            _mutedKeys[key] = until;
            if (!string.IsNullOrEmpty(id))
                _mutedIds[id] = until;
        }
    }

    public bool IsMuted(string key, string id)
    {
        lock (_gate)
        {
            DateTime now = _clock.UtcNow;
            return (_mutedKeys.TryGetValue(key, out DateTime a) && a > now)
                || (!string.IsNullOrEmpty(id) && _mutedIds.TryGetValue(id, out DateTime b) && b > now);
        }
    }

    public enum OpenResult { Opened, SameDevice, TooMany }

    /// <summary>One open question per device and at most three overall.</summary>
    public OpenResult TryOpenQuestion(string key)
    {
        lock (_gate)
        {
            if (_open.Contains(key))
                return OpenResult.SameDevice;
            if (_open.Count >= MaxOpenQuestions)
                return OpenResult.TooMany;
            _open.Add(key);
            return OpenResult.Opened;
        }
    }

    public void CloseQuestion(string key)
    {
        lock (_gate)
            _open.Remove(key);
    }

    public int OpenQuestions
    {
        get { lock (_gate) return _open.Count; }
    }
}
