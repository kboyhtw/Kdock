using System.Net;
using Kdock.App;
using Kdock.App.Access;
using Kdock.Wire;
using Xunit;

namespace Lookit.App.Tests;

/// <summary>A link we can drive by hand: raises packets as if they came from the other side.</summary>
internal sealed class FakeWire : IWireSession
{
    public FakeWire(string id = "1111111111", string key = "KEYA")
    {
        Peer = new PeerInfo(id, new byte[] { 1 }, key, DeviceKind.Pc, "Fake");
    }
    public bool IsConnected { get; set; } = true;
    public bool ProtocolMatched => true;
    public string PeerDeskId => Peer!.Id;
    public PeerInfo? Peer { get; }
    public int CheckNumber => 1;
    public string CheckText => "1";
    public List<WirePacket> Sent = new();
    public event Action<WirePacket>? PacketReceived;
    public event Action<string>? StatusChanged;
    public event Action? ProtocolMismatch;
    public Task SendAsync(WirePacket packet, CancellationToken cancellationToken = default) { lock (Sent) Sent.Add(packet); return Task.CompletedTask; }
    public void Start() { }
    public void Close() { IsConnected = false; StatusChanged?.Invoke("Disconnected."); }
    public ValueTask DisposeAsync() { Close(); return ValueTask.CompletedTask; }
    public void Raise(string instruction, string data = "") => PacketReceived?.Invoke(WirePacket.Text(instruction, data));
}

public class GateHardeningTests
{
    private static LinkAccess Open() => new() { Negotiated = true };
    private static WirePacket P(string i, string d = "") => WirePacket.Text(i, d);

    [Fact]
    public void Item1_OpenQuestionIdCannotBeReusedWithAnotherKind()
    {
        LinkAccess l = Open();
        Assert.True(AccessGate.Check(l, P("permit:q1:files")));
        Assert.False(AccessGate.Check(l, P("permit:q1:control")));
        Assert.Equal("files", l.PeerQuestionKind("q1"));
        // The answer gives exactly the kind that was shown.
        AccessGate.NoteOutgoing(l, P("permit-answer:q1:allow"));
        Assert.True(l.Has(Rights.Files));
        Assert.False(l.Has(Rights.Control));
        Assert.False(l.Has(Rights.View));
    }

    [Theory]
    [InlineData("permit:q1:bogus")]
    [InlineData("permit:../x:files")]
    [InlineData("permit::files")]
    public void Item1_UnknownKindOrUnsafeIdIsRefused(string instruction)
    {
        Assert.False(AccessGate.Check(Open(), P(instruction)));
    }

    [Fact]
    public void Item1_OpenQuestionsPerLinkAreCapped()
    {
        LinkAccess l = Open();
        for (int i = 0; i < LinkAccess.MaxOpenPeerQuestions; i++)
            Assert.True(AccessGate.Check(l, P("permit:q" + i + ":files")));
        Assert.False(AccessGate.Check(l, P("permit:extra:files")));
    }

    [Fact]
    public void Item11_WhenTheyAcceptOurShareTheyGetViewAndClipboardFromUs()
    {
        LinkAccess l = Open();
        AccessGate.NoteOutgoing(l, P("permit:s1:share"));
        Assert.False(AccessGate.Check(l, P("remote:ack")));
        Assert.True(AccessGate.Check(l, P("permit-answer:s1:allow")));
        Assert.True(l.Has(Rights.View));
        Assert.True(l.Has(Rights.Clipboard));
        Assert.True(AccessGate.Check(l, P("remote:ack")));
    }

    [Fact]
    public void Item15_InboxIdAndPutIdNeverMix_AndPutEndsWithTheFilesRight()
    {
        LinkAccess l = Open();
        l.Grant(Rights.Files);
        Assert.True(AccessGate.Check(l, P("files:inbox:x1")));
        Assert.False(AccessGate.Check(l, P("files:put:x1")));
        Assert.True(AccessGate.Check(l, P("files:put:p1")));
        Assert.False(AccessGate.Check(l, P("files:inbox:p1")));
        Assert.True(AccessGate.Check(l, P("Put:p1")));
        l.Revoke(Rights.Files);
        Assert.False(AccessGate.Check(l, P("Put:p1")));
        Assert.True(AccessGate.Check(l, P("Put:x1")));
    }

    [Fact]
    public void Item15_ChatFileCannotReuseARequestedDownloadId()
    {
        LinkAccess l = Open();
        AccessGate.NoteOutgoing(l, WirePacket.Binary("files:getfile:me", System.Text.Encoding.UTF8.GetBytes("C:\\a\tresume\t0\tdl1")));
        Assert.False(AccessGate.Check(l, P("chatfile:dl1")));
    }

    [Fact]
    public void PasteFromTheirFilesIsAcceptedOnlyForTheIdWeAskedFor()
    {
        LinkAccess l = Open();
        AccessGate.NoteOutgoing(l, P("permit:f1:files"));
        Assert.True(AccessGate.Check(l, P("permit-answer:f1:allow")));
        Assert.False(AccessGate.Check(l, P("ClipFile:c1:a.mp4:10:0")));
        AccessGate.NoteOutgoing(l, WirePacket.Binary("files:getfile:me", System.Text.Encoding.UTF8.GetBytes("/a.mp4\tclip\t0\tc1")));
        Assert.True(AccessGate.Check(l, P("ClipFile:c1:a.mp4:10:0")));
        Assert.False(AccessGate.Check(l, P("ClipFile:other:a.mp4:10:0")));
    }

    [Fact]
    public void TheAskerMayCancelAFileWeServeButNotAnUnknownId()
    {
        LinkAccess l = Open();
        Assert.False(AccessGate.Check(l, WirePacket.Text("transfer:cancel", "d1")));
        AccessGate.NoteOutgoing(l, P("File:d1:big.zip:500000000:0"));
        Assert.True(AccessGate.Check(l, WirePacket.Text("transfer:cancel", "d1")));
        Assert.False(AccessGate.Check(l, WirePacket.Text("transfer:cancel", "d2")));
    }
}

public class StoreHardeningTests
{
    [Fact]
    public void AGrantWhoseLinkNeverOpenedEndsAfterTenMinutes()
    {
        FakeClock clock = new();
        AccessPolicy p = new(clock);
        p.GrantSession("K");
        Assert.True(p.HasGrant("K"));
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.False(p.HasGrant("K"));
    }

    [Fact]
    public void Item2_AttachingAKeyToAKeylessContactResetsAccessToAsk()
    {
        string dir = Temp.NewDir();
        ContactStore s = new(dir);
        s.Ensure("3333333333");
        s.SetAccessById("3333333333", AccessLevel.Always);
        Assert.Equal(AccessLevel.Ask, s.FindById("3333333333")!.Access);
        s.Touch("3333333333", "KEY3", "Three", "pc", "");
        Assert.Equal(AccessLevel.Ask, s.AccessFor("KEY3"));
    }

    [Fact]
    public void Item2_BlockedStaysBlockedWhenAKeyIsAttached()
    {
        ContactStore s = new(Temp.NewDir());
        s.Ensure("3333333333");
        s.SetAccessById("3333333333", AccessLevel.Blocked);
        s.Touch("3333333333", "KEY3", "Three", "pc", "");
        Assert.Equal(AccessLevel.Blocked, s.AccessFor("KEY3"));
    }

    [Fact]
    public void Item8_ChangedIsRaisedOutsideTheLock()
    {
        ContactStore s = new(Temp.NewDir());
        bool reachedOtherThread = false;
        s.Changed += () => reachedOtherThread = Task.Run(() => s.All()).Wait(TimeSpan.FromSeconds(3));
        s.Touch("4444444444", "KEY4", "Four", "pc", "");
        Assert.True(reachedOtherThread, "Changed ran while the store was locked");
    }

    [Fact]
    public void Item6_RightsComeBackOnlyWithinTenMinutes_AndNeverAfterForget()
    {
        FakeClock clock = new();
        AccessPolicy p = new(clock);
        LinkAccess.State state = new() { Rights = Rights.Basic | Rights.Files };
        p.RememberRights("K", state);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.NotNull(p.RecallRights("K"));
        Assert.Null(p.RecallRights("K"));
        p.RememberRights("K", state);
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Null(p.RecallRights("K"));
        p.RememberRights("K", state);
        p.Forget("K");
        Assert.Null(p.RecallRights("K"));
    }
}

public class GatedSessionTests
{
    [Fact]
    public void Item5_PacketsRightBehindAccessOkAreHeldAndDeliveredInOrder()
    {
        FakeWire wire = new();
        GatedSession g = new(wire, weDialled: true, "x");
        wire.Raise("access:ok:once");
        wire.Raise("MSG:1");
        wire.Raise("MSG:2");
        wire.Raise("remote:input", "x");   // not allowed: the gate must still refuse it
        g.Access.Grant(Rights.Basic);
        g.Activate();
        List<string> got = new();
        g.PacketReceived += p => got.Add(p.Instruction);
        Assert.Equal(new[] { "MSG:1", "MSG:2" }, got);
    }

    [Fact]
    public void Item8_HandlersRunOutsideTheLock_InOrder()
    {
        FakeWire wire = new();
        GatedSession g = new(wire, weDialled: false, "x");
        g.Access.Negotiated = true;
        List<string> got = new();
        bool otherThreadFree = false;
        g.PacketReceived += p =>
        {
            got.Add(p.Instruction);
            // Adding a handler from another thread needs the same lock; it must not wait for us.
            otherThreadFree = Task.Run(() => g.PacketReceived += _ => { }).Wait(TimeSpan.FromSeconds(3));
        };
        wire.Raise("MSG:1");
        wire.Raise("MSG:2");
        Assert.True(otherThreadFree, "a handler ran while the link was locked");
        Assert.Equal(new[] { "MSG:1", "MSG:2" }, got);
    }

    [Fact]
    public void Item9_ClosedAddedAfterTheLinkClosedStillRunsExactlyOnce()
    {
        FakeWire wire = new();
        GatedSession g = new(wire, weDialled: false, "x");
        wire.Close();
        int runs = 0;
        g.Closed += () => runs++;
        Assert.Equal(1, runs);
        wire.Close();
        Assert.Equal(1, runs);
    }

    [Fact]
    public void Item12_AnotherKeyClaimingTheSameIdDoesNotGetTheOtherKeysChat_UnlessApproved()
    {
        Exception? failure = null;
        Thread t = new(() =>
        {
            try
            {
                string dir = Temp.NewDir();
                ContactStore contacts = new(dir);
                ConversationHub hub = new(dir);
                string keyDir = Temp.NewDir();
                LocalDevice local = new(CngDeviceIdentity.OpenOrCreate(keyDir), "9999999999", "Me");
                hub.Center = new AccessCenter(local, contacts, new AccessPolicy(), new FakePrompter());
                try
                {
                    contacts.Touch("1111111111", "KEYA", "A", "pc", "");
                    ConversationViewModel a = hub.ForLink(new GatedSession(new FakeWire("1111111111", "KEYA"), false, "x"));
                    ConversationViewModel b = hub.ForLink(new GatedSession(new FakeWire("1111111111", "KEYB"), false, "y"));
                    Assert.NotSame(a, b);
                    Assert.Same(a, hub.ForLink(new GatedSession(new FakeWire("1111111111", "KEYA"), false, "x")));
                    // Approved: the stored key is now KEYC, so KEYC takes over the chat.
                    contacts.ReplaceKey("1111111111", "KEYA", "KEYC", "A", "pc", "");
                    ConversationViewModel c = hub.ForLink(new GatedSession(new FakeWire("1111111111", "KEYC"), false, "z"));
                    Assert.Same(a, c);
                }
                finally { CngDeviceIdentity.DeleteKey(keyDir); }
            }
            catch (Exception ex) { failure = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(30)));
        if (failure != null) throw new Exception(failure.Message, failure);
    }
}

public class LanHardeningTests
{
    private static async Task<GatedSession> Accepted(Core c) => await c.Accepted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task Item3_DialledIdThatDiffersFromTheProvedIdIsRefused()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        AccessDeniedException refused = await Assert.ThrowsAsync<AccessDeniedException>(() => a.DialAsync(port, expectedId: "3333333333"));
        Assert.Equal("wrong_device", refused.Reason);
        GatedSession ok = await a.DialAsync(port, expectedId: "2222222222");
        Assert.True(ok.IsConnected);
    }

    [Fact]
    public async Task Item3_ServerCallFromAnotherIdThanTheServerSaidIsRefused()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        b.ExpectId = "5555555555";
        int port = b.Listen();
        Task dial = a.DialAsync(port);
        await Task.WhenAny(dial, Task.Delay(3000));
        Assert.Equal(0, b.Prompter.Asked);
        Assert.True(b.Accepted.Reader.Count == 0);
        await Assert.ThrowsAnyAsync<Exception>(() => dial.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Item3_AKnownContactWithAnotherKeyCountsAsChanged()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        a.Prompter.Answer = AccessChoice.Once;
        int asked = 0;
        a.Prompter.ChangedKeyAsked = () => asked++;
        await a.DialAsync(port, expectedKey: "SOMEOTHERKEY");
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task Item4_DisconnectEndsAnAlwaysAllowedLinkAndQuickRedialsAreIgnored_ButOurOwnDialClearsIt()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        string key = a.Local.Identity.Fingerprint;
        b.Contacts.Touch("1111111111", key, "Alpha", "pc", "");
        b.Contacts.SetAccess(key, AccessLevel.Always);
        GatedSession ag = await a.DialAsync(port);
        await Accepted(b);
        b.Center.Disconnect(key);
        await Task.Delay(300);
        Assert.False(ag.IsConnected);
        await Assert.ThrowsAsync<AccessDeniedException>(() => a.DialAsync(port));
        // Same for a session grant.
        b.Contacts.SetAccess(key, AccessLevel.Ask);
        b.Center.Policy.GrantSession(key);
        await Assert.ThrowsAsync<AccessDeniedException>(() => a.DialAsync(port));
        // Our own dial to that key clears the ignore.
        int aport = a.Listen();
        await b.DialAsync(aport);
        Assert.False(b.Center.Policy.IsIgnored(key));
    }

    [Fact]
    public async Task Item14_FullFromTheIncomingQuestionCountsAsOnce()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        b.Prompter.Answer = AccessChoice.Full;
        GatedSession ag = await a.DialAsync(port);
        GatedSession bg = await Accepted(b);
        Assert.Equal("once", bg.GrantedLevel);
        Assert.Equal(AccessLevel.Ask, b.Contacts.AccessFor(a.Local.Identity.Fingerprint));
    }

    [Fact]
    public async Task Item5_NoPacketIsLostAroundAccessOk_BothWays()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        string key = a.Local.Identity.Fingerprint;
        b.Contacts.Touch("1111111111", key, "Alpha", "pc", "");
        b.Contacts.SetAccess(key, AccessLevel.Always);
        for (int i = 0; i < 15; i++)
        {
            Task<GatedSession> dial = a.DialAsync(port);
            GatedSession bg = await Accepted(b);
            // The receiver sends at once (its handler is not even attached on the other side yet).
            await bg.SendAsync(WirePacket.Text("MSG:from-b-" + i));
            GatedSession ag = await dial.WaitAsync(TimeSpan.FromSeconds(10));
            List<string> gotA = new();
            ag.PacketReceived += p => { lock (gotA) gotA.Add(p.Instruction); };
            // The dialler sends at once too.
            await ag.SendAsync(WirePacket.Text("MSG:from-a-" + i));
            List<string> gotB = new();
            bg.PacketReceived += p => { lock (gotB) gotB.Add(p.Instruction); };
            for (int wait = 0; wait < 50; wait++)
            {
                lock (gotA) lock (gotB)
                    if (gotA.Count > 0 && gotB.Count > 0) break;
                await Task.Delay(50);
            }
            lock (gotA) Assert.Contains("MSG:from-b-" + i, gotA);
            lock (gotB) Assert.Contains("MSG:from-a-" + i, gotB);
            ag.Close();
            await Task.Delay(100);
            b.Center.Policy.ClearIgnore(key);
        }
    }

    [Fact]
    public async Task Item6_RightsGivenInASessionComeBackOnTheNewLinkAfterADrop_NotAfterDisconnect()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        string key = a.Local.Identity.Fingerprint;
        GatedSession ag = await a.DialAsync(port);
        GatedSession bg = await Accepted(b);
        bg.Access.Grant(Rights.Files);
        bg.Access.Grant(Rights.View);
        ag.Close();
        await Task.Delay(500);
        GatedSession ag2 = await a.DialAsync(port);
        GatedSession bg2 = await Accepted(b);
        Assert.Equal(1, b.Prompter.Asked);
        Assert.True(bg2.Access.Has(Rights.Files));
        Assert.True(bg2.Access.Has(Rights.View));

        // Disconnect: nothing comes back.
        bg2.Access.Grant(Rights.Control);
        b.Center.Disconnect(key);
        await Task.Delay(500);
        b.Center.Policy.ClearIgnore(key);
        b.Center.Policy.GrantSession(key);
        GatedSession ag3 = await a.DialAsync(port);
        GatedSession bg3 = await Accepted(b);
        Assert.False(bg3.Access.Has(Rights.Files));
        Assert.False(bg3.Access.Has(Rights.Control));
    }

    [Fact]
    public async Task Item7_CancellingSendsInTheMiddleNeverBreaksTheLink()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        GatedSession ag = await a.DialAsync(port);
        GatedSession bg = await Accepted(b);
        TaskCompletionSource<bool> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bg.PacketReceived += p => { if (p.Instruction == "MSG:done") done.TrySetResult(true); };
        byte[] big = new byte[300_000];
        Random rnd = new(7);
        List<Task> sends = new();
        for (int i = 0; i < 40; i++)
        {
            CancellationTokenSource cts = new();
            cts.CancelAfter(rnd.Next(0, 8));
            sends.Add(Task.Run(async () =>
            {
                try { await ag.SendAsync(WirePacket.Binary("MSG", big), cts.Token); }
                catch (OperationCanceledException) { }
            }));
        }
        await Task.WhenAll(sends);
        Assert.True(ag.IsConnected);
        await ag.SendAsync(WirePacket.Text("MSG:done"));
        Assert.True(await Task.WhenAny(done.Task, Task.Delay(10000)) == done.Task, "the link broke after cancelled sends");
    }
}
