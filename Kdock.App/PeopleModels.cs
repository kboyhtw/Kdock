using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Kdock.App.Access;

namespace Kdock.App;

public enum Presence
{
    Offline,
    Online,
    InSession
}

public sealed class PersonRecord : INotifyPropertyChanged
{
    private bool _isFavorite;
    private AccessLevel _access;
    private Presence _presence;

    public string DeskId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string LastAddress { get; set; } = string.Empty;
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite == value)
                return;
            _isFavorite = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFavorite)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Star)));
        }
    }
    public AccessLevel Access
    {
        get => _access;
        set
        {
            if (_access == value)
                return;
            _access = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Access)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TrustLabel)));
        }
    }
    /// <summary>The device key (empty until the first connection).</summary>
    public string Key { get; set; } = string.Empty;
    public string OwnName { get; set; } = string.Empty;
    public Presence Presence
    {
        get => _presence;
        set
        {
            if (_presence == value)
                return;
            _presence = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Presence)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PresenceLabel)));
        }
    }
    public DateTime LastSeenUtc { get; set; }
    public string Star => IsFavorite ? "★" : "☆";
    public string TrustLabel => AccessWords.For(Access);
    /// <summary>The ID as title, with the name the device calls itself as small text (only when we saved no name).</summary>
    public string SmallText => HasAlias ? AppState.FormatDeskId(new string(DeskId.Where(char.IsDigit).ToArray())) : (!string.IsNullOrWhiteSpace(OwnName) ? "calls itself \"" + OwnName + "\"" : string.Empty);
    public bool HasAlias { get; set; }
    public string PresenceLabel => Presence switch
    {
        Presence.Online => "Online",
        Presence.InSession => "Connected",
        _ => "Offline"
    };
    public string Initials
    {
        get
        {
            string name = (DisplayName ?? string.Empty).Trim();
            string[] parts = name.Split([' ', '-', ':'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0].Length > 0 && parts[1].Length > 0)
                return string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[1][0]));
            if (name.Length >= 2)
                return name[..2].ToUpperInvariant();
            return name.Length == 1 ? name.ToUpperInvariant() : "?";
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>The People window's view of the shared contact store (favourites, recent, rename, access, remove).</summary>
public sealed class PeopleStore
{
    private readonly ContactStore _contacts;

    public PeopleStore(ContactStore contacts) => _contacts = contacts;

    public ContactStore Contacts => _contacts;

    public IReadOnlyCollection<string> Favorites => _contacts.All().Where(c => c.Favorite).Select(c => c.Id).ToList();

    /// <summary>Newest first.</summary>
    public IReadOnlyList<string> Recent => _contacts.All().OrderByDescending(c => c.LastSeen).Select(c => c.Id).ToList();

    public void SetFavorite(string deskId, bool value) => _contacts.SetFavoriteById(deskId, value);

    public void Remove(string deskId) => _contacts.RemoveById(deskId);

    public void SetName(string deskId, string name) => _contacts.SetNameById(deskId, name);

    public void SetAccess(string deskId, AccessLevel access) => _contacts.SetAccessById(deskId, access);

    public void AddRecent(string deskId) => _contacts.Ensure(deskId);
}

public sealed class PeopleViewModel
{
    public PeopleViewModel(AppState state, ContactStore contacts)
    {
        State = state;
        Store = new PeopleStore(contacts);
        People = new ObservableCollection<PersonRecord>();
    }

    public AppState State { get; }
    public string DisplayDeskId => State.DisplayDeskId;
    public PeopleStore Store { get; }
    public ObservableCollection<PersonRecord> People { get; }
    public IEnumerable<PersonRecord> Favorites => People.Where(person => person.IsFavorite);
    public IEnumerable<PersonRecord> OnNetwork => People.Where(person => person.LastSeenUtc != default);
    public IEnumerable<PersonRecord> Recent => People.Where(person => person.LastSeenUtc != default);

    public void Upsert(PersonRecord person)
    {
        PersonRecord? existing = People.FirstOrDefault(value => value.DeskId.Equals(person.DeskId, StringComparison.OrdinalIgnoreCase));
        if (existing == null)
        {
            People.Add(person);
            return;
        }

        existing.DisplayName = person.DisplayName;
        existing.LastAddress = person.LastAddress;
        if (existing.Presence != Presence.InSession)
            existing.Presence = person.Presence;
        existing.LastSeenUtc = person.LastSeenUtc;
        existing.IsFavorite = person.IsFavorite;
        existing.Access = person.Access;
        existing.Key = person.Key;
        existing.OwnName = person.OwnName;
        existing.HasAlias = person.HasAlias;
    }

    public void Remove(string deskId)
    {
        Store.Remove(deskId);
        PersonRecord? existing = People.FirstOrDefault(value => value.DeskId.Equals(deskId, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            People.Remove(existing);
    }
}
