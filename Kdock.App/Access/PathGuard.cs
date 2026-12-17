using System;
using System.IO;
using System.Linq;

namespace Kdock.App.Access;

/// <summary>
/// Names and paths that come from another device. A name is a name only; a path stays inside the target folder.
/// Reaching other drives is allowed only where the user gave full access, and only through an explicit absolute path.
/// </summary>
public static class PathGuard
{
    private static readonly string[] Reserved =
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>Returns a safe single file name or null. Rejects separators, "..", drives, streams (:), reserved device names, control characters.</summary>
    public static string? SafeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        string n = name.Trim();
        if (n.Length > 200 || n is "." or "..")
            return null;
        if (n.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0 || n.Any(char.IsControl))
            return null;
        if (n.EndsWith('.') || n.EndsWith(' '))
            return null;
        string stem = n.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (Reserved.Contains(stem))
            return null;
        return n;
    }

    /// <summary>The full path of a name inside a folder, or null when the name is not safe or the result would leave the folder.</summary>
    public static string? Inside(string folder, string? name)
    {
        string? safe = SafeName(name);
        if (safe == null || string.IsNullOrWhiteSpace(folder))
            return null;
        string root = Path.GetFullPath(folder).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(root, safe));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && full.Length > root.Length ? full : null;
    }

    /// <summary>A path a peer with files access names directly. It must be an absolute local path without streams, device names or "..".</summary>
    public static string? AbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        string p = path.Trim();
        if (p.Any(char.IsControl) || p.StartsWith(@"\\", StringComparison.Ordinal) || p.StartsWith("//", StringComparison.Ordinal))
            return null;
        if (!Path.IsPathFullyQualified(p))
            return null;
        string rest = p.Length > 2 ? p[2..] : string.Empty;
        if (rest.Contains(':') || p.Length < 2 || p[1] != ':')
            return null;
        string[] parts = p[3..].Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(part => part is ".." or "." || SafeSegment(part) == false))
            return null;
        return Path.GetFullPath(p);
    }

    private static bool SafeSegment(string part)
    {
        if (part.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|' }) >= 0)
            return false;
        string stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
        return !Reserved.Contains(stem);
    }

    /// <summary>An id used in a file name or dictionary (resume ids, transfer ids): letters, digits and dashes only.</summary>
    public static bool IsSafeId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
