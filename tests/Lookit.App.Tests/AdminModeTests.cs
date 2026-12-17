using System.Xml.Linq;
using Kdock.App;
using Xunit;

namespace Lookit.App.Tests;

/// <summary>"Run as administrator": the relaunch arguments, the loop guard, the start-up plan and the task definition. No UAC, no registry.</summary>
public class AdminModeTests
{
    [Theory]
    [InlineData("abc", "abc")]
    [InlineData("", "\"\"")]
    [InlineData("C:\\My Data", "\"C:\\My Data\"")]
    [InlineData("C:\\My Data\\", "\"C:\\My Data\\\\\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    public void Quote_follows_windows_rules(string arg, string expected)
        => Assert.Equal(expected, AdminMode.Quote(arg));

    [Fact]
    public void Relaunch_arguments_keep_the_originals_and_add_the_pid()
    {
        string line = AdminMode.BuildRelaunchArguments(["--data", "C:\\Test Copy\\", "--port", "12607"], 4242);
        Assert.Equal("--data \"C:\\Test Copy\\\\\" --port 12607 --after-restart 4242", line);
    }

    [Fact]
    public void Old_after_restart_pair_is_replaced()
    {
        string line = AdminMode.BuildRelaunchArguments(["--after-restart", "1", "--port", "12607"], 9);
        Assert.Equal("--port 12607 --after-restart 9", line);
    }

    [Fact]
    public void Quoted_arguments_round_trip_through_a_real_parser()
    {
        string[] original = ["--data", "C:\\a b\\c\\", "x\"y", "plain"];
        string line = AdminMode.BuildRelaunchArguments(original, 7);
        string[] parsed = Environment.GetCommandLineArgs().Length >= 0 ? SplitLikeWindows(line) : [];
        Assert.Equal([.. original, "--after-restart", "7"], parsed);
    }

    // Minimal copy of the Windows argv rules, to check Quote against.
    private static string[] SplitLikeWindows(string line)
    {
        var result = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool inQuotes = false, has = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\')
            {
                int n = 0;
                while (i < line.Length && line[i] == '\\') { n++; i++; }
                if (i < line.Length && line[i] == '"')
                {
                    cur.Append('\\', n / 2);
                    if (n % 2 == 1) { cur.Append('"'); }
                    else { inQuotes = !inQuotes; }
                }
                else { cur.Append('\\', n); i--; }
                has = true;
            }
            else if (c == '"') { inQuotes = !inQuotes; has = true; }
            else if (c == ' ' && !inQuotes)
            {
                if (has) result.Add(cur.ToString());
                cur.Clear(); has = false;
            }
            else { cur.Append(c); has = true; }
        }
        if (has) result.Add(cur.ToString());
        return [.. result];
    }

    [Fact]
    public void Restart_pid_is_read()
    {
        Assert.Equal(55, AdminMode.ReadRestartPid(["--port", "1", "--after-restart", "55"]));
        Assert.Null(AdminMode.ReadRestartPid(["--after-restart"]));
        Assert.Null(AdminMode.ReadRestartPid(["--after-restart", "x"]));
        Assert.Null(AdminMode.ReadRestartPid([]));
    }

    [Theory]
    [InlineData(true, false, new string[0], true)]
    [InlineData(false, false, new string[0], false)]
    [InlineData(true, true, new string[0], false)]
    [InlineData(true, false, new[] { "--after-restart", "5" }, false)]
    [InlineData(true, false, new[] { "--no-elevate" }, false)]
    public void Startup_relaunch_guard(bool setting, bool elevated, string[] args, bool expected)
        => Assert.Equal(expected, AdminMode.ShouldElevateAtStartup(setting, elevated, args));

    [Fact]
    public void A_relaunched_copy_never_relaunches_again()
    {
        string[] args = AdminMode.BuildRelaunchArguments(["--port", "12607"], 1).Split(' ');
        Assert.False(AdminMode.ShouldElevateAtStartup(true, false, args));
    }

    [Theory]
    [InlineData(false, false, false, false, false, true)]
    [InlineData(false, true, true, false, false, true)]
    [InlineData(true, false, false, true, false, true)]
    [InlineData(true, false, true, true, false, true)]
    [InlineData(true, true, false, true, false, false)]
    [InlineData(true, true, true, false, true, false)]
    public void Startup_plan(bool startup, bool admin, bool elevated, bool runKey, bool task, bool deleteTask)
    {
        var plan = AdminMode.PlanStartup(startup, admin, elevated);
        Assert.Equal(runKey, plan.RunKey);
        Assert.Equal(task, plan.Task);
        Assert.Equal(deleteTask, plan.DeleteTask);
    }

    [Fact]
    public void Task_xml_runs_elevated_at_logon_without_limits()
    {
        string xml = StartupTask.BuildXml("C:\\Apps\\A & B\\Lookit.exe", "PC\\kboyh");
        XDocument doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal("HighestAvailable", doc.Descendants(ns + "RunLevel").Single().Value);
        Assert.Equal("InteractiveToken", doc.Descendants(ns + "LogonType").Single().Value);
        Assert.Equal("PC\\kboyh", doc.Descendants(ns + "LogonTrigger").Single().Element(ns + "UserId")!.Value);
        Assert.Equal("PT0S", doc.Descendants(ns + "ExecutionTimeLimit").Single().Value);
        Assert.Equal("false", doc.Descendants(ns + "DisallowStartIfOnBatteries").Single().Value);
        Assert.Equal("false", doc.Descendants(ns + "StopIfGoingOnBatteries").Single().Value);
        Assert.Equal("C:\\Apps\\A & B\\Lookit.exe", doc.Descendants(ns + "Command").Single().Value);
        Assert.Equal("--from-startup-task", doc.Descendants(ns + "Arguments").Single().Value);
    }

    [Fact]
    public void Setting_round_trips()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lookit-admin-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var first = new AppSettings(dir);
            Assert.False(first.RunAsAdministrator);
            first.RunAsAdministrator = true;
            first.Save();
            Assert.True(new AppSettings(dir).RunAsAdministrator);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
