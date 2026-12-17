using System.Reflection;
using Kdock.App;
using Kdock.App.Access;
using Kdock.Wire;
using Xunit;

namespace Lookit.App.Tests;

/// <summary>
/// Whole conversations (both PCs) over local links: a dropped link is redialled and file transfers go on to the same bytes.
/// A user's Disconnect restores nothing. Lowering access stops sharing.
/// </summary>
public class TransferResumeTests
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
        Assert.True(t.Join(TimeSpan.FromSeconds(90)), "test timed out");
        if (failure != null) throw new Exception(failure.Message, failure);
    }

    private static void Call(object vm, string method, params object[] args)
        => vm.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(vm, args);

    /// <summary>A = the PC that dials, B = the PC that shares its files. Both have a conversation.</summary>
    private sealed class Pair : IAsyncDisposable
    {
        public Core A = null!, B = null!;
        public ConversationHub HubA = null!, HubB = null!;
        public ConversationViewModel VmA = null!, VmB = null!;
        public int Port;
        public string Address => "127.0.0.1:" + Port;
        public string AKey => A.Local.Identity.Fingerprint;
        public int Redials;
        public bool _hosted;
        private CancellationTokenSource _stop = new();

        public static async Task<Pair> StartAsync(bool autoRestore = true)
        {
            Pair p = new() { A = Core.Create("1111111111", "Alpha"), B = Core.Create("2222222222", "Beta") };
            p.HubA = new ConversationHub(p.A.Dir) { Center = p.A.Center };
            p.HubB = new ConversationHub(p.B.Dir) { Center = p.B.Center };
            p.Port = p.B.Listen();
            p.B.Prompter.PermitAnswer = PermitChoice.Allow;
            // What the app does with every accepted link.
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        GatedSession g = await p.B.Accepted.Reader.ReadAsync(p._stop.Token);
                        ConversationViewModel vm = p.HubB.ForLink(g);
                        p.VmB = vm;
                        await vm.AcceptSessionAsync(g, "x");
                    }
                }
                catch (OperationCanceledException) { }
            });
            p.VmA = p.HubA.Get(p.Address);
            if (autoRestore)
                p.VmA.RestoreSession = async ct => { Interlocked.Increment(ref p.Redials); await p.VmA.ConnectDirectAsync(p.Address, ct); };
            await p.VmA.ConnectDirectAsync(p.Address);
            await p.VmA.RequestPermissionAsync("files");
            await Until(() => p.VmB != null && p.VmB.IsHostingFiles, "B shares files");
            return p;
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await VmA.DisconnectAsync(); } catch { }
            await A.DisposeAsync();
            await B.DisposeAsync();
        }
    }

    private static async Task Until(Func<bool> condition, string what, int seconds = 30)
    {
        DateTime end = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > end)
                throw new TimeoutException("Waited too long for: " + what);
            await Task.Delay(50);
        }
    }

    private static void DropA(Pair p)
        => ((GatedSession)p.VmA.GetType().GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(p.VmA)!).Close();

    private static string BigFile(string dir, string name, int megabytes)
    {
        byte[] data = new byte[megabytes * 1024 * 1024];
        new Random(1234).NextBytes(data);
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static void SameBytes(string a, string b)
    {
        Assert.True(File.Exists(b), "the copy exists");
        Assert.Equal(new FileInfo(a).Length, new FileInfo(b).Length);
        Assert.True(File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b)), "the copy has the same bytes");
    }

    [Fact]
    public void UploadResumesAfterADrop_AndIsByteIdentical()
    {
        OnSta(async () =>
        {
            await using Pair p = await Pair.StartAsync();
            string src = BigFile(Temp.NewDir(), "movie.bin", 64);
            string dest = Temp.NewDir();
            string target = Path.Combine(dest, "movie.bin");

            Task sending = p.VmA.UploadLocalAsync(src, dest);
            await Until(() => File.Exists(target) && new FileInfo(target).Length > 0, "upload started");
            long atDrop = new FileInfo(target).Length;
            DropA(p);
            try { await sending; } catch { }

            await Until(() => p.Redials >= 1, "A redialled");
            await Until(() => new FileInfo(target).Length == new FileInfo(src).Length, "upload completed", 60);
            await Task.Delay(500);
            SameBytes(src, target);
            Assert.True(atDrop < new FileInfo(src).Length, "the link was dropped part-way");
        });
    }

    [Fact]
    public void DownloadResumesAfterADrop_AndIsByteIdentical()
    {
        OnSta(async () =>
        {
            await using Pair p = await Pair.StartAsync();
            string srcDir = Temp.NewDir();
            string src = BigFile(srcDir, "report.bin", 64);
            string into = Temp.NewDir();
            string target = Path.Combine(into, "report.bin");

            await p.VmA.DownloadRemoteAsync(src, into);
            await Until(() => Directory.GetFiles(into).Length > 0, "download started");
            long atDrop = Directory.GetFiles(into).Sum(f => new FileInfo(f).Length);
            DropA(p);

            await Until(() => p.Redials >= 1, "A redialled");
            await Until(() => File.Exists(target) && new FileInfo(target).Length == new FileInfo(src).Length, "download completed", 60);
            await Task.Delay(500);
            SameBytes(src, target);
            Assert.True(atDrop < new FileInfo(src).Length, "the link was dropped part-way");
        });
    }

    [Fact]
    public void SharingFilesIsRestoredAfterADrop()
    {
        OnSta(async () =>
        {
            await using Pair p = await Pair.StartAsync();
            ConversationViewModel b = p.VmB;
            DropA(p);
            await Until(() => !b.IsLive, "B notices the drop", 10);
            await Until(() => p.Redials >= 1 && b.IsLive, "redialled and live again");
            await Task.Delay(500);
            Assert.True(b.IsHostingFiles);
        });
    }

    [Fact]
    public void AfterAUserDisconnect_OnTheDialler_NothingIsRedialled()
    {
        OnSta(async () =>
        {
            await using Pair p = await Pair.StartAsync();
            await p.VmA.DisconnectAsync(userInitiated: true);
            await Task.Delay(3000);
            Assert.Equal(0, p.Redials);
            Assert.False(p.VmA.WantsLive);
            Assert.False(p.VmA.IsLive);
        });
    }

    [Fact]
    public void AfterAUserDisconnect_OnTheSharingPc_NothingIsRestoredAndTheRedialIsRefused()
    {
        OnSta(async () =>
        {
            await using Pair p = await Pair.StartAsync();
            ConversationViewModel b = p.VmB;
            Assert.True(b.IsHostingFiles);

            await b.DisconnectAsync(userInitiated: true);
            await Task.Delay(4000);

            Assert.False(b.WantsLive);
            Assert.False(b.IsLive);
            Assert.False(b.IsHostingFiles);
            Assert.False(p.VmA.IsLive);
            Assert.False(p.B.Center.Policy.HasGrant(p.AKey));
        });
    }

    [Fact]
    public void LoweringAccess_StopsFilesAndScreenOnTheLiveConversation()
    {
        OnSta(async () =>
        {
            await using Pair p = await Pair.StartAsync();
            ConversationViewModel b = p.VmB;
            Call(b, "SetHostingScreen", true);
            Assert.True(b.IsHostingFiles);
            Assert.True(b.IsHostingScreen);

            string key = p.AKey;
            p.B.Center.SetAccess(key, AccessLevel.Always);
            p.B.Center.SetAccess(key, AccessLevel.Ask);
            await Until(() => !b.IsHostingFiles && !b.IsHostingScreen, "sharing stopped", 10);
        });
    }
}
