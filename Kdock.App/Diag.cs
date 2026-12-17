using System;
using System.IO;

namespace Kdock.App;

/// <summary>Test copies only (--data): why links end, written to diag.log in the data folder. Off in the real app.</summary>
internal static class Diag
{
    private static readonly object Gate = new();
    public static string? File { get; set; }

    public static void Log(string text)
    {
        string? file = File;
        if (file == null)
            return;
        try
        {
            lock (Gate)
                System.IO.File.AppendAllText(file, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
