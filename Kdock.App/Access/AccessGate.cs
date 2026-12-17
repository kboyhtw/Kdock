using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Kdock.Wire;

namespace Kdock.App.Access;

/// <summary>What one live link may do. All rights start empty. Lives and dies with the link.</summary>
public sealed class LinkAccess
{
    private readonly object _gate = new();
    private readonly HashSet<string> _chat = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inbox = new(StringComparer.Ordinal);
    private readonly HashSet<string> _put = new(StringComparer.Ordinal);
    private readonly HashSet<string> _requested = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _askedByUs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _askedByPeer = new(StringComparer.Ordinal);
    private Rights _rights;
    private bool _negotiated;
    private bool _viewer;
    private bool _browser;

    public bool Negotiated { get { lock (_gate) return _negotiated; } set { lock (_gate) _negotiated = value; } }
    public Rights Rights { get { lock (_gate) return _rights; } }
    public bool WeAreViewer { get { lock (_gate) return _viewer; } }
    public bool WeAreBrowser { get { lock (_gate) return _browser; } }

    public bool Has(Rights right) { lock (_gate) return (_rights & right) == right; }
    public void Grant(Rights right) { lock (_gate) _rights |= right; }
    public void Revoke(Rights right)
    {
        lock (_gate)
        {
            _rights &= ~right;
            if ((right & Rights.Files) != 0)
                _put.Clear();
        }
    }
    public void EndViewing() { lock (_gate) _viewer = false; }
    public void EndBrowsing() { lock (_gate) _browser = false; }

    /// <summary>What a link was allowed, so a link that dropped by itself can get it back (never after Disconnect, Remove, Block or a user stop).</summary>
    public sealed class State
    {
        public Rights Rights;
        public bool Viewer, Browser;
        public string[] Chat = Array.Empty<string>(), Inbox = Array.Empty<string>(), Put = Array.Empty<string>(), Requested = Array.Empty<string>(), Sent = Array.Empty<string>();
        public bool Any => (Rights & ~Rights.Basic) != 0 || Viewer || Browser || Put.Length + Inbox.Length + Requested.Length + Chat.Length > 0;
    }

    public State Capture()
    {
        lock (_gate)
            return new State
            {
                Rights = _rights, Viewer = _viewer, Browser = _browser,
                Chat = _chat.ToArray(), Inbox = _inbox.ToArray(), Put = _put.ToArray(), Requested = _requested.ToArray(), Sent = _sent.ToArray()
            };
    }

    /// <summary>Puts a saved state onto a fresh link. Only called by the access centre, after the receiver said yes.</summary>
    internal void Restore(State state)
    {
        lock (_gate)
        {
            _rights |= state.Rights;
            _viewer = state.Viewer;
            _browser = state.Browser;
            foreach (string id in state.Chat) _chat.Add(id);
            foreach (string id in state.Inbox) _inbox.Add(id);
            foreach (string id in state.Put) _put.Add(id);
            foreach (string id in state.Requested) _requested.Add(id);
            foreach (string id in state.Sent) _sent.Add(id);
        }
    }

    /// <summary>The kind the peer asked for with this question id (files, watch, control, share), or empty.</summary>
    public string PeerQuestionKind(string id) { lock (_gate) return _askedByPeer.GetValueOrDefault(id, string.Empty); }

    internal bool Known(string id) { lock (_gate) return _chat.Contains(id) || _inbox.Contains(id) || _put.Contains(id) || _requested.Contains(id) || _sent.Contains(id); }
    internal bool IsChat(string id) { lock (_gate) return _chat.Contains(id); }
    /// <summary>Inbox writes need only the basic right. Put writes (into a chosen folder) need the Files right as long as they run.</summary>
    internal bool IsPut(string id) { lock (_gate) return _inbox.Contains(id) || (_put.Contains(id) && (_rights & Rights.Files) == Rights.Files); }
    internal bool IsRequested(string id) { lock (_gate) return _requested.Contains(id); }
    internal bool IsAskedByUs(string id) { lock (_gate) return _askedByUs.ContainsKey(id); }
    internal void Learn(Action<LinkAccess> change) { lock (_gate) change(this); }
    /// <summary>Chat file, inbox and put ids never mix, and none may reuse an id of a download we asked for.</summary>
    internal bool AddChat(string id) { lock (_gate) { if (_inbox.Contains(id) || _put.Contains(id) || _requested.Contains(id)) return false; _chat.Add(id); return true; } }
    internal bool AddInbox(string id) { lock (_gate) { if (_chat.Contains(id) || _put.Contains(id) || _requested.Contains(id)) return false; _inbox.Add(id); return true; } }
    internal bool AddPut(string id) { lock (_gate) { if (_chat.Contains(id) || _inbox.Contains(id) || _requested.Contains(id)) return false; _put.Add(id); return true; } }
    internal void AddRequested(string id) { lock (_gate) _requested.Add(id); }
    internal void AddSent(string id) { lock (_gate) _sent.Add(id); }
    public const int MaxOpenPeerQuestions = 8;

    /// <summary>Records a question from the peer. False when the id is already open or too many are open: the first question keeps its kind.</summary>
    internal bool AskedByPeer(string id, string kind)
    {
        lock (_gate)
        {
            if (_askedByPeer.ContainsKey(id) || _askedByPeer.Count >= MaxOpenPeerQuestions)
                return false;
            _askedByPeer[id] = kind;
            return true;
        }
    }

    /// <summary>Applies an answer we send to a question from the peer. Allow gives the right for that kind.</summary>
    internal void ApplyOurAnswer(string id, bool allow, bool control)
    {
        lock (_gate)
        {
            if (!_askedByPeer.Remove(id, out string? kind) || !allow)
                return;
            switch (kind)
            {
                case "files": _rights |= Rights.Files; break;
                case "watch": _rights |= Rights.View | Rights.Clipboard | (control ? Rights.Control : 0); break;
                case "control": _rights |= Rights.View | Rights.Control | Rights.Clipboard; break;
                case "share": _viewer = true; _rights |= Rights.Clipboard; break;
            }
        }
    }

    /// <summary>Records a question we send, so only its answer is accepted.</summary>
    internal void AskedByUs(string id, string kind) { lock (_gate) _askedByUs[id] = kind; }

    /// <summary>Applies the answer the peer sent to our question.</summary>
    internal void ApplyTheirAnswer(string id, bool allow)
    {
        lock (_gate)
        {
            if (!_askedByUs.Remove(id, out string? kind) || !allow)
                return;
            switch (kind)
            {
                case "files": _browser = true; break;
                case "watch":
                case "control": _viewer = true; _rights |= Rights.Clipboard; break;
                case "share": _rights |= Rights.View | Rights.Clipboard; break;
            }
        }
    }
}

/// <summary>Decides, for every packet on every link, whether it may be handled. Pure: no I/O.</summary>
public static class AccessGate
{
    public static bool Check(LinkAccess link, WirePacket packet)
    {
        string instruction = packet.Instruction ?? string.Empty;
        string[] p = instruction.Split(':');
        string head = p[0];
        string second = p.Length > 1 ? p[1] : string.Empty;

        if (!link.Negotiated)
            return false;

        switch (head)
        {
            case "MSG":
                return true;
            case "access":
                return second == "rights";
            case "chatfile":
                if (!PathGuard.IsSafeId(second)) return false;
                return link.AddChat(second);
            case "File":
                return p.Length >= 2 && second.Length > 0 && (link.IsChat(second) || (link.WeAreBrowser && link.IsRequested(second)));
            case "Put":
                return p.Length >= 2 && link.IsPut(second);
            case "ClipFile":
                return link.WeAreViewer || link.Has(Rights.Clipboard) || (link.WeAreBrowser && second.Length > 0 && link.IsRequested(second));
            case "transfer":
                return second == "cancel" && link.Known(Encoding.UTF8.GetString(packet.Data ?? Array.Empty<byte>()).Trim());
            case "permit":
                if (p.Length < 3 || !IsKind(p[2]) || !PathGuard.IsSafeId(second)) return false;
                return link.AskedByPeer(second, p[2]);
            case "permit-answer":
                if (p.Length < 3 || !link.IsAskedByUs(second)) return false;
                bool allow = p[2] == "allow";
                if (!allow && p[2] != "deny") return false;
                link.ApplyTheirAnswer(second, allow);
                return true;
            case "files":
                return CheckFiles(link, p, packet);
            case "remote":
                return CheckRemote(link, second, packet);
            default:
                return false;
        }
    }

    private static bool IsKind(string kind) => kind is "files" or "watch" or "control" or "share";

    private static bool CheckFiles(LinkAccess link, string[] p, WirePacket packet)
    {
        string verb = p.Length > 1 ? p[1] : string.Empty;
        string id = p.Length > 2 ? p[2] : string.Empty;
        switch (verb)
        {
            case "inbox":
                if (!PathGuard.IsSafeId(id)) return false;
                return link.AddInbox(id);
            case "resume":
                return id.Length > 0 && link.Known(id);
            case "closed":
                return true;
            case "list":
            case "access":
                return link.WeAreBrowser;
            case "put":
                if (!link.Has(Rights.Files) || !PathGuard.IsSafeId(id)) return false;
                return link.AddPut(id);
            case "getdrives":
            case "mkdir":
            case "copyfile":
            case "movefile":
            case "delete":
                return link.Has(Rights.Files);
            case "getfile":
                return link.Has(Rights.Files);
            default:
                return false;
        }
    }

    /// <summary>A remote:input that only sets the picture (share:, pace:, scale:, &lt;%q%&gt;), never a key or the mouse.</summary>
    internal static bool IsPictureSetting(WirePacket packet)
    {
        string text = Encoding.UTF8.GetString(packet.Data ?? Array.Empty<byte>());
        if (text.Length > 64) return false;
        return text.StartsWith("share:", StringComparison.Ordinal)
            || text.StartsWith("pace:", StringComparison.Ordinal)
            || text.StartsWith("scale:", StringComparison.Ordinal)
            || (text.StartsWith("<%", StringComparison.Ordinal) && text.EndsWith("%>", StringComparison.Ordinal));
    }

    private static bool CheckRemote(LinkAccess link, string verb, WirePacket packet)
    {
        switch (verb)
        {
            case "input":
                // picture settings (quality, pace, size) only change what a viewer already sees
                return link.Has(Rights.Control) || (link.Has(Rights.View) && IsPictureSetting(packet));
            case "ack":
            case "ready":
            case "resume":
            case "accept":
            case "mark":
            case "stop":
                return link.Has(Rights.View) || link.WeAreViewer;
            case "frame":
            case "delta":
            case "region":
            case "cursor":
                return link.WeAreViewer;
            case "cliptext":
            case "clipon":
            case "clipoff":
            case "clipget":
            case "clipflush":
            case "clipempty":
            case "clipboard":
                return link.Has(Rights.Clipboard) || link.WeAreViewer;
            default:
                return verb.StartsWith('h') && verb.Length <= 6 && link.WeAreViewer;
        }
    }

    /// <summary>Notes what we send so the answers to it are accepted: ids of our questions, files and requests.</summary>
    public static void NoteOutgoing(LinkAccess link, WirePacket packet)
    {
        string[] p = (packet.Instruction ?? string.Empty).Split(':');
        string id = p.Length > 1 ? p[1] : string.Empty;
        switch (p[0])
        {
            case "permit" when p.Length >= 3 && IsKind(p[2]):
                link.AskedByUs(id, p[2]);
                break;
            case "permit-answer" when p.Length >= 3:
                link.ApplyOurAnswer(id, p[2] == "allow", p.Length > 3 && p[3] == "control");
                break;
            case "chatfile":
                link.AddSent(id);
                break;
            // a file we serve: the asker may cancel it by this id
            case "File" or "ClipFile" when PathGuard.IsSafeId(id):
                link.AddSent(id);
                break;
            case "files" when p.Length > 2 && (p[1] is "inbox" or "put"):
                link.AddSent(p[2]);
                break;
            case "files" when p.Length > 1 && p[1] == "getfile":
                string[] fields = Encoding.UTF8.GetString(packet.Data ?? Array.Empty<byte>()).Split('\t');
                if (fields.Length >= 4 && fields[3].Length > 0)
                    link.AddRequested(fields[3]);
                break;
        }
    }
}
