using System.Net;
using System.Windows.Threading;
using Kdock.App;
using Kdock.App.Access;
using Kdock.Wire;
using Xunit;

namespace Lookit.App.Tests;

/// <summary>A user's Disconnect must end the grant and the saved rights. A link that drops by itself must keep them.</summary>
public class DisconnectTests
{
    private static void OnSta(Func<Task> body)
    {
        Exception? failure = null;
        Thread t = new(() =>
        {
            try { body().GetAwaiter().GetResult(); }
            catch (Exception ex) { failure = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(60)), "test timed out");
        if (failure != null) throw new Exception(failure.Message, failure);
    }

    private sealed class Rig : IAsyncDisposable
    {
        public Core A = null!, B = null!;
        public ConversationHub Hub = null!;
        public int Port;
        public string AKey => A.Local.Identity.Fingerprint;

        public static Rig Create()
        {
            Rig r = new() { A = Core.Create("1111111111", "Alpha"), B = Core.Create("2222222222", "Beta") };
            r.Hub = new ConversationHub(r.B.Dir) { Center = r.B.Center };
            r.Port = r.B.Listen();
            return r;
        }

        public async Task<(GatedSession dialled, GatedSession accepted)> ConnectAsync()
        {
            GatedSession ag = await A.DialAsync(Port);
            GatedSession bg = await B.Accepted.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            return (ag, bg);
        }

        public async ValueTask DisposeAsync()
        {
            await A.DisposeAsync();
            await B.DisposeAsync();
        }
    }

    [Fact]
    public void UserDisconnectInTheConversation_ForgetsGrantAndRights_AndIgnoresQuickRedial()
    {
        OnSta(async () =>
        {
            await using Rig r = Rig.Create();
            (GatedSession ag, GatedSession bg) = await r.ConnectAsync();
            bg.Access.Grant(Rights.View);
            ConversationViewModel vm = r.Hub.ForLink(bg);
            await vm.AcceptSessionAsync(bg, "x");
            Assert.True(r.B.Center.Policy.HasGrant(r.AKey));

            await vm.DisconnectAsync(userInitiated: true);
            await Task.Delay(500);

            Assert.True(bg.Cut);
            Assert.False(r.B.Center.Policy.HasGrant(r.AKey));
            Assert.Null(r.B.Center.Policy.RecallRights(r.AKey));
            Assert.True(r.B.Center.Policy.IsIgnored(r.AKey));
            await Assert.ThrowsAsync<AccessDeniedException>(() => r.A.DialAsync(r.Port));
            Assert.Equal(1, r.B.Prompter.Asked);
            Assert.False(vm.WantsLive);
        });
    }

    [Fact]
    public void RefusedRedial_StopsAutoRestore()
    {
        OnSta(async () =>
        {
            await using Rig r = Rig.Create();
            (GatedSession ag, GatedSession bg) = await r.ConnectAsync();
            ConversationViewModel vm = r.Hub.ForLink(bg);
            await vm.AcceptSessionAsync(bg, "x");
            int tries = 0;
            vm.RestoreSession = _ => { tries++; throw new AccessDeniedException("denied", "no"); };

            ag.Close();
            await Task.Delay(2500);

            Assert.Equal(1, tries);
            Assert.False(vm.WantsLive);
        });
    }

    [Fact]
    public void LinkThatDropsByItself_StillGetsItsRightsBack()
    {
        OnSta(async () =>
        {
            await using Rig r = Rig.Create();
            (GatedSession ag, GatedSession bg) = await r.ConnectAsync();
            bg.Access.Grant(Rights.View);
            ConversationViewModel vm = r.Hub.ForLink(bg);
            await vm.AcceptSessionAsync(bg, "x");

            ag.Close();
            await Task.Delay(700);

            Assert.False(bg.Cut);
            LinkAccess.State? back = r.B.Center.Policy.RecallRights(r.AKey);
            Assert.NotNull(back);
            Assert.True(r.B.Center.Policy.HasGrant(r.AKey));
        });
    }

    [Fact]
    public void ReplacedLink_IsNotAUserDisconnect_AndOldLinkDoesNotOverwriteTheNewOnesRights()
    {
        OnSta(async () =>
        {
            await using Rig r = Rig.Create();
            (GatedSession ag1, GatedSession bg1) = await r.ConnectAsync();
            bg1.Access.Grant(Rights.View | Rights.Files);
            (GatedSession ag2, GatedSession bg2) = await r.ConnectAsync();
            Assert.Equal(1, r.B.Prompter.Asked);

            ag1.Close();
            await Task.Delay(700);

            Assert.False(bg1.Cut);
            Assert.False(bg2.Cut);
            Assert.True(bg2.IsConnected);
            Assert.False(r.B.Center.Policy.IsIgnored(r.AKey));
            Assert.Null(r.B.Center.Policy.RecallRights(r.AKey));
        });
    }
}
