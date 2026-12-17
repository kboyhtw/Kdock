using Kdock.App;
using Kdock.App.Access;
using Kdock.Wire;
using Xunit;

namespace Lookit.App.Tests;

/// <summary>Spec section 8 on a real link: a peer that talks before the user said Allow.</summary>
public class BeforeAllowAttackTests
{
    private static readonly string[] Commands =
    {
        "files:getdrives", "files:getfile:1", "files:put:p1", "files:inbox:i1", "files:list:C:\\",
        "remote:input", "remote:clipboard", "remote:cliptext", "remote:frame", "remote:start",
        "permit:9:files", "permit-answer:1:yes", "Put:p1", "File:x", "chatfile:c1", "access:ok:full", "access:rights:full",
        "MSG:early",
    };

    [Fact]
    public async Task Every_command_sent_while_the_question_is_open_is_dropped_and_nothing_is_answered()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        int port = b.Listen();
        b.Prompter.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);

        SessionTransport raw = await SessionTransport.ConnectAsync("127.0.0.1", port, a.Local);
        List<string> back = new();
        raw.PacketReceived += p => { lock (back) back.Add(p.Instruction); };
        Task<GatedSession> dial = a.Center.DialAsync(raw, "127.0.0.1");
        await Task.Delay(300);
        foreach (string c in Commands)
            await raw.SendAsync(WirePacket.Text(c, "x"));
        await Task.Delay(500);
        Assert.False(dial.IsCompleted);

        b.Prompter.Hold.SetResult(true);
        GatedSession ag = await dial.WaitAsync(TimeSpan.FromSeconds(10));
        GatedSession bg = await b.Accepted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        List<string> got = new();
        bg.PacketReceived += p => { lock (got) got.Add(p.Instruction); };

        await ag.SendAsync(WirePacket.Text("MSG:late"));
        await Task.Delay(500);
        lock (got)
        {
            Assert.Contains("MSG:late", got);
            foreach (string c in Commands)
                Assert.DoesNotContain(c, got);
        }
        lock (back)
        {
            Assert.DoesNotContain(back, i => i.StartsWith("files:", StringComparison.Ordinal) || i.StartsWith("remote:", StringComparison.Ordinal));
        }
        ag.Close();
    }

    [Fact]
    public async Task A_denied_peer_that_keeps_sending_gets_no_link()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        b.Prompter.Answer = AccessChoice.Deny;
        int port = b.Listen();
        SessionTransport raw = await SessionTransport.ConnectAsync("127.0.0.1", port, a.Local);
        Task<GatedSession> dial = a.Center.DialAsync(raw, "127.0.0.1");
        try { await raw.SendAsync(WirePacket.Text("files:getdrives")); } catch (Exception) { }
        await Assert.ThrowsAsync<AccessDeniedException>(() => dial.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(b.Accepted.Reader.Count == 0);
    }
}
