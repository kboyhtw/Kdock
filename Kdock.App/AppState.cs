using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Kdock.App;

public sealed class AppState
{
    /// <param name="dataDirectory">A folder given with --data. Null means the normal folder in AppData. With an own folder the old per-user ID file is never read.</param>
    public AppState(string? dataDirectory = null)
    {
        IsCustomData = !string.IsNullOrWhiteSpace(dataDirectory);
        DataDirectory = IsCustomData
            ? Path.GetFullPath(dataDirectory!)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kdock");
        Directory.CreateDirectory(DataDirectory);
        DeskId = LoadDeskId();
    }

    public string DataDirectory { get; }

    /// <summary>True when started with --data: own key, own folders, no updates, no start with Windows, no discovery beacon.</summary>
    public bool IsCustomData { get; }

    public string DeskId { get; private set; }

    /// <summary>The name this device shows to others.</summary>
    public string DeviceName => Environment.MachineName;

    public string DisplayDeskId => FormatDeskId(DeskId);

    public static string FormatDeskId(string id)
    {
        string digits = new string((id ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length != 10)
            return id ?? string.Empty;

        return $"{digits[..3]} {digits[3..6]} {digits[6..]}";
    }

    /// <summary>Makes a new random ID and saves it (used when the server says the old ID belongs to another key).</summary>
    public string RegenerateDeskId()
    {
        string generated = GenerateDeskId();
        File.WriteAllText(Path.Combine(DataDirectory, "desk.id"), generated, Encoding.UTF8);
        DeskId = generated;
        return generated;
    }

    private string LoadDeskId()
    {
        string path = Path.Combine(DataDirectory, "desk.id");
        string? existing = ReadDeskId(path);
        if (existing != null)
            return existing;

        string? legacy = null;
        if (!IsCustomData)
        {
            legacy = ReadDeskId(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Task",
                "desk.id"));
        }
        string generated = legacy ?? GenerateDeskId();
        File.WriteAllText(path, generated, Encoding.UTF8);
        return generated;
    }

    private static string? ReadDeskId(string path)
    {
        if (!File.Exists(path))
            return null;

        string value = File.ReadAllText(path).Trim();
        string digits = new string(value.Where(char.IsDigit).ToArray());
        return digits.Length == 10 ? digits : null;
    }

    private static string GenerateDeskId()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        ulong value = BitConverter.ToUInt64(bytes);
        return (value % 10_000_000_000UL).ToString("D10");
    }
}
