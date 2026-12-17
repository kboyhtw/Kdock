using Microsoft.Win32;

namespace Kdock.App;

internal static class StartupLaunch
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool IsEnabled
    {
        get
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return key?.GetValue(Brand.Name) is string;
        }
    }

    public static void Set(bool enabled)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled)
        {
            string? path = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(path))
                return;
            key.SetValue(Brand.Name, "\"" + path + "\"");
        }
        else
            key.DeleteValue(Brand.Name, false);
    }

    /// <summary>
    /// Brings both start-up mechanisms in line with the settings (see AdminMode.PlanStartup). Creating or deleting the task needs
    /// an elevated process: a normal copy only tries. A task it could not delete is removed the next time Lookit runs
    /// elevated, or by the task-started copy itself (App.OnStartup) before it shows anything.
    /// </summary>
    public static void Apply(bool runAtStartup, bool runAsAdministrator, bool elevated)
    {
        AdminMode.StartupPlan plan = AdminMode.PlanStartup(runAtStartup, runAsAdministrator, elevated);
        if (plan.Task)
        {
            // Drop the Run key only once the task really exists, so start-up never ends up with neither.
            Set(!StartupTask.Create());
            return;
        }
        Set(plan.RunKey);
        if (plan.DeleteTask && StartupTask.Exists())
            StartupTask.Delete();
    }
}
