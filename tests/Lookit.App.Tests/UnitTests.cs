using System.Text;
using System.Text.Json;
using Kdock.App.Access;
using Kdock.Wire;
using Xunit;

namespace Lookit.App.Tests;

internal sealed class FakeClock : IClock
{
    public DateTime Now = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public DateTime UtcNow => Now;
    public void Advance(TimeSpan span) => Now += span;
}

internal static class Temp
{
    public static string NewDir() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "lookit-apptest-" + Guid.NewGuid().ToString("N"))).FullName;
}

public class GateTests
{
    private static LinkAccess Open(bool viewer = false, bool browser = false)
    {
        LinkAccess l = new() { Negotiated = true };
        return l;
    }

    private static WirePacket P(string instruction, string data = "") => WirePacket.Text(instruction, data);

    [Theory]
    [InlineData("MSG")]
    [InlineData("remote:input")]
    [InlineData("files:getdrives")]
    [InlineData("files:put:abc")]
    [InlineData("remote:cliptext")]
    [InlineData("remote:frame")]
    [InlineData("permit:1:files")]
    [InlineData("chatfile:x")]
    public void NothingPassesBeforeNegotiation(string instruction)
    {
        LinkAccess l = new();
        Assert.False(AccessGate.Check(l, P(instruction)));
    }

    [Fact]
    public void BasicRightsOnly()
    {
        LinkAccess l = Open();
        Assert.True(AccessGate.Check(l, P("MSG")));
        Assert.True(AccessGate.Check(l, P("permit:1:files")));
        Assert.True(AccessGate.Check(l, P("files:inbox:i1")));
        Assert.True(AccessGate.Check(l, P("chatfile:c1")));
        Assert.True(AccessGate.Check(l, P("File:c1")));
        Assert.False(AccessGate.Check(l, P("File:unknown")));
        Assert.False(AccessGate.Check(l, P("remote:input")));
        Assert.False(AccessGate.Check(l, P("files:getdrives")));
        Assert.False(AccessGate.Check(l, P("files:getfile:1")));
        Assert.False(AccessGate.Check(l, P("files:put:p1")));
        Assert.False(AccessGate.Check(l, P("remote:clipboard")));
        Assert.False(AccessGate.Check(l, P("remote:frame")));
        Assert.False(AccessGate.Check(l, P("remote:ack")));
        Assert.False(AccessGate.Check(l, P("whatever:else")));
        Assert.False(AccessGate.Check(l, P("")));
    }

    [Fact]
    public void ControlNeedsControl()
    {
        LinkAccess l = Open();
        l.Grant(Rights.View);
        Assert.True(AccessGate.Check(l, P("remote:ack")));
        Assert.False(AccessGate.Check(l, P("remote:input")));
        l.Grant(Rights.Control);
        Assert.True(AccessGate.Check(l, P("remote:input")));
        l.Revoke(Rights.Control);
        Assert.False(AccessGate.Check(l, P("remote:input")));
    }

    [Fact]
    public void FilesNeedFiles()
    {
        LinkAccess l = Open();
        foreach (string v in new[] { "files:getdrives", "files:getfile:1", "files:mkdir:1", "files:copyfile:1", "files:movefile:1", "files:delete:1", "files:put:p" })
            Assert.False(AccessGate.Check(l, P(v)));
        l.Grant(Rights.Files);
        foreach (string v in new[] { "files:getdrives", "files:getfile:1", "files:mkdir:1", "files:copyfile:1", "files:movefile:1", "files:delete:1", "files:put:p" })
            Assert.True(AccessGate.Check(l, P(v)));
        l.Revoke(Rights.Files);
        Assert.False(AccessGate.Check(l, P("files:delete:1")));
    }

    [Fact]
    public void PermitAnswerOnlyForOurQuestion()
    {
        LinkAccess l = Open();
        Assert.False(AccessGate.Check(l, P("permit-answer:q1:allow")));
        AccessGate.NoteOutgoing(l, P("permit:q1:watch"));
        Assert.True(AccessGate.Check(l, P("permit-answer:q1:allow")));
        Assert.False(AccessGate.Check(l, P("permit-answer:q2:allow")));
    }

    [Fact]
    public void ClipboardRight()
    {
        LinkAccess l = Open();
        Assert.False(AccessGate.Check(l, P("remote:cliptext")));
        l.Grant(Rights.Clipboard);
        Assert.True(AccessGate.Check(l, P("remote:cliptext")));
        Assert.True(AccessGate.Check(l, P("ClipFile:x")));
    }
}

public class PolicyTests
{
    [Fact]
    public void GrantLastsUntilTenMinutesAfterDrop()
    {
        FakeClock clock = new();
        AccessPolicy p = new(clock);
        p.GrantSession("k");
        p.LinkOpened("k");
        Assert.True(p.HasGrant("k"));
        clock.Advance(TimeSpan.FromHours(3));
        Assert.True(p.HasGrant("k"));
        p.LinkClosed("k");
        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.True(p.HasGrant("k"));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(p.HasGrant("k"));
    }

    [Fact]
    public void ForgetEndsGrant()
    {
        AccessPolicy p = new(new FakeClock());
        p.GrantSession("k");
        p.Forget("k");
        Assert.False(p.HasGrant("k"));
    }

    [Fact]
    public void DenyMutesForFiveMinutes()
    {
        FakeClock clock = new();
        AccessPolicy p = new(clock);
        p.MuteAfterDeny("k", "1234567890");
        Assert.True(p.IsMuted("k", "1234567890"));
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.True(p.IsMuted("k", "1234567890"));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(p.IsMuted("k", "1234567890"));
    }

    [Fact]
    public void OneQuestionPerDeviceAndThreeOverall()
    {
        AccessPolicy p = new(new FakeClock());
        Assert.Equal(AccessPolicy.OpenResult.Opened, p.TryOpenQuestion("a"));
        Assert.Equal(AccessPolicy.OpenResult.SameDevice, p.TryOpenQuestion("a"));
        Assert.Equal(AccessPolicy.OpenResult.Opened, p.TryOpenQuestion("b"));
        Assert.Equal(AccessPolicy.OpenResult.Opened, p.TryOpenQuestion("c"));
        Assert.Equal(AccessPolicy.OpenResult.TooMany, p.TryOpenQuestion("d"));
        p.CloseQuestion("a");
        Assert.Equal(AccessPolicy.OpenResult.Opened, p.TryOpenQuestion("d"));
    }

    [Fact]
    public void IgnoreRedialsAfterDisconnectExpires()
    {
        FakeClock clock = new();
        AccessPolicy p = new(clock);
        p.IgnoreRedials("k");
        Assert.True(p.IsIgnored("k"));
        clock.Advance(AccessPolicy.IgnoreAfterDisconnect + TimeSpan.FromSeconds(1));
        Assert.False(p.IsIgnored("k"));
    }
}

public class ContactTests
{
    [Fact]
    public void TouchKeyStateAndAccess()
    {
        string dir = Temp.NewDir();
        ContactStore s = new(dir);
        Assert.Equal(ContactStore.KeyState.New, s.CheckKey("1111111111", "AA", out _));
        s.Touch("1111111111", "AA", "Laptop", "pc", "10.0.0.2");
        Assert.Equal(ContactStore.KeyState.Same, s.CheckKey("1111111111", "AA", out _));
        Assert.Equal(ContactStore.KeyState.Changed, s.CheckKey("1111111111", "BB", out _));
        Assert.Equal(AccessLevel.Ask, s.AccessFor("AA"));
        s.SetAccess("AA", AccessLevel.Always);
        Assert.Equal(AccessLevel.Always, s.AccessFor("AA"));
        Assert.Equal(AccessLevel.Ask, s.AccessFor("unknown"));
        Assert.Equal(AccessLevel.Ask, s.AccessFor(""));
        // Persisted and reloaded.
        ContactStore again = new(dir);
        Assert.Equal(AccessLevel.Always, again.AccessFor("AA"));
        // Id changed, same key: same contact.
        s.Touch("2222222222", "AA", "Laptop", "pc", "10.0.0.2");
        Assert.Single(s.All().Where(c => c.Key == "AA"));
        Assert.Equal("2222222222", s.FindByKey("AA")!.Id);
    }

    [Fact]
    public void RemoveDeletesKeyAndAccess()
    {
        ContactStore s = new(Temp.NewDir());
        s.Touch("1111111111", "AA", "", "pc", "");
        s.SetAccess("AA", AccessLevel.Full);
        Assert.True(s.Remove("AA"));
        Assert.Null(s.FindByKey("AA"));
        Assert.Equal(AccessLevel.Ask, s.AccessFor("AA"));
    }

    [Fact]
    public void OthersAreCappedButKeptOnesStay()
    {
        ContactStore s = new(Temp.NewDir());
        s.Touch("9999999999", "KEEP", "", "pc", "");
        s.SetFavorite("KEEP", true);
        for (int i = 0; i < 80; i++)
            s.Touch((1000000000L + i).ToString(), "K" + i, "", "pc", "");
        Assert.True(s.All().Count <= ContactStore.MaxOthers + 1);
        Assert.NotNull(s.FindByKey("KEEP"));
    }

    [Fact]
    public void HistoryKeepsLastTwoHundred()
    {
        ContactStore s = new(Temp.NewDir());
        for (int i = 0; i < 260; i++)
            s.AddHistory("allowed", null, "1111111111", "AA");
        Assert.Equal(ContactStore.MaxHistory, s.History().Count);
    }

    [Fact]
    public void MigrationTakesFavoritesAndNamesButNotTrust()
    {
        string dir = Temp.NewDir();
        File.WriteAllText(Path.Combine(dir, "favorites.json"), JsonSerializer.Serialize(new[] { "111 222 3333" }));
        File.WriteAllText(Path.Combine(dir, "recent.json"), JsonSerializer.Serialize(new[] { "4445556666" }));
        File.WriteAllText(Path.Combine(dir, "names.json"), JsonSerializer.Serialize(new Dictionary<string, string> { ["1112223333"] = "Office" }));
        File.WriteAllText(Path.Combine(dir, "trusted.json"), JsonSerializer.Serialize(new[] { "1112223333" }));
        File.WriteAllText(Path.Combine(dir, "control.json"), JsonSerializer.Serialize(new[] { "1112223333" }));
        ContactStore s = new(dir);
        Contact office = s.FindById("1112223333")!;
        Assert.True(office.Favorite);
        Assert.Equal("Office", office.Name);
        Assert.Equal(AccessLevel.Ask, office.Access);
        Assert.NotNull(s.FindById("4445556666"));
        Assert.False(File.Exists(Path.Combine(dir, "trusted.json")));
        Assert.False(File.Exists(Path.Combine(dir, "control.json")));
        Assert.True(File.Exists(Path.Combine(dir, "contacts.json")));
    }

    [Fact]
    public void ShownNameIsAliasElseId()
    {
        ContactStore s = new(Temp.NewDir());
        s.Touch("1112223333", "AA", "Their PC", "pc", "");
        Assert.Equal("111 222 3333", s.FindByKey("AA")!.Shown);
        s.SetName("AA", "Mum");
        Assert.Equal("Mum", s.FindByKey("AA")!.Shown);
    }
}

public class PathTests
{
    [Theory]
    [InlineData("..\\x.txt")]
    [InlineData("../x.txt")]
    [InlineData("a\\b.txt")]
    [InlineData("C:\\x.txt")]
    [InlineData("x.txt:stream")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("name.")]
    public void BadNamesAreRefused(string name) => Assert.Null(PathGuard.SafeName(name));

    [Fact]
    public void GoodNamesAreKept()
    {
        Assert.Equal("photo 1.jpg", PathGuard.SafeName("photo 1.jpg"));
        string folder = Temp.NewDir();
        string? inside = PathGuard.Inside(folder, "a.txt");
        Assert.NotNull(inside);
        Assert.StartsWith(Path.GetFullPath(folder), inside);
        Assert.Null(PathGuard.Inside(folder, "..\\a.txt"));
    }

    [Theory]
    [InlineData("relative\\x")]
    [InlineData("\\\\server\\share\\x")]
    [InlineData("C:\\a\\..\\b")]
    [InlineData("C:\\a:stream")]
    public void BadPathsAreRefused(string path) => Assert.Null(PathGuard.AbsolutePath(path));

    [Fact]
    public void GoodAbsolutePathPasses() => Assert.NotNull(PathGuard.AbsolutePath("C:\\Users\\Public\\x.txt"));
}
