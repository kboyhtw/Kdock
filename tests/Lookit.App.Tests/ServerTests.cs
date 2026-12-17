extern alias meeting;
using Kdock.App;
using Kdock.App.Access;
using Kdock.Wire;
using Xunit;

namespace Lookit.App.Tests;

/// <summary>A real broker on 127.0.0.1 with its data in a temp folder. Never the hosted server.</summary>
internal sealed class LocalBroker : IAsyncDisposable
{
    private readonly meeting::Kdock.BrokerHost _host;
    private readonly string _dir;

    private LocalBroker(meeting::Kdock.BrokerHost host, string dir) { _host = host; _dir = dir; }

    public string Address => new Uri(_host.Url).Authority;

    public static async Task<LocalBroker> StartAsync()
    {
        string dir = Temp.NewDir();
        meeting::Kdock.BrokerHost host = await meeting::Kdock.BrokerHost.StartAsync(new meeting::Kdock.BrokerOptions { DataDirectory = dir, AutoSweep = false });
        return new LocalBroker(host, dir);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch { }
    }
}

/// <summary>One app core logged in to the local broker, with its own data folder and its own server.txt.</summary>
internal sealed class ServerCore : IAsyncDisposable
{
    public Core Core = null!;
    public MeetingClient Client = null!;
    public int IdTakenCount;

    public static ServerCore Create(string id, string name, LocalBroker broker, Core? reuse = null)
    {
        ServerCore s = new() { Core = reuse ?? Core.Create(id, name) };
        File.WriteAllText(Path.Combine(s.Core.Dir, "server.txt"), broker.Address);
        s.Client = new MeetingClient(s.Core.Dir, isolated: true);
        s.Client.IdTaken = () => { Interlocked.Increment(ref s.IdTakenCount); return Task.CompletedTask; };
        return s;
    }

    public void Login()
    {
        Client.StartLogin(Core.Local, async call =>
        {
            MeetingSessionTransport raw = await Client.JoinSessionAsync(call.Token, Core.Local, initiator: false);
            GatedSession? g = await Core.Center.AcceptAsync(raw, call.FromId, default, call.FromId);
            if (g != null)
                await Core.Accepted.Writer.WriteAsync(g);
        });
    }

    public async Task WaitOnlineAsync()
    {
        for (int i = 0; i < 100 && !Client.IsServerConnected; i++)
            await Task.Delay(100);
        Assert.True(Client.IsServerConnected, "did not log in to the local broker");
    }

    public async Task<GatedSession> CallAsync(string id)
    {
        (string? token, string? error) = await Client.CallDetailedAsync(id);
        Assert.False(string.IsNullOrEmpty(token), error);
        MeetingSessionTransport raw = await Client.JoinSessionAsync(token!, Core.Local, initiator: true);
        return await Core.Center.DialAsync(raw, id, default, id, Core.Contacts.FindById(id)?.Key);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Core.DisposeAsync();
    }
}

public class ServerTests
{
    private const string IdA = "4100000001";
    private const string IdB = "4100000002";

    private static async Task<GatedSession> Next(Core c) => await c.Accepted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));

    [Fact]
    public void Item10_ACustomDataFolderWithoutServerTxtHasNoServerAndWritesNone()
    {
        string dir = Temp.NewDir();
        using MeetingClient c = new(dir, isolated: true);
        Assert.False(c.HasServer);
        Assert.False(File.Exists(Path.Combine(dir, "server.txt")));
        c.StartLogin(new LocalDevice(new MemoryDeviceIdentity(), IdA, "x"), _ => Task.CompletedTask);
        Assert.False(c.IsServerConnected);
        Assert.False(File.Exists(Path.Combine(dir, "server.txt")));
        c.SetServerAddress("");
        Assert.False(c.HasServer);
    }

    [Fact]
    public async Task LoginCallAndTalk_ThroughTheLocalServer_BothWays()
    {
        await using LocalBroker broker = await LocalBroker.StartAsync();
        await using ServerCore a = ServerCore.Create(IdA, "Alpha", broker);
        await using ServerCore b = ServerCore.Create(IdB, "Beta", broker);
        a.Login(); b.Login();
        await a.WaitOnlineAsync(); await b.WaitOnlineAsync();

        GatedSession ag = await a.CallAsync(IdB);
        GatedSession bg = await Next(b.Core);
        Assert.Equal(1, b.Core.Prompter.Asked);
        TaskCompletionSource<string> gotB = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<string> gotA = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bg.PacketReceived += p => { if (p.Instruction.StartsWith("MSG:")) gotB.TrySetResult(p.Instruction); };
        ag.PacketReceived += p => { if (p.Instruction.StartsWith("MSG:")) gotA.TrySetResult(p.Instruction); };
        await ag.SendAsync(WirePacket.Text("MSG:hi-b"));
        await bg.SendAsync(WirePacket.Text("MSG:hi-a"));
        Assert.Equal("MSG:hi-b", await gotB.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("MSG:hi-a", await gotA.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task DeniedCall_ThrowsOnTheCaller_AndIsMutedAfterwards()
    {
        await using LocalBroker broker = await LocalBroker.StartAsync();
        await using ServerCore a = ServerCore.Create(IdA, "Alpha", broker);
        await using ServerCore b = ServerCore.Create(IdB, "Beta", broker);
        a.Login(); b.Login();
        await a.WaitOnlineAsync(); await b.WaitOnlineAsync();
        b.Core.Prompter.Answer = AccessChoice.Deny;
        await Assert.ThrowsAsync<AccessDeniedException>(() => a.CallAsync(IdB));
        await Assert.ThrowsAsync<AccessDeniedException>(() => a.CallAsync(IdB));
        Assert.Equal(1, b.Core.Prompter.Asked);
    }

    [Fact]
    public async Task Item13_ASecondDeviceWithTheSameIdGetsIdTaken()
    {
        await using LocalBroker broker = await LocalBroker.StartAsync();
        await using ServerCore a = ServerCore.Create(IdA, "Alpha", broker);
        a.Login();
        await a.WaitOnlineAsync();
        await using ServerCore twin = ServerCore.Create(IdA, "Twin", broker);
        twin.Login();
        for (int i = 0; i < 100 && twin.IdTakenCount == 0; i++)
            await Task.Delay(100);
        Assert.True(twin.IdTakenCount >= 1);
        Assert.True(a.Client.IsServerConnected);
    }

    [Fact]
    public async Task Item7_CancellingCallsNeverAbortsTheLoginSocket()
    {
        await using LocalBroker broker = await LocalBroker.StartAsync();
        await using ServerCore a = ServerCore.Create(IdA, "Alpha", broker);
        await using ServerCore b = ServerCore.Create(IdB, "Beta", broker);
        a.Login(); b.Login();
        await a.WaitOnlineAsync(); await b.WaitOnlineAsync();
        Random rnd = new(3);
        for (int i = 0; i < 30; i++)
        {
            using CancellationTokenSource cts = new();
            cts.CancelAfter(rnd.Next(0, 6));
            try { await a.Client.OnlineAsync(new[] { IdB }, cts.Token); } catch (OperationCanceledException) { }
        }
        Assert.True(a.Client.IsServerConnected);
        (string? token, string? error) = await a.Client.CallDetailedAsync(IdB);
        Assert.False(string.IsNullOrEmpty(token), error);
    }

    [Fact]
    public async Task Item6_DroppedServerLinkResumesInsideTheGrant_WithRightsBack()
    {
        await using LocalBroker broker = await LocalBroker.StartAsync();
        await using ServerCore a = ServerCore.Create(IdA, "Alpha", broker);
        await using ServerCore b = ServerCore.Create(IdB, "Beta", broker);
        a.Login(); b.Login();
        await a.WaitOnlineAsync(); await b.WaitOnlineAsync();
        GatedSession ag = await a.CallAsync(IdB);
        GatedSession bg = await Next(b.Core);
        bg.Access.Grant(Rights.Files);
        ag.Close();
        await Task.Delay(700);
        GatedSession ag2 = await a.CallAsync(IdB);
        GatedSession bg2 = await Next(b.Core);
        Assert.Equal(1, b.Core.Prompter.Asked);
        Assert.True(bg2.Access.Has(Rights.Files));
        // The other direction: B calls A, A's rights given to B come back too.
        ag2.Access.Grant(Rights.View);
        bg2.Close();
        await Task.Delay(700);
        GatedSession bg3 = await b.CallAsync(IdA);
        GatedSession ag3 = await Next(a.Core);
        Assert.True(ag3.Access.Has(Rights.View));
    }
}

public class PermitFlowTests
{
    [Fact]
    public async Task FilesAndWatchFlowOverARealLink_ControlNeedsItsOwnAnswer()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        GatedSession ag = await a.DialAsync(port);
        GatedSession bg = await b.Accepted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        List<string> atB = new();
        bg.PacketReceived += p => { lock (atB) atB.Add(p.Instruction); };
        List<string> atA = new();
        ag.PacketReceived += p => { lock (atA) atA.Add(p.Instruction); };

        // Files: nothing before the answer, browse after it.
        await ag.SendAsync(WirePacket.Text("permit:q1:files"));
        await ag.SendAsync(WirePacket.Text("files:getdrives"));
        await Task.Delay(400);
        lock (atB) { Assert.Contains("permit:q1:files", atB); Assert.DoesNotContain("files:getdrives", atB); }
        await bg.SendAsync(WirePacket.Text("permit-answer:q1:allow"));
        await Task.Delay(300);
        await ag.SendAsync(WirePacket.Text("files:getdrives"));
        await Task.Delay(400);
        lock (atB) Assert.Contains("files:getdrives", atB);
        Assert.False(bg.Access.Has(Rights.Control));

        // Watch, view only: input is refused. Then a separate control question is answered.
        await ag.SendAsync(WirePacket.Text("permit:q2:watch"));
        await Task.Delay(300);
        await bg.SendAsync(WirePacket.Text("permit-answer:q2:allow:view"));
        await Task.Delay(300);
        await ag.SendAsync(WirePacket.Text("remote:input", "M,1,1,mv"));
        await Task.Delay(400);
        lock (atB) Assert.DoesNotContain("remote:input", atB);
        await ag.SendAsync(WirePacket.Text("permit:q3:control"));
        await Task.Delay(300);
        await bg.SendAsync(WirePacket.Text("permit-answer:q3:allow:control"));
        await Task.Delay(300);
        await ag.SendAsync(WirePacket.Text("remote:input", "M,1,1,mv"));
        await Task.Delay(400);
        lock (atB) Assert.Contains("remote:input", atB);

        // Clipboard needs the clipboard right (given with view/control).
        await ag.SendAsync(WirePacket.Text("remote:clipboard", "x"));
        await Task.Delay(300);
        lock (atB) Assert.Contains("remote:clipboard", atB);
    }
}

