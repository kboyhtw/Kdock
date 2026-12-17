using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace Kdock.App;

/// <summary>
/// "Run Lookit as administrator". Windows will not let a program that runs as a normal user click or type into an
/// administrator window (Task Manager, installers), so the owner can ask Lookit to run elevated. The decisions and the
/// argument handling are plain static methods so they can be tested without a UAC prompt.
/// </summary>
public static class AdminMode
{
    /// <summary>Added to the relaunched copy: the process id of the copy that is closing. The new copy waits for it.</summary>
    public const string AfterRestartArgument = "--after-restart";
    /// <summary>Stops the start-up relaunch (the guard against a relaunch loop).</summary>
    public const string NoElevateArgument = "--no-elevate";
    /// <summary>Passed by the scheduled task so a left-over task can tell it was started by the task.</summary>
    public const string FromTaskArgument = "--from-startup-task";

    private const int UserRefusedUac = 1223;

    public static bool IsElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception e) when (e is System.Security.SecurityException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Quotes one argument the way Windows (CommandLineToArgvW and .NET) reads it back.</summary>
    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
            return arg;
        var sb = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }
            if (c == '"')
            {
                // backslashes before a quote must be doubled, and the quote itself escaped
                sb.Append('\\', slashes * 2 + 1).Append('"');
            }
            else
                sb.Append('\\', slashes).Append(c);
            slashes = 0;
        }
        // backslashes before the closing quote must be doubled too
        sb.Append('\\', slashes * 2).Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// The command line for the relaunched copy: exactly the arguments this copy got, minus any older
    /// --after-restart pair, plus --after-restart with our process id.
    /// </summary>
    public static string BuildRelaunchArguments(string[] args, int ownProcessId)
    {
        var parts = new System.Collections.Generic.List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(AfterRestartArgument, StringComparison.OrdinalIgnoreCase))
            {
                i++; // skip its value too
                continue;
            }
            parts.Add(Quote(args[i]));
        }
        parts.Add(AfterRestartArgument);
        parts.Add(ownProcessId.ToString());
        return string.Join(' ', parts);
    }

    /// <summary>The process id after --after-restart, or null.</summary>
    public static int? ReadRestartPid(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(AfterRestartArgument, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(args[i + 1], out int pid) && pid > 0)
                return pid;
        }
        return null;
    }

    public static bool HasArgument(string[] args, string name)
    {
        foreach (string a in args)
        {
            if (a.Equals(name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// At start-up: relaunch elevated only when asked for, not already elevated, and not already a relaunch.
    /// The flag check is what stops a loop if Windows ever gives us a non-elevated copy back.
    /// </summary>
    public static bool ShouldElevateAtStartup(bool runAsAdministrator, bool elevated, string[] args)
        => runAsAdministrator && !elevated
           && !HasArgument(args, AfterRestartArgument) && !HasArgument(args, NoElevateArgument);

    /// <summary>Waits for the copy that is closing (it holds the LAN port). Does nothing without --after-restart.</summary>
    public static void WaitForPreviousCopy(string[] args, int timeoutMs = 30000)
    {
        int? pid = ReadRestartPid(args);
        if (pid == null)
            return;
        try
        {
            using Process old = Process.GetProcessById(pid.Value);
            old.WaitForExit(timeoutMs);
        }
        catch (ArgumentException)
        {
            // already gone
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
    }

    /// <summary>What to do with the two start-at-sign-in mechanisms for a given pair of settings.</summary>
    public readonly record struct StartupPlan(bool RunKey, bool Task, bool DeleteTask);

    /// <summary>
    /// Both on and elevated: the task, no Run key. Both on but not elevated: the task cannot be made yet, so the Run key stays
    /// and the start-up relaunch makes it elevated (it then switches to the task). Start-up on, admin off: Run key only.
    /// Start-up off: neither; a left-over task is deleted when we are allowed to.
    /// </summary>
    public static StartupPlan PlanStartup(bool runAtStartup, bool runAsAdministrator, bool elevated)
    {
        if (!runAtStartup)
            return new StartupPlan(RunKey: false, Task: false, DeleteTask: true);
        if (!runAsAdministrator)
            return new StartupPlan(RunKey: true, Task: false, DeleteTask: true);
        return elevated
            ? new StartupPlan(RunKey: false, Task: true, DeleteTask: false)
            : new StartupPlan(RunKey: true, Task: false, DeleteTask: false);
    }

    public enum RelaunchResult { Started, Declined, Failed }

    /// <summary>Starts this program again with the administrator question. The caller closes this copy when it says Started.</summary>
    public static RelaunchResult RelaunchElevated(string[] args)
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            return RelaunchResult.Failed;
        try
        {
            using Process? started = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = BuildRelaunchArguments(args, Environment.ProcessId),
                WorkingDirectory = System.IO.Path.GetDirectoryName(exe) ?? "",
            });
            return started != null ? RelaunchResult.Started : RelaunchResult.Failed;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == UserRefusedUac)
        {
            return RelaunchResult.Declined;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or System.IO.IOException)
        {
            return RelaunchResult.Failed;
        }
    }
}
