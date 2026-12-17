using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Xml.Linq;

namespace Kdock.App;

/// <summary>
/// Start at sign-in with administrator rights. A Run-key entry cannot do that without a UAC question at every sign-in,
/// so a scheduled task with "highest privileges" is used instead. Only the built-in schtasks.exe is used.
/// </summary>
public static class StartupTask
{
    public const string TaskName = "Lookit";
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>
    /// The task definition: at log on of this user, run the exe with highest privileges, only while the user is signed in,
    /// no time limit, also on battery.
    /// </summary>
    public static string BuildXml(string exePath, string userName)
    {
        var doc = new XDocument(new XDeclaration("1.0", "UTF-16", null),
            new XElement(Ns + "Task", new XAttribute("version", "1.2"),
                new XElement(Ns + "RegistrationInfo",
                    new XElement(Ns + "Description", "Starts Lookit when you sign in, as administrator.")),
                new XElement(Ns + "Triggers",
                    new XElement(Ns + "LogonTrigger",
                        new XElement(Ns + "Enabled", "true"),
                        new XElement(Ns + "UserId", userName))),
                new XElement(Ns + "Principals",
                    new XElement(Ns + "Principal", new XAttribute("id", "Author"),
                        new XElement(Ns + "UserId", userName),
                        new XElement(Ns + "LogonType", "InteractiveToken"),
                        new XElement(Ns + "RunLevel", "HighestAvailable"))),
                new XElement(Ns + "Settings",
                    new XElement(Ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(Ns + "DisallowStartIfOnBatteries", "false"),
                    new XElement(Ns + "StopIfGoingOnBatteries", "false"),
                    new XElement(Ns + "AllowHardTerminate", "true"),
                    new XElement(Ns + "StartWhenAvailable", "false"),
                    new XElement(Ns + "AllowStartOnDemand", "true"),
                    new XElement(Ns + "Enabled", "true"),
                    new XElement(Ns + "Hidden", "false"),
                    new XElement(Ns + "ExecutionTimeLimit", "PT0S"),
                    new XElement(Ns + "Priority", "7")),
                new XElement(Ns + "Actions", new XAttribute("Context", "Author"),
                    new XElement(Ns + "Exec",
                        new XElement(Ns + "Command", exePath),
                        new XElement(Ns + "Arguments", AdminMode.FromTaskArgument),
                        new XElement(Ns + "WorkingDirectory", Path.GetDirectoryName(exePath) ?? "")))));
        return doc.Declaration + Environment.NewLine + doc.Root;
    }

    /// <summary>Needs an elevated process. Returns false when schtasks refused.</summary>
    public static bool Create()
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe))
            return false;
        string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
        string file = Path.Combine(Path.GetTempPath(), "lookit-task-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            // schtasks wants UTF-16 with a byte order mark
            File.WriteAllText(file, BuildXml(exe, user), Encoding.Unicode);
            return RunSchtasks("/Create", "/TN", TaskName, "/XML", file, "/F");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Deleting a highest-privilege task needs an elevated process; a normal copy just fails and returns false.</summary>
    public static bool Delete() => RunSchtasks("/Delete", "/TN", TaskName, "/F");

    public static bool Exists() => RunSchtasks("/Query", "/TN", TaskName);

    private static bool RunSchtasks(params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string a in args)
                info.ArgumentList.Add(a);
            using Process? p = Process.Start(info);
            if (p == null)
                return false;
            // read both pipes so schtasks never blocks on a full buffer
            p.StandardOutput.ReadToEndAsync();
            p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15000))
            {
                try { p.Kill(); } catch (InvalidOperationException) { }
                return false;
            }
            return p.ExitCode == 0;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
