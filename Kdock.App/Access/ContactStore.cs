using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Kdock.App.Access;

/// <summary>The devices we know (contacts.json) plus a short history. One shared instance, thread safe, atomic save.</summary>
public sealed class ContactStore
{
    public const int MaxOthers = 50;
    public const int MaxHistory = 200;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _path;
    private readonly IClock _clock;
    private List<Contact> _contacts = new();
    private List<HistoryEvent> _history = new();

    public ContactStore(string dataDirectory, IClock? clock = null)
    {
        _clock = clock ?? SystemClock.Instance;
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "contacts.json");
        if (File.Exists(_path))
            Load();
        else
            Migrate(dataDirectory);
    }

    public event Action? Changed;

    public IReadOnlyList<Contact> All()
    {
        lock (_gate)
            return _contacts.Select(Clone).OfType<Contact>().ToList();
    }

    public IReadOnlyList<HistoryEvent> History()
    {
        lock (_gate)
            return _history.ToList();
    }

    public Contact? FindByKey(string key)
    {
        if (string.IsNullOrEmpty(key))
            return null;
        lock (_gate)
            return Clone(_contacts.FirstOrDefault(c => c.Key.Equals(key, StringComparison.OrdinalIgnoreCase)));
    }

    public Contact? FindById(string id)
    {
        if (string.IsNullOrEmpty(id))
            return null;
        lock (_gate)
            return Clone(_contacts.FirstOrDefault(c => c.Id == id));
    }

    /// <summary>The access that applies to a device with this key. A contact without a key never gives automatic access.</summary>
    public AccessLevel AccessFor(string key)
    {
        if (string.IsNullOrEmpty(key))
            return AccessLevel.Ask;
        lock (_gate)
            return _contacts.FirstOrDefault(c => c.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Access ?? AccessLevel.Ask;
    }

    public bool IsBlockedId(string id)
    {
        lock (_gate)
            return _contacts.Any(c => c.Access == AccessLevel.Blocked && c.Id == id);
    }

    public enum KeyState { New, Same, Changed }

    /// <summary>Compares a verified peer with what we stored for that ID (an ID with another key is a changed key).</summary>
    public KeyState CheckKey(string id, string key, out Contact? known)
    {
        lock (_gate)
        {
            Contact? byKey = _contacts.FirstOrDefault(c => c.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (byKey != null)
            {
                known = Clone(byKey);
                return KeyState.Same;
            }
            Contact? byId = _contacts.FirstOrDefault(c => c.Id == id && c.Key.Length > 0);
            known = Clone(byId);
            return byId != null ? KeyState.Changed : KeyState.New;
        }
    }

    /// <summary>Records a device we just talked to. A known key keeps its access and takes the new ID. An ID-only contact from an old list gets the key.</summary>
    public Contact Touch(string id, string key, string ownName, string kind, string address)
    {
        Contact result;
        lock (_gate)
        {
            DateTime now = _clock.UtcNow;
            Contact? c = _contacts.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (c == null)
            {
                c = _contacts.FirstOrDefault(x => x.Key.Length == 0 && x.Id == id);
                if (c != null)
                {
                    c.Key = key;
                    // A key is new to this contact: whatever was set before (a typed ID) never carries over as Always or Full.
                    if (c.Access != AccessLevel.Blocked)
                        c.Access = AccessLevel.Ask;
                }
            }
            if (c == null)
            {
                c = new Contact { Id = id, Key = key, FirstSeen = now };
                _contacts.Add(c);
            }
            c.Id = id;
            c.OwnName = ownName ?? string.Empty;
            c.Kind = kind;
            if (!string.IsNullOrEmpty(address))
                c.LastAddress = address;
            c.LastSeen = now;
            TrimOthers();
            Save();
            result = Clone(c)!;
        }
        FireLater();
        return result;
    }

    /// <summary>Replaces the stored key after the user said yes to a changed key. Access falls back to ask.</summary>
    public Contact ReplaceKey(string id, string oldKey, string newKey, string ownName, string kind, string address)
    {
        lock (_gate)
        {
            _contacts.RemoveAll(c => c.Key.Equals(oldKey, StringComparison.OrdinalIgnoreCase) || (c.Id == id && c.Key.Length > 0 && !c.Key.Equals(newKey, StringComparison.OrdinalIgnoreCase)));
        }
        return Touch(id, newKey, ownName, kind, address);
    }

    public void SetAccess(string key, AccessLevel access)
    {
        Mutate(key, c => c.Access = Safe(c, access), access == AccessLevel.Blocked ? "blocked" : "access changed");
    }

    public void SetName(string key, string name)
    {
        Mutate(key, c => { c.Name = (name ?? string.Empty).Trim(); c.NameAsked = true; }, null);
    }

    public void SetFavorite(string key, bool value) => Mutate(key, c => c.Favorite = value, null);

    public void MarkNameAsked(string key) => Mutate(key, c => c.NameAsked = true, null);

    public bool Remove(string key)
    {
        lock (_gate)
        {
            Contact? c = _contacts.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (c == null)
                return false;
            AddHistoryLocked("removed", c);
            _contacts.Remove(c);
            Save();
        }
        FireLater();
        return true;
    }

    public void AddHistory(string kind, Contact? who, string id = "", string key = "")
    {
        lock (_gate)
        {
            _history.Add(new HistoryEvent
            {
                Time = _clock.UtcNow,
                Kind = kind,
                Id = who?.Id ?? id,
                Key = who?.Key ?? key,
                Name = who?.Shown ?? string.Empty
            });
            if (_history.Count > MaxHistory)
                _history.RemoveRange(0, _history.Count - MaxHistory);
            Save();
        }
        FireLater();
    }

    // ----- by ID: for people the user typed in or kept from the old lists, before any key is known -----

    /// <summary>Makes sure a contact with this ID exists (without a key if none is known yet).</summary>
    public Contact Ensure(string id)
    {
        lock (_gate)
        {
            Contact? c = _contacts.FirstOrDefault(x => x.Id == id);
            if (c == null)
            {
                c = new Contact { Id = id, FirstSeen = _clock.UtcNow, LastSeen = _clock.UtcNow };
                _contacts.Add(c);
                TrimOthers();
                Save();
            }
            return Clone(c)!;
        }
    }

    public void SetFavoriteById(string id, bool value) { Ensure(id); MutateById(id, c => c.Favorite = value, null); }

    public void SetNameById(string id, string name) { Ensure(id); MutateById(id, c => { c.Name = (name ?? string.Empty).Trim(); c.NameAsked = true; }, null); }

    public void SetAccessById(string id, AccessLevel access) { Ensure(id); MutateById(id, c => c.Access = Safe(c, access), access == AccessLevel.Blocked ? "blocked" : "access changed"); }

    public bool RemoveById(string id)
    {
        lock (_gate)
        {
            Contact? c = _contacts.FirstOrDefault(x => x.Id == id);
            if (c == null)
                return false;
            AddHistoryLocked("removed", c);
            _contacts.Remove(c);
            Save();
        }
        FireLater();
        return true;
    }

    /// <summary>Always and Full only exist for a contact with a key.</summary>
    private static AccessLevel Safe(Contact c, AccessLevel level) =>
        c.Key.Length == 0 && level is AccessLevel.Always or AccessLevel.Full ? AccessLevel.Ask : level;

    private void MutateById(string id, Action<Contact> change, string? history)
    {
        lock (_gate)
        {
            Contact? c = _contacts.FirstOrDefault(x => x.Id == id);
            if (c == null)
                return;
            change(c);
            if (history != null)
                AddHistoryLocked(history, c);
            Save();
        }
        FireLater();
    }

    private void Mutate(string key, Action<Contact> change, string? history)
    {
        lock (_gate)
        {
            Contact? c = _contacts.FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (c == null)
                return;
            change(c);
            if (history != null)
                AddHistoryLocked(history, c);
            Save();
        }
        FireLater();
    }

    private void AddHistoryLocked(string kind, Contact c)
    {
        _history.Add(new HistoryEvent { Time = _clock.UtcNow, Kind = kind, Id = c.Id, Key = c.Key, Name = c.Shown });
        if (_history.Count > MaxHistory)
            _history.RemoveRange(0, _history.Count - MaxHistory);
    }

    private void TrimOthers()
    {
        List<Contact> others = _contacts.Where(c => !c.IsKept).OrderByDescending(c => c.LastSeen).ToList();
        foreach (Contact extra in others.Skip(MaxOthers))
            _contacts.Remove(extra);
    }

    private void FireLater() => Changed?.Invoke();

    private static Contact? Clone(Contact? c) => c == null ? null : new Contact
    {
        Id = c.Id, Key = c.Key, Name = c.Name, OwnName = c.OwnName, Kind = c.Kind, Favorite = c.Favorite,
        Access = c.Access, LastAddress = c.LastAddress, FirstSeen = c.FirstSeen, LastSeen = c.LastSeen, NameAsked = c.NameAsked
    };

    private sealed class FileShape
    {
        public int Version { get; set; } = 1;
        public List<Contact> Contacts { get; set; } = new();
        public List<HistoryEvent> History { get; set; } = new();
    }

    private void Load()
    {
        try
        {
            FileShape? shape = JsonSerializer.Deserialize<FileShape>(File.ReadAllText(_path));
            _contacts = shape?.Contacts ?? new();
            foreach (Contact c in _contacts)
                if (c.Key.Length == 0 && c.Access is AccessLevel.Always or AccessLevel.Full)
                    c.Access = AccessLevel.Ask;
            _history = shape?.History ?? new();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A damaged file must not stop the app. Keep a copy for the user and start empty.
            try { File.Copy(_path, _path + ".damaged", true); } catch (IOException) { }
            _contacts = new();
            _history = new();
        }
    }

    private void Save()
    {
        string temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new FileShape { Contacts = _contacts, History = _history }, Json));
        File.Move(temp, _path, true);
    }

    /// <summary>Takes over favourites, recent and names. Trusted and control lists are not taken over and their files are deleted.</summary>
    private void Migrate(string dir)
    {
        DateTime now = _clock.UtcNow;
        Contact Get(string id)
        {
            Contact? c = _contacts.FirstOrDefault(x => x.Id == id);
            if (c == null)
            {
                c = new Contact { Id = id, FirstSeen = now, LastSeen = now };
                _contacts.Add(c);
            }
            return c;
        }
        static string Digits(string s) => new string((s ?? string.Empty).Where(char.IsDigit).ToArray());
        try
        {
            foreach (string raw in ReadList(Path.Combine(dir, "favorites.json")))
                if (Digits(raw).Length == 10) Get(Digits(raw)).Favorite = true;
            List<string> recent = ReadList(Path.Combine(dir, "recent.json"));
            for (int i = recent.Count - 1; i >= 0; i--)
                if (Digits(recent[i]).Length == 10) Get(Digits(recent[i])).LastSeen = now.AddMinutes(-(recent.Count - i));
            string names = Path.Combine(dir, "names.json");
            if (File.Exists(names))
            {
                Dictionary<string, string>? map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(names));
                foreach (KeyValuePair<string, string> pair in map ?? new())
                    if (Digits(pair.Key).Length == 10 && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        Contact c = Get(Digits(pair.Key));
                        c.Name = pair.Value.Trim();
                        c.NameAsked = true;
                    }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        foreach (Contact c in _contacts)
            c.Access = AccessLevel.Ask;
        try
        {
            Save();
            foreach (string old in new[] { "trusted.json", "control.json" })
            {
                string p = Path.Combine(dir, old);
                if (File.Exists(p)) File.Delete(p);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static List<string> ReadList(string path)
    {
        if (!File.Exists(path))
            return new();
        return JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)) ?? new();
    }
}
