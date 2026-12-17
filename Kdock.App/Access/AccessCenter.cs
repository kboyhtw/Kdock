using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kdock.Wire;

namespace Kdock.App.Access;

public sealed class AccessDeniedException : Exception
{
    public AccessDeniedException(string reason, string message) : base(message) => Reason = reason;
    public string Reason { get; }
}

public sealed class ChangedKeyException : Exception
{
    public ChangedKeyException(string message) : base(message) { }
}

/// <summary>
/// Runs the access step on a new secure link (before any VM sees it) and owns the live links.
/// The receiver decides; the dialler waits. No windows here: everything the user sees goes through IAccessPrompter.
/// </summary>
public sealed class AccessCenter
{
    private readonly object _gate = new();
    private readonly List<GatedSession> _live = new();

    public AccessCenter(LocalDevice local, ContactStore contacts, AccessPolicy policy, IAccessPrompter prompter, IClock? clock = null)
    {
        Local = local;
        Contacts = contacts;
        Policy = policy;
        Prompter = prompter;
        Clock = clock ?? SystemClock.Instance;
    }

    public LocalDevice Local { get; }
    public ContactStore Contacts { get; }
    public AccessPolicy Policy { get; }
    public IAccessPrompter Prompter { get; set; }
    public IClock Clock { get; }
    public TimeSpan QuestionTime { get; set; } = AccessPolicy.QuestionTime;
    public TimeSpan DialTimeout { get; set; } = TimeSpan.FromSeconds(75);

    public event Action<GatedSession>? LinkOpened;
    public event Action<GatedSession>? LinkEnded;
    /// <summary>Raised when we cut a device on purpose (Disconnect, Remove, Block): the conversation must stop redialling.</summary>
    public event Action<string>? LinkCut;

    public IReadOnlyList<GatedSession> LiveLinks()
    {
        lock (_gate)
            return _live.ToList();
    }

    public bool IsLive(string key) => LiveLinks().Any(l => l.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && l.IsConnected);

    private static string Kind(PeerInfo peer) => peer.Kind == DeviceKind.Phone ? "phone" : "pc";

    // ---------------- receiver ----------------

    /// <summary>Returns the link once the user (or stored access) said yes. Returns null after refusing and closing.</summary>
    /// <param name="expectedId">For a call through the server: the ID the server said is calling. A different verified ID is refused.</param>
    public async Task<GatedSession?> AcceptAsync(IWireSession raw, string address, CancellationToken cancellationToken = default, string? expectedId = null)
    {
        PeerInfo? peer = raw.Peer;
        if (peer == null || (!string.IsNullOrEmpty(expectedId) && !string.Equals(peer.Id, expectedId, StringComparison.Ordinal)))
        {
            raw.Close();
            return null;
        }
        GatedSession gated = new(raw, weDialled: false, address);
        string key = peer.Fingerprint;
        bool questionOpened = false;
        try
        {
            gated.Start();
            bool own = key.Equals(Local.Identity.Fingerprint, StringComparison.OrdinalIgnoreCase);
            ContactStore.KeyState state = own ? ContactStore.KeyState.Same : Contacts.CheckKey(peer.Id, key, out _);
            Contact? known = own ? null : Contacts.FindByKey(key);
            AccessLevel level = known?.Access ?? AccessLevel.Ask;

            if (!own && (level == AccessLevel.Blocked || Contacts.IsBlockedId(peer.Id)))
                return await RefuseAsync(gated, "denied", peer, known, record: false);
            if (!own && Policy.IsMuted(key, peer.Id))
                return await RefuseAsync(gated, "muted", peer, known, record: false);

            if (!own && Policy.IsIgnored(key))
                return await RefuseAsync(gated, "denied", peer, known, record: false);

            string granted;
            if (own)
                granted = "full";
            else if (state == ContactStore.KeyState.Same && level == AccessLevel.Full)
                granted = "full";
            else if (state == ContactStore.KeyState.Same && level == AccessLevel.Always)
                granted = "always";
            else if (Policy.HasGrant(key))
                granted = "once";
            else
            {
                AccessPolicy.OpenResult open = Policy.TryOpenQuestion(key);
                if (open != AccessPolicy.OpenResult.Opened)
                    return await RefuseAsync(gated, "busy", peer, known, record: false);
                questionOpened = true;
                string? answer = await AskAsync(gated, peer, address, state, known, cancellationToken).ConfigureAwait(false);
                Policy.CloseQuestion(key);
                questionOpened = false;
                if (answer == null)
                {
                    gated.Close();
                    await gated.DisposeAsync().ConfigureAwait(false);
                    return null;
                }
                if (answer is "denied" or "timeout")
                {
                    if (answer == "denied")
                        Policy.MuteAfterDeny(key, peer.Id);
                    return await RefuseAsync(gated, answer, peer, known, record: true);
                }
                granted = answer;
            }

            Contact? contact = null;
            if (!own)
            {
                if (state == ContactStore.KeyState.Changed)
                {
                    Contact? old = Contacts.FindById(peer.Id);
                    contact = Contacts.ReplaceKey(peer.Id, old?.Key ?? string.Empty, key, peer.Name, Kind(peer), address);
                    Contacts.AddHistory("key changed", contact);
                }
                else
                    contact = Contacts.Touch(peer.Id, key, peer.Name, Kind(peer), address);
                if (granted == "once")
                    Policy.GrantSession(key);
                else if (granted is "always" or "full")
                {
                    if (level != (granted == "full" ? AccessLevel.Full : AccessLevel.Always))
                        Contacts.SetAccess(key, granted == "full" ? AccessLevel.Full : AccessLevel.Always);
                }
                Contacts.AddHistory("connected", contact);
            }
            await Open(gated, granted, key).ConfigureAwait(false);
            return gated;
        }
        catch (Exception)
        {
            if (questionOpened)
                Policy.CloseQuestion(key);
            gated.Close();
            await gated.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    private async Task Open(GatedSession gated, string granted, string key)
    {
        // Open for business before the answer leaves, so nothing the other side sends right behind it is lost.
        gated.GrantedLevel = granted;
        gated.Access.Grant(Rights.Basic);
        Restore(gated, key);
        gated.Access.Negotiated = true;
        await gated.SendAsync(WirePacket.Text("access:ok:" + granted)).ConfigureAwait(false);
        Register(gated, key);
    }

    private void Restore(GatedSession gated, string key)
    {
        LinkAccess.State? back = Policy.RecallRights(key);
        if (back != null)
        {
            gated.Access.Restore(back);
            gated.RestoredFrom = back;
        }
    }

    private void Register(GatedSession gated, string key)
    {
        Policy.LinkOpened(key);
        lock (_gate)
            _live.Add(gated);
        LinkOpened?.Invoke(gated);
        int cleaned = 0;
        // Added last: if the link already closed, this runs now, and in every case exactly once.
        gated.Closed += () =>
        {
            if (Interlocked.Exchange(ref cleaned, 1) != 0)
                return;
            lock (_gate)
                _live.Remove(gated);
            // Saved only when the link dropped by itself and no newer link of the same key is live: an old link must not overwrite the new one's rights.
            bool replaced;
            lock (_gate)
                replaced = _live.Any(l => !l.Cut && l.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (!gated.Cut && !replaced)
            {
                LinkAccess.State state = gated.Access.Capture();
                if (state.Any)
                    Policy.RememberRights(key, state);
            }
            Policy.LinkClosed(key);
            Contact? who = Contacts.FindByKey(key);
            if (who != null)
                Contacts.AddHistory("disconnected", who);
            LinkEnded?.Invoke(gated);
        };
    }

    private async Task<GatedSession?> RefuseAsync(GatedSession gated, string reason, PeerInfo peer, Contact? known, bool record)
    {
        try
        {
            await gated.SendAsync(WirePacket.Text("access:no:" + reason)).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
        if (record || reason == "denied")
            Contacts.AddHistory(reason == "timeout" ? "missed question" : "denied", known, peer.Id, peer.Fingerprint);
        // Give the other side a moment to read the answer, then close.
        _ = Task.Delay(300).ContinueWith(_ => { gated.Close(); return gated.DisposeAsync().AsTask(); }, TaskScheduler.Default);
        return null;
    }

    /// <summary>Returns once/always/full/denied/timeout, or null when the other side cancelled or the link dropped.</summary>
    private async Task<string?> AskAsync(GatedSession gated, PeerInfo peer, string address, ContactStore.KeyState state, Contact? known, CancellationToken outer)
    {
        await gated.SendAsync(WirePacket.Text("access:wait")).ConfigureAwait(false);
        using CancellationTokenSource question = CancellationTokenSource.CreateLinkedTokenSource(outer);
        bool cancelled = false;
        Task watcher = Task.Run(async () =>
        {
            try
            {
                await foreach (string message in gated.AccessMessages.ReadAllAsync(question.Token).ConfigureAwait(false))
                {
                    if (message == "access:cancel")
                    {
                        cancelled = true;
                        question.Cancel();
                        return;
                    }
                }
                cancelled = true; // the link dropped
                question.Cancel();
            }
            catch (OperationCanceledException)
            {
            }
        });
        Contact? byId = state == ContactStore.KeyState.Changed ? Contacts.FindById(peer.Id) : known;
        IncomingRequest request = new()
        {
            Shown = byId != null && !string.IsNullOrWhiteSpace(byId.Name) ? byId.Name : (peer.Id.Length == 10 ? Contact.Formatted(peer.Id) : peer.Name),
            Id = peer.Id,
            OwnName = peer.Name,
            Address = address,
            CheckNumber = gated.CheckNumber,
            CheckText = gated.CheckText,
            KeyChanged = state == ContactStore.KeyState.Changed,
            FirstContact = known == null
        };
        Task<AccessChoice> ask = Prompter.AskIncomingAsync(request, question.Token);
        using CancellationTokenSource timer = new();
        Task finished = await Task.WhenAny(ask, Task.Delay(QuestionTime, timer.Token)).ConfigureAwait(false);
        timer.Cancel();
        string? result;
        if (finished == ask && !cancelled)
        {
            AccessChoice choice = await ask.ConfigureAwait(false);
            result = choice switch
            {
                AccessChoice.Always when !request.KeyChanged => "always",
                AccessChoice.Deny => "denied",
                _ => "once"
            };
        }
        else if (cancelled)
            result = null;
        else
            result = "timeout";
        question.Cancel();
        try { await ask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        await watcher.ConfigureAwait(false);
        return result;
    }

    // ---------------- dialler ----------------

    /// <summary>Waits for the receiver's decision. Throws AccessDeniedException, ChangedKeyException or OperationCanceledException (user pressed Cancel).</summary>
    /// <param name="expectedId">The 10 digit ID we dialled, if any. The device that answered must prove that ID.</param>
    /// <param name="expectedKey">The key we stored for the device we meant to reach (LAN dial of a known contact). Another key counts as changed.</param>
    public async Task<GatedSession> DialAsync(IWireSession raw, string address, CancellationToken cancellationToken = default, string? expectedId = null, string? expectedKey = null)
    {
        PeerInfo? peer = raw.Peer;
        if (peer == null)
        {
            raw.Close();
            throw new InvalidOperationException("Could not connect.");
        }
        GatedSession gated = new(raw, weDialled: true, address);
        string key = peer.Fingerprint;
        IDisposable? waiting = null;
        try
        {
            if (expectedId != null && expectedId.Length == 10 && expectedId.All(char.IsDigit) && !string.Equals(expectedId, peer.Id, StringComparison.Ordinal))
                throw new AccessDeniedException("wrong_device", "That is not the device you called. Lookit did not connect.");
            gated.Start();
            Policy.ClearIgnore(key);
            bool own = key.Equals(Local.Identity.Fingerprint, StringComparison.OrdinalIgnoreCase);
            ContactStore.KeyState state = own ? ContactStore.KeyState.Same : Contacts.CheckKey(peer.Id, key, out Contact? before);
            if (!own && !string.IsNullOrEmpty(expectedKey) && !key.Equals(expectedKey, StringComparison.OrdinalIgnoreCase))
                state = ContactStore.KeyState.Changed;
            Contact? knownById = Contacts.FindById(peer.Id);
            string shown = knownById != null ? knownById.Shown : (peer.Id.Length == 10 ? Contact.Formatted(peer.Id) : peer.Name);
            if (state == ContactStore.KeyState.Changed)
            {
                bool again = await Prompter.ConfirmChangedKeyAsync(shown, peer.Id, cancellationToken).ConfigureAwait(false);
                if (!again)
                    throw new ChangedKeyException(shown + " has a new key. Lookit did not connect.");
            }

            using CancellationTokenSource cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cancel.CancelAfter(DialTimeout);
            bool userCancelled = false;
            waiting = Prompter.ShowWaiting(shown, gated.CheckNumber, (state == ContactStore.KeyState.Changed || knownById == null) ? gated.CheckText : string.Empty, () =>
            {
                userCancelled = true;
                try { cancel.Cancel(); } catch (ObjectDisposedException) { }
            });

            string granted = string.Empty;
            try
            {
                await foreach (string message in gated.AccessMessages.ReadAllAsync(cancel.Token).ConfigureAwait(false))
                {
                    if (message == "access:wait")
                        continue;
                    if (message.StartsWith("access:ok:", StringComparison.Ordinal))
                    {
                        granted = message["access:ok:".Length..];
                        break;
                    }
                    if (message.StartsWith("access:no:", StringComparison.Ordinal))
                        throw new AccessDeniedException(message["access:no:".Length..], DeniedText(shown, message["access:no:".Length..]));
                }
            }
            catch (OperationCanceledException)
            {
                if (userCancelled)
                {
                    try { await gated.SendAsync(WirePacket.Text("access:cancel")).ConfigureAwait(false); } catch (Exception) { }
                    throw;
                }
                throw new AccessDeniedException("timeout", "No answer from " + shown + ".");
            }
            if (granted is not ("once" or "always" or "full"))
                throw new AccessDeniedException("closed", shown + " closed the link.");

            if (!own)
            {
                string oldKey = !string.IsNullOrEmpty(expectedKey) ? expectedKey : Contacts.FindById(peer.Id)?.Key ?? string.Empty;
                Contact c = state == ContactStore.KeyState.Changed && !oldKey.Equals(key, StringComparison.OrdinalIgnoreCase)
                    ? Contacts.ReplaceKey(peer.Id, oldKey, key, peer.Name, Kind(peer), address)
                    : Contacts.Touch(peer.Id, key, peer.Name, Kind(peer), address);
                Contacts.AddHistory("connected", c);
            }
            gated.GrantedLevel = granted;
            gated.Access.Grant(Rights.Basic);
            Restore(gated, key);
            gated.Activate();
            Register(gated, key);
            return gated;
        }
        catch
        {
            gated.Close();
            await gated.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            waiting?.Dispose();
        }
    }

    public static string DeniedText(string shown, string reason) => reason switch
    {
        "timeout" => "No answer from " + shown + ".",
        "busy" => shown + " is busy. Try again in a moment.",
        _ => shown + " said no."
    };

    // ---------------- actions on live links ----------------

    /// <summary>Disconnect: close the link, end the grant and ignore quick redials from that key.</summary>
    public void Disconnect(string key)
    {
        Policy.Forget(key);
        Policy.IgnoreRedials(key);
        CloseLinks(key);
    }

    /// <summary>Remove: close the live link at once and delete the contact, its key, access and grants.</summary>
    public void Remove(string key)
    {
        Policy.Forget(key);
        Policy.IgnoreRedials(key);
        CloseLinks(key);
        Contacts.Remove(key);
    }

    private static int Rank(AccessLevel level) => level switch
    {
        AccessLevel.Blocked => 0,
        AccessLevel.Ask => 1,
        AccessLevel.Always => 2,
        _ => 3
    };

    /// <summary>Raised when someone's access goes down but the link stays open. Screen and file sharing must stop at once.</summary>
    public event Action<string>? AccessLowered;

    /// <summary>The one way every screen changes a device's access. Lowering it takes effect on live links at once.</summary>
    public void SetAccess(string key, AccessLevel level)
    {
        if (string.IsNullOrEmpty(key))
            return;
        if (level == AccessLevel.Blocked)
        {
            Block(key);
            return;
        }
        AccessLevel before = Contacts.AccessFor(key);
        Contacts.SetAccess(key, level);
        AccessLevel after = Contacts.AccessFor(key);
        if (Rank(after) >= Rank(before))
            return;
        Policy.Forget(key);
        const Rights nonBasic = Rights.View | Rights.Control | Rights.Clipboard | Rights.Files;
        foreach (GatedSession link in LiveLinks().Where(l => l.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
            link.Access.Revoke(nonBasic);
        AccessLowered?.Invoke(key);
    }

    public void Block(string key)
    {
        Contacts.SetAccess(key, AccessLevel.Blocked);
        Policy.Forget(key);
        CloseLinks(key);
    }

    private void CloseLinks(string key)
    {
        LinkCut?.Invoke(key);
        foreach (GatedSession link in LiveLinks().Where(l => l.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
        {
            link.Cut = true;
            link.Close();
        }
        Policy.Forget(key);
    }
}
