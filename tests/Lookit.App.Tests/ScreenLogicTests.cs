using Kdock.App;
using Kdock.App.Access;
using Xunit;

namespace Lookit.App.Tests;

public class ScreenLogicTests
{
    private static PersonRecord P(string id, string name, bool star = false, bool alias = false, Presence presence = Presence.Offline, int minutesAgo = 0)
        => new() { DeskId = id, DisplayName = name, IsFavorite = star, HasAlias = alias, Presence = presence, LastSeenUtc = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(-minutesAgo) };

    [Fact]
    public void Order_ConnectedThenStarThenNamedThenOthersByLastSeen()
    {
        PersonRecord other1 = P("3333333333", "Zed", minutesAgo: 5);
        PersonRecord other2 = P("4444444444", "Amy", minutesAgo: 1);
        PersonRecord named = P("5555555555", "Named", alias: true);
        PersonRecord star = P("6666666666", "Star", star: true);
        PersonRecord live = P("7777777777", "Live", presence: Presence.InSession);
        List<PersonRecord> list = new() { other1, other2, named, star, live };
        list.Sort(DeviceOrder.Instance);
        Assert.Equal(new[] { live, star, named, other2, other1 }, list);
    }

    [Fact]
    public void Filter_FindsByNameOrIdWithOrWithoutSpaces()
    {
        PersonRecord p = P("1234567890", "Mum's laptop", alias: true);
        Assert.True(DeviceFilter.Matches(p, ""));
        Assert.True(DeviceFilter.Matches(p, "mum"));
        Assert.True(DeviceFilter.Matches(p, "456"));
        Assert.True(DeviceFilter.Matches(p, "123 456"));
        Assert.False(DeviceFilter.Matches(p, "zzz"));
    }

    [Fact]
    public void AccessWords_ArePlain()
    {
        Assert.Equal("Asks first", AccessWords.For(AccessLevel.Ask));
        Assert.Equal("Always allowed", AccessWords.For(AccessLevel.Always));
        Assert.Equal("Full control", AccessWords.For(AccessLevel.Full));
        Assert.Equal("Blocked", AccessWords.For(AccessLevel.Blocked));
    }

    [Theory]
    [InlineData("wrong_device", "wrong device")]
    [InlineData("timeout", "no answer")]
    [InlineData("busy", "busy")]
    [InlineData("denied", "not allowed")]
    [InlineData("blocked", "not allowed")]
    public void Endings_HaveAKindAndANextStep(string reason, string kind)
    {
        CallEnding e = CallEnding.From(new AccessDeniedException(reason, "x"), "Mum");
        Assert.Equal(kind, e.Kind);
        Assert.False(string.IsNullOrWhiteSpace(e.NextStep));
        Assert.DoesNotContain("handshake", e.Text + e.Title + e.NextStep, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Endings_CancelledNewKeyAndNotOnline()
    {
        Assert.Equal("cancelled", CallEnding.From(new OperationCanceledException(), "Mum").Kind);
        Assert.Equal("new key", CallEnding.From(new ChangedKeyException("x"), "Mum").Kind);
        CallEnding off = CallEnding.FromServerError("That device is not online. Open Lookit on it and try again.", "Mum");
        Assert.Equal("not online", off.Kind);
        Assert.True(off.CanRetry);
    }

    [Fact]
    public void AQuestion_CanBeAnsweredOnlyOnce()
    {
        PermissionRequest r = new() { Id = "1", Kind = "files" };
        Assert.True(r.TryClaim());
        Assert.False(r.TryClaim());
    }

    [Fact]
    public async Task SetAccess_Lowering_DropsGrantAndLiveRights_AndTellsTheConversation()
    {
        await using Core a = Core.Create("1111111111", "Alpha");
        await using Core b = Core.Create("2222222222", "Beta");
        b.Prompter.Answer = AccessChoice.Always;
        int port = b.Listen();
        GatedSession ag = await a.DialAsync(port);
        GatedSession bg = await b.Accepted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        string key = a.Local.Identity.Fingerprint;
        Assert.Equal(AccessLevel.Always, b.Contacts.AccessFor(key));
        bg.Access.Grant(Rights.View | Rights.Control | Rights.Clipboard | Rights.Files);
        int lowered = 0;
        b.Center.AccessLowered += _ => lowered++;

        b.Center.SetAccess(key, AccessLevel.Always); // same level: nothing happens
        Assert.Equal(0, lowered);
        Assert.True(bg.Access.Has(Rights.Files));

        b.Center.SetAccess(key, AccessLevel.Ask);
        Assert.Equal(1, lowered);
        Assert.False(bg.Access.Has(Rights.View));
        Assert.False(bg.Access.Has(Rights.Control));
        Assert.False(bg.Access.Has(Rights.Clipboard));
        Assert.False(bg.Access.Has(Rights.Files));
        Assert.False(b.Center.Policy.HasGrant(key));
        Assert.Null(b.Center.Policy.RecallRights(key));
        Assert.Equal(AccessLevel.Ask, b.Contacts.AccessFor(key));

        b.Center.SetAccess(key, AccessLevel.Always); // raising does not fire
        Assert.Equal(1, lowered);
    }
}
