using System.IO;

namespace Kdock.App.Updates;

/// <summary>What <see cref="ExeSwap.Replace"/> did.</summary>
public enum SwapResult
{
    /// <summary>The new exe is in place; the old one is next to it as <c>.old</c>.</summary>
    Done,
    /// <summary>The folder cannot be written. Nothing was changed.</summary>
    NotWritable,
    /// <summary>Something went wrong. Nothing was changed (the old exe is back in place).</summary>
    Failed,
}

/// <summary>
/// Replaces Lookit's own portable exe with a new one: Windows lets a running exe be renamed (not overwritten), so the running exe
/// becomes <c>.old</c>, the new exe is copied into its place and started, and the next start deletes <c>.old</c>.
/// </summary>
public static class ExeSwap
{
    public const string OldSuffix = ".old";

    public static string OldPathOf(string exe) => exe + OldSuffix;

    /// <summary>Puts <paramref name="newExe"/> in the place of <paramref name="exe"/>; the running file stays as <c>exe.old</c>.</summary>
    public static SwapResult Replace(string exe, string newExe)
    {
        string? folder = Path.GetDirectoryName(exe);
        if (folder == null || !File.Exists(exe) || !File.Exists(newExe))
            return SwapResult.Failed;
        if (!CanWrite(folder))
            return SwapResult.NotWritable;

        string old = OldPathOf(exe);
        try
        {
            if (File.Exists(old))
                File.Delete(old);
        }
        catch (UnauthorizedAccessException)
        {
            return SwapResult.NotWritable;
        }
        catch (IOException)
        {
            return SwapResult.Failed; // an earlier copy may still be running from it
        }

        try
        {
            File.Move(exe, old);
        }
        catch (UnauthorizedAccessException)
        {
            return SwapResult.NotWritable;
        }
        catch (IOException)
        {
            return SwapResult.Failed;
        }

        try
        {
            File.Copy(newExe, exe);
            return SwapResult.Done;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            RollBack(exe);
            return SwapResult.Failed;
        }
    }

    /// <summary>Puts <c>exe.old</c> back in place of <paramref name="exe"/>. False when it could not.</summary>
    public static bool RollBack(string exe)
    {
        string old = OldPathOf(exe);
        if (!File.Exists(old))
            return false;
        try
        {
            if (File.Exists(exe))
                File.Delete(exe);
            File.Move(old, exe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Deletes <c>exe.old</c> left by an update. Quietly does nothing when it is still in use.</summary>
    public static void CleanupOld(string exe)
    {
        try
        {
            string old = OldPathOf(exe);
            if (File.Exists(old))
                File.Delete(old);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static bool CanWrite(string folder)
    {
        string probe = Path.Combine(folder, ".lookit-write-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(probe))
                    File.Delete(probe);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
