using System;
using System.Text.Json.Serialization;

namespace Kdock.App.Access;

public enum AccessLevel
{
    Ask = 0,
    Always = 1,
    Full = 2,
    Blocked = 3
}

[Flags]
public enum Rights
{
    None = 0,
    Basic = 1,
    View = 2,
    Control = 4,
    Clipboard = 8,
    Files = 16
}

public interface IClock
{
    DateTime UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();
    public DateTime UtcNow => DateTime.UtcNow;
}

/// <summary>One device we know. Key is the device key fingerprint; empty for a contact taken over from an old list.</summary>
public sealed class Contact
{
    public string Id { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string OwnName { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public bool Favorite { get; set; }
    public AccessLevel Access { get; set; }
    public string LastAddress { get; set; } = string.Empty;
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }
    /// <summary>True once we asked "Save a name for this device?".</summary>
    public bool NameAsked { get; set; }

    [JsonIgnore]
    public string Shown => !string.IsNullOrWhiteSpace(Name) ? Name : (Id.Length == 10 ? Formatted(Id) : OwnName);

    [JsonIgnore]
    public bool IsKept => Favorite || !string.IsNullOrWhiteSpace(Name) || Access is AccessLevel.Always or AccessLevel.Full or AccessLevel.Blocked;

    public static string Formatted(string id) => id.Length == 10 ? $"{id[..3]} {id[3..6]} {id[6..]}" : id;
}

public sealed class HistoryEvent
{
    public DateTime Time { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}
