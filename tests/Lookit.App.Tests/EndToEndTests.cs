using System.Net;
using System.Text;
using Kdock.App;
using Kdock.App.Access;
using Kdock.Wire;
using Xunit;

namespace Lookit.App.Tests;

internal sealed class FakePrompter : IAccessPrompter
{
    public AccessChoice Answer = AccessChoice.Once;
    public TaskCompletionSource<bool>? Hold;
    public int Asked;
    public bool LastKeyChanged;
    public List<string> Notices = new();
    public Action? ChangedKeyAsked;

    public async Task<AccessChoice> AskIncomingAsync(IncomingRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Asked);
        LastKeyChanged = request.KeyChanged;
        if (Hold != null)
            await Hold.Task.WaitAsync(cancellationToken);
        return Answer;
    }
    public IDisposable ShowWaiting(string shown, int checkNumber, string checkText, Action cancel) => new Nop();
    public Task<bool> ConfirmChangedKeyAsync(string shown, string id, CancellationToken cancellationToken) { ChangedKeyAsked?.Invoke(); return Task.FromResult(true); }
    public PermitChoice PermitAnswer = PermitChoice.Deny;
    public Task<PermitChoice> AskPermitAsync(string shown, string kind, CancellationToken cancellationToken) => Task.FromResult(PermitAnswer);
    public Task<bool> ConfirmFullAsync(string shown, CancellationToken cancellationToken) => Task.FromResult(true);
    public IDisposable ShowConnected(string shown, Action disconnect) => new Nop();
    public Task<string?> AskNameAsync(string id, string ownName, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
    public void Notify(string text) => Notices.Add(text);
    private sealed class Nop : IDisposable { public void Dispose() { } }
}

/// <summary>One app core: its own key, contact store and access centre. Real sockets on 127.0.0.1, no windows.</summary>
internal sealed class Core : IAsyncDisposable
{
    public string Dir = Temp.NewDir();
    public LocalDevice Local = null!;
    public ContactStore Contacts = null!;
    public AccessCenter Center = null!;
    public FakePrompter Prompter = new();
    public SessionListener? Listener;
    public string? ExpectId;
    public readonly System.Threading.Channels.Channel<GatedSession> Accepted = System.Threading.Channels.Channel.CreateUnbounded<GatedSession>();

    public static Core Create(string id, string name, string? dir = null)
    {
        Core c = new();
        if (dir != null) c.Dir = dir;
        c.Local = new LocalDevice(CngDeviceIdentity.OpenOrCreate(c.Dir), id, name);
        c.Contacts = new ContactStore(c.Dir);
        c.Center = new AccessCenter(c.Local, c.Contacts, new AccessPolicy(), c.Prompter);
        return c;
    }

    public int Listen()
    {
        Listener = new SessionListener(Local, 0, IPAddress.Loopback);
        Listener.SessionAccepted += (_, e) => _ = Task.Run(async () =>
        {
            GatedSession? g = await Center.AcceptAsync(e.Session, e.RemoteAddress, default, ExpectId);
            if (g != null) await Accepted.Writer.WriteAsync(g);
        });
        Listener.Start();
        return Listener.Port;
    }

    public async Task<GatedSession> DialAsync(int port, string? expectedId = null, string? expectedKey = null)
    {
        SessionTransport raw = await SessionTransport.ConnectAsync("127.0.0.1", port, Local);
        return await Center.DialAsync(raw, "127.0.0.1:" + port, default, expectedId, expectedKey);
    }

    public async ValueTask DisposeAsync()
    {
        if (Listener != null) await Listener.DisposeAsync();
        try { CngDeviceIdentity.DeleteKey(Dir); } catch { }
        try { Directory.Delete(Dir, true); } catch { }
    }
}

public class EndToEndTests
{
    private static async Task<string?> NextText(GatedSession s, string prefix, int ms = 3000)
    {
        TaskCompletionSource<string> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(WirePacket p)
        {
            if (p.Instruction.StartsWith(prefix, StringComparison.Ordinal)) tcs.TrySetResult(p.Instruction);
        }
        s.PacketReceived += Handler;
        try { return await Task.WhenAny(tcs.Task, Task.Delay(ms)) == tcs.Task ? tcs.Task.Result : null; }
        finally { s.PacketReceived -= Handler; }
    }

    private static List<string> Collect(GatedSession s)
    {
        List<string> list = new();
        s.PacketReceived += p => { lock (list) list.Add(p.Instruction); };
        return list;
    }

    [Fact]
    public async Task NothingPassesBeforeAllow_ThenAllowOnce_ThenReconnectWithoutQuestion()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        b.Prompter.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Dial with the question held open. Send a raw packet before the answer.
        SessionTransport raw = await SessionTransport.ConnectAsync("127.0.0.1", port, a.Local);
        Task<GatedSession> dial = a.Center.DialAsync(raw, "127.0.0.1");
        await Task.Delay(300);
        Assert.False(dial.IsCompleted);
        await raw.SendAsync(WirePacket.Text("MSG:early"));
        await Task.Delay(300);
        Assert.Equal(1, b.Prompter.Asked);
        b.Prompter.Hold.SetResult(true);
        GatedSession ag = await dial.WaitAsync(TimeSpan.FromSeconds(10));
        GatedSession bg = await b.Accepted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        List<string> got = Collect(bg);
        await ag.SendAsync(WirePacket.Text("MSG:late"));
        await Task.Delay(500);
        lock (got)
        {
            Assert.Contains("MSG:late", got);
            Assert.DoesNotContain("MSG:early", got);
        }

        // Allow once: stored access is still Ask.
        Assert.Equal(AccessLevel.Ask, b.Contacts.AccessFor(a.Local.Identity.Fingerprint));

        // Drop the link and dial again: no new question inside the grant.
        ag.Close();
        await Task.Delay(500);
        b.Prompter.Hold = null;
        GatedSession ag2 = await a.DialAsync(port);
        Assert.Equal(1, b.Prompter.Asked);
        Assert.True(ag2.IsConnected);
        GatedSession bg2 = await b.Accepted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("once", bg2.GrantedLevel);
    }

    [Fact]
    public async Task ViewOnlyLinkIgnoresInput_AndRemoveCutsTheLiveLink()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        GatedSession ag = await a.DialAsync(port);
        GatedSession bg = await b.Accepted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        List<string> got = Collect(bg);
        await ag.SendAsync(WirePacket.Text("remote:input", "M,1,1,mv"));
        await ag.SendAsync(WirePacket.Text("files:getdrives"));
        await ag.SendAsync(WirePacket.Text("MSG:after"));
        await Task.Delay(500);
        lock (got)
        {
            Assert.Contains("MSG:after", got);
            Assert.DoesNotContain("remote:input", got);
            Assert.DoesNotContain("files:getdrives", got);
        }

        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ag.Closed += () => closed.TrySetResult();
        b.Center.Remove(a.Local.Identity.Fingerprint);
        Assert.True(await Task.WhenAny(closed.Task, Task.Delay(5000)) == closed.Task, "link was not cut");
        Assert.Null(b.Contacts.FindByKey(a.Local.Identity.Fingerprint));

        // After Remove a quick redial is ignored; once the ignore time is over the next call asks again.
        await Assert.ThrowsAsync<AccessDeniedException>(() => a.DialAsync(port));
        Assert.Equal(1, b.Prompter.Asked);
        b.Center.Policy.ClearIgnore(a.Local.Identity.Fingerprint);
        GatedSession ag2 = await a.DialAsync(port);
        Assert.Equal(2, b.Prompter.Asked);
        ag2.Close();
    }

    [Fact]
    public async Task ChangedKeyIsNeverAutomatic()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        // B knows this ID with another key and Always.
        b.Contacts.Touch("1111111111", "OLDKEY", "Alpha", "pc", "");
        b.Contacts.SetAccess("OLDKEY", AccessLevel.Always);
        b.Prompter.Answer = AccessChoice.Deny;
        AccessDeniedException ex = await Assert.ThrowsAsync<AccessDeniedException>(() => a.DialAsync(port));
        Assert.Equal(1, b.Prompter.Asked);
        Assert.True(b.Prompter.LastKeyChanged);
        Assert.Equal(AccessLevel.Always, b.Contacts.AccessFor("OLDKEY"));
        Assert.Null(b.Contacts.FindByKey(a.Local.Identity.Fingerprint));
    }

    [Fact]
    public async Task AlwaysAllowedKeyConnectsWithoutQuestion_AndDenyMutes()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        b.Contacts.Touch("1111111111", a.Local.Identity.Fingerprint, "Alpha", "pc", "");
        b.Contacts.SetAccess(a.Local.Identity.Fingerprint, AccessLevel.Always);
        GatedSession ag = await a.DialAsync(port);
        Assert.Equal(0, b.Prompter.Asked);
        ag.Close();
        await Task.Delay(300);

        b.Contacts.SetAccess(a.Local.Identity.Fingerprint, AccessLevel.Ask);
        b.Center.Policy.Forget(a.Local.Identity.Fingerprint);
        b.Prompter.Answer = AccessChoice.Deny;
        await Assert.ThrowsAsync<AccessDeniedException>(() => a.DialAsync(port));
        Assert.Equal(1, b.Prompter.Asked);
        // Muted: the second try is refused without a new question.
        await Assert.ThrowsAsync<AccessDeniedException>(() => a.DialAsync(port));
        Assert.Equal(1, b.Prompter.Asked);
    }
}
