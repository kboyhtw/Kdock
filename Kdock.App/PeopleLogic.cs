using System;
using System.Collections.Generic;
using System.Linq;
using Kdock.App.Access;

namespace Kdock.App;

/// <summary>Order of the device list: connected, then favourites, then named devices, then the rest by last seen.</summary>
public sealed class DeviceOrder : IComparer<PersonRecord>, System.Collections.IComparer
{
    public static readonly DeviceOrder Instance = new();

    public int Compare(PersonRecord? a, PersonRecord? b)
    {
        if (ReferenceEquals(a, b)) return 0;
        if (a == null) return 1;
        if (b == null) return -1;
        int result = Rank(a).CompareTo(Rank(b));
        if (result != 0) return result;
        result = b.LastSeenUtc.CompareTo(a.LastSeenUtc);
        if (result != 0) return result;
        return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
    }

    int System.Collections.IComparer.Compare(object? x, object? y) => Compare(x as PersonRecord, y as PersonRecord);

    private static int Rank(PersonRecord p)
    {
        if (p.Presence == Presence.InSession) return 0;
        if (p.IsFavorite) return 1;
        if (p.HasAlias) return 2;
        return 3;
    }
}

public static class DeviceFilter
{
    /// <summary>True when the name or the ID contains the text. IDs match with or without spaces.</summary>
    public static bool Matches(PersonRecord person, string search)
    {
        string text = (search ?? string.Empty).Trim();
        if (text.Length == 0) return true;
        if (person.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
        if (person.OwnName.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
        string digits = new(text.Where(char.IsDigit).ToArray());
        string id = new(person.DeskId.Where(char.IsDigit).ToArray());
        return person.DeskId.Contains(text, StringComparison.OrdinalIgnoreCase) || (digits.Length > 0 && id.Contains(digits, StringComparison.Ordinal));
    }
}

public static class AccessWords
{
    public static string For(AccessLevel level) => level switch
    {
        AccessLevel.Always => "Always allowed",
        AccessLevel.Full => "Full control",
        AccessLevel.Blocked => "Blocked",
        _ => "Asks first"
    };

    public static string Explain(AccessLevel level) => level switch
    {
        AccessLevel.Always => "They can connect without asking. Seeing your screen, files and control still ask first.",
        AccessLevel.Full => "They can see your screen, use your mouse and keyboard, reach all your files and share the clipboard, without asking.",
        AccessLevel.Blocked => "They cannot connect at all.",
        _ => "You are asked every time they try to connect."
    };
}

/// <summary>What the user sees when a call does not work, and what to do next.</summary>
public sealed record CallEnding(string Kind, string Title, string Text, string NextStep, bool CanRetry)
{
    public static CallEnding From(Exception ex, string shown)
    {
        switch (ex)
        {
            case ChangedKeyException:
                return new("new key", shown + " looks different", "This is not the same device as before. It may be a new PC, or someone else.", "Check with them by phone before you connect again.", false);
            case OperationCanceledException:
                return new("cancelled", "Cancelled", "You stopped the call.", "Press Connect to try again.", true);
            case AccessDeniedException denied:
                return denied.Reason switch
                {
                    "wrong_device" => new("wrong device", "Not the device you called", "A different device answered this ID.", "Check the ID with the other person, then try again.", false),
                    "timeout" => new("no answer", "No answer", shown + " did not answer in time.", "They may be away. Try again later.", true),
                    "busy" => new("busy", shown + " is busy", "They are answering another question.", "Try again in a moment.", true),
                    "closed" => new("no answer", "Call ended", shown + " closed the link.", "Try again.", true),
                    "blocked" => new("not allowed", "Not allowed", shown + " does not accept calls from this PC.", "Ask them to allow this PC.", false),
                    _ => new("not allowed", "Not allowed", shown + " said no.", "You can ask them to allow it, then try again.", false)
                };
            default:
                return new("failed", "Could not connect", ex.Message, "Try again.", true);
        }
    }

    /// <summary>The server could not start the call (the other device is not online and similar).</summary>
    public static CallEnding FromServerError(string? text, string shown)
    {
        string message = text ?? string.Empty;
        if (message.Contains("not online", StringComparison.OrdinalIgnoreCase))
            return new("not online", shown + " is not online", "Lookit is not open on that device, or it has no internet.", "Open " + Brand.Name + " on it, then try again.", true);
        return new("failed", "Could not connect", message.Length > 0 ? message : "The call did not start.", "Try again.", true);
    }
}

public static class HistoryText
{
    public static string Describe(HistoryEvent item) => item.Kind switch
    {
        "connected" => "Connected",
        "disconnected" => "Disconnected",
        "denied" => "You said no",
        "missed question" => "Asked to connect, no answer",
        "removed" => "Removed",
        "blocked" => "Blocked",
        "access changed" => "Access changed",
        "key changed" => "Device looked different",
        _ => item.Kind.Length > 0 ? char.ToUpperInvariant(item.Kind[0]) + item.Kind[1..] : "Event"
    };

    public static string When(DateTime utc, DateTime nowLocal)
    {
        DateTime local = utc.Kind == DateTimeKind.Utc ? utc.ToLocalTime() : utc;
        if (local.Date == nowLocal.Date) return "Today " + local.ToString("HH:mm");
        if (local.Date == nowLocal.Date.AddDays(-1)) return "Yesterday " + local.ToString("HH:mm");
        return local.ToString("d MMM HH:mm");
    }

    public static IReadOnlyList<HistoryEvent> For(IEnumerable<HistoryEvent> all, string? key, string? id)
    {
        IEnumerable<HistoryEvent> list = all;
        if (!string.IsNullOrEmpty(key) || !string.IsNullOrEmpty(id))
            list = list.Where(e => (!string.IsNullOrEmpty(key) && e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) || (!string.IsNullOrEmpty(id) && e.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));
        return list.OrderByDescending(e => e.Time).ToList();
    }
}
