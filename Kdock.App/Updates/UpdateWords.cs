using DecimalCorp.Licensing;

namespace Kdock.App.Updates;

/// <summary>All the words Lookit shows about updates, in one place.</summary>
public static class UpdateWords
{
    public const string Section = "Updates";
    public const string InstallNow = "Install now";
    public const string Later = "Later";
    public const string CheckNow = "Check now";
    public const string Checking = "Checking for updates…";
    public const string Installing = "Installing… Lookit will restart.";
    public const string NoNotes = "Fixes and improvements.";

    public static string DockBadge(UpdateManifest ready) => $"Update {ready.Version}";

    public static string DockTip(UpdateManifest ready) => $"{Brand.Name} {ready.Version} is ready. Open Settings to install it.";

    public static string ReadyTitle(UpdateManifest ready) => $"{Brand.Name} {ready.Version} is ready to install";

    public static string Notes(UpdateManifest ready) => string.IsNullOrWhiteSpace(ready.Notes) ? NoNotes : ready.Notes.Trim();

    public static string Status(LookitUpdates updates)
    {
        if (updates.IsChecking)
            return Checking;
        string now = $"You have {Brand.Name} {updates.CurrentVersion}.";
        if (updates.State == UpdateState.Failed)
            return now + " The last download did not check out; Lookit will try again later.";
        UpdateAnswer? problem = updates.LastProblem;
        if (problem != null)
            return now + (problem.Unreachable
                ? " Couldn't reach the update server; Lookit will try again later."
                : " The update server said no: " + (problem.Message ?? problem.Error) + ".");
        if (updates.LastChecked is DateTime at)
            return now + $" It is up to date (checked {at.ToLocalTime():t}).";
        return now + " Lookit checks for updates by itself and asks before installing.";
    }

    public static string InstallProblem(InstallResult result) => result switch
    {
        InstallResult.NotWritable => $"{Brand.Name} can't replace itself because its folder is read-only. Nothing was changed. Move {Brand.Name} to a folder you can write to, or download the new version.",
        InstallResult.NotGenuine => "The downloaded update didn't check out, so it wasn't installed. Nothing was changed.",
        InstallResult.NotPortable => $"This copy of {Brand.Name} isn't running as its own .exe, so it can't update itself. Nothing was changed.",
        InstallResult.NothingReady => "There is no update ready to install.",
        _ => $"The update couldn't be installed. {Brand.Name} was left as it was.",
    };
}
