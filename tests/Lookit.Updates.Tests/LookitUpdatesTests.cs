using System.Diagnostics;
using DecimalCorp.Licensing;
using Kdock.App.Updates;
using Xunit;

namespace Lookit.Updates.Tests;

public class LookitUpdatesTests : IDisposable
{
    private static readonly byte[] Old = "lookit 1.0.0"u8.ToArray();
    private static readonly byte[] New = "lookit 1.2.0, a much better exe"u8.ToArray();

    private readonly TestFolder _t = new();
    private readonly TestSigner _signer = new();
    private readonly FakeServer _server = new();
    private readonly string _exe;
    private readonly string _updates;
    private readonly List<ProcessStartInfo> _started = new();
    private bool _startWorks = true;

    public LookitUpdatesTests()
    {
        _exe = _t.File("app\\Kdock.App.exe", Old);
        _updates = Path.Combine(_t.Path, "LocalAppData\\Lookit\\Updates");
        _server.File = New;
        _server.Update = _signer.Sign("Lookit", "1.2.0", "Kdock.App.exe", New);
    }

    public void Dispose()
    {
        _signer.Dispose();
        _t.Dispose();
    }

    private LookitUpdates Make(string? exe = null) => new("1.0.0", _updates, _signer.Keys, _server, exe ?? _exe,
        start: info => { _started.Add(info); return _startWorks; }, requestCode: () => "DREQ1.test");

    [Fact]
    public async Task Check_sends_the_request_code_and_no_licence_and_keeps_the_update_ready_without_installing()
    {
        using LookitUpdates u = Make();

        Assert.True(await u.CheckNowAsync());

        var check = Assert.Single(_server.Checks);
        Assert.Equal(("Lookit", "1.0.0", (string?)null, (string?)"DREQ1.test"), check);
        Assert.Equal("1.2.0", u.Ready!.Version);
        Assert.Equal("Faster sharing.", u.Ready.Notes);
        Assert.True(u.HasOffer);
        Assert.True(File.Exists(Path.Combine(_updates, "update.dupd")));
        Assert.Equal(Old, File.ReadAllBytes(_exe));
        Assert.Empty(_started);
    }

    [Fact]
    public async Task Background_checks_never_install()
    {
        using LookitUpdates u = Make();
        TaskCompletionSource ready = new();
        u.Changed += (_, _) => { if (u.Ready != null) ready.TrySetResult(); };

        u.Start(first: TimeSpan.FromMilliseconds(10), every: TimeSpan.FromHours(6));
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(_server.Checks);
        Assert.Equal(Old, File.ReadAllBytes(_exe));
        Assert.Empty(_started);
    }

    [Fact]
    public async Task Install_swaps_the_exe_and_starts_the_new_one_with_the_old_process_id()
    {
        using LookitUpdates u = Make();
        await u.CheckNowAsync();

        Assert.Equal(InstallResult.Started, u.Install());

        Assert.Equal(New, File.ReadAllBytes(_exe));
        Assert.Equal(Old, File.ReadAllBytes(_exe + ".old"));
        var info = Assert.Single(_started);
        Assert.Equal(_exe, info.FileName);
        Assert.Equal(new[] { "--after-update", Environment.ProcessId.ToString() }, info.ArgumentList);
    }

    [Fact]
    public async Task Install_puts_the_old_exe_back_when_the_new_one_does_not_start()
    {
        using LookitUpdates u = Make();
        await u.CheckNowAsync();
        _startWorks = false;

        Assert.Equal(InstallResult.Failed, u.Install());

        Assert.Equal(Old, File.ReadAllBytes(_exe));
        Assert.False(File.Exists(_exe + ".old"));
    }

    [Fact]
    public async Task Install_refuses_a_download_that_changed_after_the_check()
    {
        using LookitUpdates u = Make();
        await u.CheckNowAsync();
        File.WriteAllBytes(Path.Combine(_updates, "Kdock.App.exe"), "tampered lookit 1.2.0, same size!"u8.ToArray()[..New.Length]);

        Assert.Equal(InstallResult.NotGenuine, u.Install());

        Assert.Equal(Old, File.ReadAllBytes(_exe));
        Assert.Empty(_started);
    }

    [Fact]
    public async Task Install_refuses_when_the_saved_signed_update_is_gone()
    {
        using LookitUpdates u = Make();
        await u.CheckNowAsync();
        File.Delete(Path.Combine(_updates, "update.dupd"));

        Assert.Equal(InstallResult.NotGenuine, u.Install());
        Assert.Equal(Old, File.ReadAllBytes(_exe));
    }

    [Fact]
    public async Task Install_in_a_read_only_folder_says_so_and_changes_nothing()
    {
        using LookitUpdates u = Make();
        await u.CheckNowAsync();

        using (TestFolder.DenyWrite(Path.GetDirectoryName(_exe)!))
            Assert.Equal(InstallResult.NotWritable, u.Install());

        Assert.Equal(Old, File.ReadAllBytes(_exe));
        Assert.False(File.Exists(_exe + ".old"));
        Assert.Empty(_started);
    }

    [Fact]
    public async Task Install_refuses_when_not_running_as_its_own_exe()
    {
        using LookitUpdates u = Make(exe: @"C:\Program Files\dotnet\dotnet.exe");
        await u.CheckNowAsync();

        Assert.Equal(InstallResult.NotPortable, u.Install());
        Assert.Empty(_started);
    }

    [Fact]
    public async Task An_update_for_another_product_or_an_older_version_is_not_offered()
    {
        _server.Update = _signer.Sign("VisionPilot.Station", "9.0.0", "Kdock.App.exe", New);
        using (LookitUpdates u = Make())
            Assert.False(await u.CheckNowAsync());

        _server.Update = _signer.Sign("Lookit", "1.0.0", "Kdock.App.exe", New);
        using (LookitUpdates u = Make())
            Assert.False(await u.CheckNowAsync());

        Assert.Equal(0, _server.Downloads);
    }

    [Fact]
    public async Task An_update_signed_with_an_unknown_key_is_not_offered()
    {
        using TestSigner stranger = new();
        _server.Update = stranger.Sign("Lookit", "1.2.0", "Kdock.App.exe", New);
        using LookitUpdates u = Make();

        Assert.False(await u.CheckNowAsync());
        Assert.Null(u.Ready);
    }

    [Fact]
    public async Task Later_hides_the_offer_until_a_newer_version()
    {
        using LookitUpdates u = Make();
        await u.CheckNowAsync();

        u.Later();
        Assert.False(u.HasOffer);
        Assert.NotNull(u.Ready);

        byte[] newer = "lookit 1.3.0"u8.ToArray();
        _server.File = newer;
        _server.Update = _signer.Sign("Lookit", "1.3.0", "Kdock.App.exe", newer);
        await u.CheckNowAsync();
        Assert.True(u.HasOffer);
    }

    [Fact]
    public async Task A_server_problem_is_kept_for_the_user_and_nothing_is_ready()
    {
        _server.Answer = UpdateAnswer.Failure("not_licensed", "No licence");
        using LookitUpdates u = Make();

        Assert.False(await u.CheckNowAsync());
        Assert.Equal("not_licensed", u.LastProblem!.Error);
    }

    [Fact]
    public void FinishPreviousUpdate_deletes_the_old_exe()
    {
        File.WriteAllBytes(_exe + ".old", Old);

        LookitUpdates.FinishPreviousUpdate(new[] { "--after-update", "999999" }, _exe);

        Assert.False(File.Exists(_exe + ".old"));
    }

    [Fact]
    public void VersionOf_uses_three_parts_unless_there_is_a_revision()
    {
        Assert.Equal("1.0.0", LookitUpdates.VersionOf(new Version(1, 0, 0, 0)));
        Assert.Equal("1.2.3.4", LookitUpdates.VersionOf(new Version(1, 2, 3, 4)));
    }
}
