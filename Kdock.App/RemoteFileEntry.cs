using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Kdock.App;

public sealed class RemoteFileEntry
{
    public string Path { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public DateTime? Modified { get; init; }
    public string Type => IsFolder ? (Path.TrimEnd('\\').Length <= 3 ? "Drive" : "File folder") : (System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant() + " File");
    public string SizeText => IsFolder || Size < 0 ? string.Empty : Size < 1024 ? $"{Size} B" : Size < 1024 * 1024 ? $"{Size / 1024.0:0.0} KB" : $"{Size / 1024.0 / 1024.0:0.0} MB";
    public string ModifiedText => Modified?.ToString("g") ?? string.Empty;
    public System.Windows.Media.ImageSource Icon => IsFolder ? ShellIconSource.Folder : ShellIconSource.ForName(Name);

    private static readonly char[] Separators = { '\\', '/' };

    /// <summary>
    /// The folder above <paramref name="path"/> on the other device, or empty for its top list.
    /// A phone path (with /) never goes above the top folders it listed in <paramref name="roots"/>.
    /// </summary>
    public static string ParentOf(string path, IReadOnlyCollection<string> roots)
    {
        string current = (path ?? string.Empty).Trim();
        if (current.Length == 0)
            return string.Empty;
        if (current.IndexOf('/') < 0)
        {
            // Windows: C:\a\b -> C:\a, C:\ -> drives
            string win = current.TrimEnd('\\');
            int cut = win.LastIndexOf('\\');
            if (cut < 0)
                return string.Empty;
            string up = win[..cut];
            return up.EndsWith(':') ? up + "\\" : up;
        }
        string trimmed = current.Length > 1 ? current.TrimEnd('/') : current;
        if (roots.Any(root => SameFolder(root, trimmed)))
            return string.Empty;
        int slash = trimmed.LastIndexOf('/');
        string parent = slash <= 0 ? "/" : trimmed[..slash];
        if (roots.Count > 0 && !roots.Any(root => SameFolder(root, parent) || parent.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal)))
            return string.Empty;
        return parent;
    }

    private static bool SameFolder(string a, string b) =>
        string.Equals(a.TrimEnd('/', '\\'), b.TrimEnd('/', '\\'), StringComparison.Ordinal);

    public static RemoteFileEntry Parse(string value, bool folder)
    {
        string path = value ?? string.Empty;
        long size = folder ? 0 : -1;
        DateTime? modified = null;
        string? shownName = null;
        int tab = path.IndexOf('\t');
        if (tab >= 0)
        {
            string metadata = path[(tab + 1)..];
            path = path[..tab];
            string[] parts = metadata.Split('\t');
            if (parts.Length > 0)
                long.TryParse(parts[0], out size);
            if (parts.Length > 1 && long.TryParse(parts[1], out long ticks) && ticks > 0)
                modified = new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();
            if (parts.Length > 2 && parts[2].Length > 0)
                shownName = parts[2];
        }
        // a PC sends C:\a\b, a phone sends /storage/emulated/0/b
        string trimmed = path.Length > 1 ? path.TrimEnd('\\', '/') : path;
        int slash = trimmed.LastIndexOfAny(Separators);
        return new RemoteFileEntry
        {
            Path = path,
            Name = shownName ?? (slash >= 0 ? trimmed[(slash + 1)..] : trimmed),
            IsFolder = folder,
            Size = size,
            Modified = modified
        };
    }
}
