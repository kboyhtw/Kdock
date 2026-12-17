using System.Diagnostics;
using Kdock.App.Updates;
using Xunit;

namespace Lookit.Updates.Tests;

public class ExeSwapTests
{
    private static readonly byte[] Old = "old lookit"u8.ToArray();
    private static readonly byte[] New = "new lookit"u8.ToArray();

    [Fact]
    public void Replace_puts_the_new_exe_in_place_and_keeps_the_old_one_as_dot_old()
    {
        using TestFolder t = new();
        string exe = t.File("app\\Kdock.App.exe", Old);
        string download = t.File("updates\\Kdock.App.exe", New);

        Assert.Equal(SwapResult.Done, ExeSwap.Replace(exe, download));

        Assert.Equal(New, File.ReadAllBytes(exe));
        Assert.Equal(Old, File.ReadAllBytes(exe + ".old"));
        Assert.True(File.Exists(download));
    }

    [Fact]
    public void Replace_works_while_the_exe_is_running()
    {
        using TestFolder t = new();
        string exe = t.File("app\\Kdock.App.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);
        string download = t.File("updates\\Kdock.App.exe", New);
        Process running = Process.Start(new ProcessStartInfo(exe, "-n 30 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        t.Started.Add(running);
        Assert.Throws<IOException>(() => File.WriteAllBytes(exe, New)); // Windows does not let a running exe be overwritten …

        Assert.Equal(SwapResult.Done, ExeSwap.Replace(exe, download)); // … but it may be renamed

        Assert.Equal(New, File.ReadAllBytes(exe));
        Assert.False(running.HasExited);
        ExeSwap.CleanupOld(exe);
        Assert.True(File.Exists(exe + ".old"), "still in use, so it stays");
        running.Kill();
        running.WaitForExit(5000);
        ExeSwap.CleanupOld(exe);
        Assert.False(File.Exists(exe + ".old"));
    }

    [Fact]
    public void Replace_in_a_folder_that_cannot_be_written_changes_nothing()
    {
        using TestFolder t = new();
        string exe = t.File("app\\Kdock.App.exe", Old);
        string download = t.File("updates\\Kdock.App.exe", New);
        string folder = Path.GetDirectoryName(exe)!;

        using (TestFolder.DenyWrite(folder))
            Assert.Equal(SwapResult.NotWritable, ExeSwap.Replace(exe, download));

        Assert.Equal(Old, File.ReadAllBytes(exe));
        Assert.Equal(new[] { exe }, Directory.GetFiles(folder));
    }

    [Fact]
    public void Replace_puts_the_old_exe_back_when_the_copy_fails()
    {
        using TestFolder t = new();
        string exe = t.File("app\\Kdock.App.exe", Old);
        string download = t.File("updates\\Kdock.App.exe", New);

        using (new FileStream(download, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal(SwapResult.Failed, ExeSwap.Replace(exe, download));

        Assert.Equal(Old, File.ReadAllBytes(exe));
        Assert.False(File.Exists(exe + ".old"));
    }

    [Fact]
    public void Replace_deletes_a_stale_old_file_first()
    {
        using TestFolder t = new();
        string exe = t.File("app\\Kdock.App.exe", Old);
        t.File("app\\Kdock.App.exe.old", "older"u8.ToArray());
        string download = t.File("updates\\Kdock.App.exe", New);

        Assert.Equal(SwapResult.Done, ExeSwap.Replace(exe, download));

        Assert.Equal(Old, File.ReadAllBytes(exe + ".old"));
    }

    [Fact]
    public void RollBack_restores_the_old_exe()
    {
        using TestFolder t = new();
        string exe = t.File("app\\Kdock.App.exe", Old);
        string download = t.File("updates\\Kdock.App.exe", New);
        ExeSwap.Replace(exe, download);

        Assert.True(ExeSwap.RollBack(exe));

        Assert.Equal(Old, File.ReadAllBytes(exe));
        Assert.False(File.Exists(exe + ".old"));
    }
}
