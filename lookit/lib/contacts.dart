import 'dart:convert';

import 'package:flutter/foundation.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'access_gate.dart';

enum AccessLevel { ask, always, full, blocked }

/// Which part of the phone this device may reach. Held on the phone, per device.
enum FileScope { lookit, storage }

enum HistoryKind { connected, disconnected, denied, missed, removed, access, blocked }

class HistoryEvent {
  HistoryEvent(this.time, this.fingerprint, this.name, this.kind, [this.note = '']);
  final DateTime time;
  final String fingerprint;
  final String name;
  final HistoryKind kind;
  final String note;

  Map<String, Object?> toJson() => {
        't': time.millisecondsSinceEpoch,
        'f': fingerprint,
        'n': name,
        'k': kind.name,
        'o': note,
      };

  static HistoryEvent? fromJson(Object? raw) {
    if (raw is! Map) return null;
    final kind = HistoryKind.values.where((k) => k.name == raw['k']).firstOrNull;
    if (kind == null) return null;
    return HistoryEvent(
      DateTime.fromMillisecondsSinceEpoch((raw['t'] as num?)?.toInt() ?? 0),
      '${raw['f'] ?? ''}',
      '${raw['n'] ?? ''}',
      kind,
      '${raw['o'] ?? ''}',
    );
  }
}

class Contact {
  Contact({
    required this.id,
    this.key = '',
    this.name = '',
    this.ownName = '',
    this.kind = 0,
    this.favorite = false,
    this.access = AccessLevel.ask,
    this.scope = FileScope.lookit,
    this.lastAddress = '',
    DateTime? firstSeen,
    DateTime? lastSeen,
    this.nameAsked = false,
  })  : firstSeen = firstSeen ?? DateTime.now(),
        lastSeen = lastSeen ?? DateTime.now();

  String id;

  /// 65 byte public key as lower case hex. Empty for a name taken over from the old lists:
  /// it is filled in by the first verified connection and never grants anything.
  String key;
  String name;
  String ownName;
  int kind;
  bool favorite;
  AccessLevel access;
  FileScope scope;
  String lastAddress;
  DateTime firstSeen;
  DateTime lastSeen;

  /// The "Save a name" question was shown once.
  bool nameAsked;

  bool get hasKey => key.isNotEmpty;

  /// The id used inside the store: the key when we have it, otherwise the desk ID.
  String get fingerprintKey => key.isNotEmpty ? key : 'id:$id';

  bool get named => name.isNotEmpty;

  /// Alias, otherwise the ID. A name the device gives itself is only small text.
  String get title => name.isNotEmpty ? name : formatId(id);

  String get subtitle {
    if (named) return formatId(id);
    if (ownName.isNotEmpty) return 'calls itself "$ownName"';
    return '';
  }

  Map<String, Object?> toJson() => {
        'id': id,
        'key': key,
        'name': name,
        'ownName': ownName,
        'kind': kind,
        'favorite': favorite,
        'access': access.name,
        'scope': scope.name,
        'lastAddress': lastAddress,
        'firstSeen': firstSeen.millisecondsSinceEpoch,
        'lastSeen': lastSeen.millisecondsSinceEpoch,
        'nameAsked': nameAsked,
      };

  static Contact? fromJson(Object? raw) {
    if (raw is! Map) return null;
    final id = '${raw['id'] ?? ''}';
    if (!RegExp(r'^\d{10}$').hasMatch(id)) return null;
    AccessLevel level(Object? v) => AccessLevel.values.where((e) => e.name == v).firstOrNull ?? AccessLevel.ask;
    FileScope scope(Object? v) => FileScope.values.where((e) => e.name == v).firstOrNull ?? FileScope.lookit;
    DateTime when(Object? v) => DateTime.fromMillisecondsSinceEpoch((v as num?)?.toInt() ?? 0);
    final noKey = '${raw['key'] ?? ''}'.isEmpty;
    return Contact(
      id: id,
      key: '${raw['key'] ?? ''}',
      name: '${raw['name'] ?? ''}',
      ownName: '${raw['ownName'] ?? ''}',
      kind: (raw['kind'] as num?)?.toInt() ?? 0,
      favorite: raw['favorite'] == true,
      access: noKey && (level(raw['access']) == AccessLevel.always || level(raw['access']) == AccessLevel.full)
          ? AccessLevel.ask
          : level(raw['access']),
      scope: noKey ? FileScope.lookit : scope(raw['scope']),
      lastAddress: '${raw['lastAddress'] ?? ''}',
      firstSeen: when(raw['firstSeen']),
      lastSeen: when(raw['lastSeen']),
      nameAsked: raw['nameAsked'] == true,
    );
  }
}

String formatId(String id) {
  if (RegExp(r'^\d{10}$').hasMatch(id)) return '${id.substring(0, 3)} ${id.substring(3, 6)} ${id.substring(6)}';
  return id;
}

/// How a device that proved its key compares with what we hold.
enum KeyMatch {
  /// Nothing known about this key or ID.
  newDevice,

  /// This key is stored and so is this ID.
  same,

  /// This key is stored under another ID: the device got a new ID. Same contact.
  idChanged,

  /// This ID is stored with another key. Never automatic.
  keyChanged,
}

class Lookup {
  Lookup(this.match, this.contact);
  final KeyMatch match;
  final Contact? contact;
}

const int maxHistory = 200;
const int maxOthers = 50;

/// All contacts. Local only: never sent anywhere.
class ContactBook extends ChangeNotifier {
  ContactBook(this._prefs, {DateTime Function()? now}) : _now = now ?? DateTime.now {
    _load();
  }

  static const String prefsKey = 'lookit.contacts';
  static const String historyKey = 'lookit.history';

  final SharedPreferences _prefs;
  final DateTime Function() _now;
  final List<Contact> _all = [];
  final List<HistoryEvent> _history = [];

  List<Contact> get all => List.unmodifiable(_all);
  List<HistoryEvent> get history => List.unmodifiable(_history);

  void _load() {
    final raw = _prefs.getString(prefsKey);
    if (raw != null) {
      try {
        for (final item in jsonDecode(raw) as List) {
          final c = Contact.fromJson(item);
          if (c != null) _all.add(c);
        }
      } catch (_) {}
    } else {
      _migrate();
    }
    final h = _prefs.getString(historyKey);
    if (h != null) {
      try {
        for (final item in jsonDecode(h) as List) {
          final e = HistoryEvent.fromJson(item);
          if (e != null) _history.add(e);
        }
      } catch (_) {}
    }
  }

  /// Old lists: favourites and recents (and names given) are taken over. The old trusted and
  /// control lists are deleted and grant nothing.
  void _migrate() {
    final seen = <String>{};
    void take(String entry, {bool favorite = false, String name = ''}) {
      final digits = entry.replaceAll(RegExp(r'\D'), '');
      if (!RegExp(r'^\d{10}$').hasMatch(digits) || !seen.add(digits)) return;
      _all.add(Contact(id: digits, name: name, favorite: favorite, lastAddress: digits, nameAsked: name.isNotEmpty));
    }

    for (final entry in _prefs.getStringList('lookit.favorites') ?? const <String>[]) {
      final parts = entry.split('\t');
      take(parts.first, favorite: true, name: parts.length > 1 ? parts[1] : '');
    }
    for (final entry in _prefs.getStringList('lookit.recent') ?? const <String>[]) {
      final parts = entry.split('\t');
      take(parts.first, name: parts.length > 1 ? parts[1] : '');
    }
    _prefs.remove('lookit.trusted');
    _prefs.remove('lookit.control');
    _save();
  }

  void _save() {
    _prefs.setString(prefsKey, jsonEncode(_all.map((c) => c.toJson()).toList()));
  }

  void _saveHistory() {
    _prefs.setString(historyKey, jsonEncode(_history.map((e) => e.toJson()).toList()));
  }

  Contact? byKey(String key) {
    if (key.isEmpty) return null;
    for (final c in _all) {
      if (c.key == key) return c;
    }
    return null;
  }

  Contact? byId(String id) {
    for (final c in _all) {
      if (c.id == id) return c;
    }
    return null;
  }

  /// The device most recently seen at [address] (a local address such as 192.168.1.20:23400), or null.
  Contact? byLastAddress(String address) {
    final want = address.trim().toLowerCase();
    if (want.isEmpty) return null;
    Contact? best;
    for (final c in _all) {
      if (c.lastAddress.trim().toLowerCase() != want) continue;
      if (best == null || c.lastSeen.isAfter(best.lastSeen)) best = c;
    }
    return best;
  }

  /// Compares what a device proved with what we hold. Never changes anything.
  Lookup lookup(String id, String keyHex) {
    final byK = byKey(keyHex);
    if (byK != null) return Lookup(byK.id == id ? KeyMatch.same : KeyMatch.idChanged, byK);
    final byI = byId(id);
    if (byI != null) {
      if (!byI.hasKey) return Lookup(KeyMatch.same, byI); // an old name: takes the first key
      return Lookup(KeyMatch.keyChanged, byI);
    }
    return Lookup(KeyMatch.newDevice, null);
  }

  /// A link was allowed with this device: store or update it. Only for a verified key.
  /// A changed key is stored only when [acceptNewKey] is true (the user said yes).
  Contact record({
    required String id,
    required String keyHex,
    required String ownName,
    required int kind,
    String address = '',
    bool acceptNewKey = false,
  }) {
    final result = lookup(id, keyHex);
    Contact c;
    switch (result.match) {
      case KeyMatch.newDevice:
        c = Contact(id: id, key: keyHex, ownName: ownName, kind: kind, lastAddress: address, firstSeen: _now(), lastSeen: _now());
        _all.add(c);
      case KeyMatch.same:
        c = result.contact!;
        if (!c.hasKey && c.access != AccessLevel.blocked) {
          // a name from before keys: the first key never inherits trust
          c.access = AccessLevel.ask;
          c.scope = FileScope.lookit;
        }
        c.key = keyHex;
      case KeyMatch.idChanged:
        c = result.contact!;
        c.id = id;
      case KeyMatch.keyChanged:
        c = result.contact!;
        if (acceptNewKey) {
          c.key = keyHex;
          c.access = AccessLevel.ask;
          c.scope = FileScope.lookit;
        }
    }
    if (ownName.isNotEmpty) c.ownName = ownName;
    if (kind != 0) c.kind = kind;
    if (address.isNotEmpty) c.lastAddress = address;
    c.lastSeen = _now();
    _trim();
    _save();
    notifyListeners();
    return c;
  }

  /// Others (not named, not starred, no access) are capped at [maxOthers]; the oldest drop.
  void _trim() {
    final others = _all.where((c) => !_keeps(c)).toList()..sort((a, b) => a.lastSeen.compareTo(b.lastSeen));
    while (others.length > maxOthers) {
      _all.remove(others.removeAt(0));
    }
  }

  bool _keeps(Contact c) => c.named || c.favorite || c.access == AccessLevel.always || c.access == AccessLevel.full || c.access == AccessLevel.blocked;

  void rename(Contact c, String name) {
    c.name = name.trim();
    c.nameAsked = true;
    _save();
    notifyListeners();
  }

  void markNameAsked(Contact c) {
    c.nameAsked = true;
    _save();
    notifyListeners();
  }

  void setFavorite(Contact c, bool value) {
    c.favorite = value;
    _save();
    notifyListeners();
  }

  void setAccess(Contact c, AccessLevel level) {
    if (c.access == level) return;
    // always and full only ever belong to a verified key
    if (!c.hasKey && (level == AccessLevel.always || level == AccessLevel.full)) return;
    c.access = level;
    // whole storage is never kept past full control or always: default stays the Lookit folder
    _save();
    event(c, level == AccessLevel.blocked ? HistoryKind.blocked : HistoryKind.access, level.name);
    notifyListeners();
  }

  void setScope(Contact c, FileScope scope) {
    c.scope = scope;
    _save();
    notifyListeners();
  }

  /// Removes the contact with its key, access and scope.
  void remove(Contact c) {
    event(c, HistoryKind.removed);
    _all.remove(c);
    _save();
    notifyListeners();
  }

  void event(Contact? c, HistoryKind kind, [String note = '', String? name, String? fingerprint]) {
    _history.add(HistoryEvent(_now(), fingerprint ?? c?.fingerprintKey ?? '', name ?? c?.title ?? '', kind, note));
    while (_history.length > maxHistory) {
      _history.removeAt(0);
    }
    _saveHistory();
  }

  List<HistoryEvent> historyOf(Contact c) =>
      _history.where((e) => e.fingerprint == c.fingerprintKey).toList().reversed.toList();

  /// Order: connected, favourites, named, then others by last seen. [connected] is a set of keys.
  List<Contact> sorted({Set<String> connected = const {}, String search = ''}) {
    final needle = search.trim().toLowerCase().replaceAll(' ', '');
    bool matches(Contact c) {
      if (needle.isEmpty) return true;
      return c.name.toLowerCase().replaceAll(' ', '').contains(needle) ||
          c.ownName.toLowerCase().replaceAll(' ', '').contains(needle) ||
          c.id.contains(needle);
    }

    int rank(Contact c) {
      if (connected.contains(c.fingerprintKey)) return 0;
      if (c.favorite) return 1;
      if (c.named) return 2;
      return 3;
    }

    final list = _all.where(matches).toList();
    list.sort((a, b) {
      final r = rank(a).compareTo(rank(b));
      if (r != 0) return r;
      if (rank(a) == 1 || rank(a) == 2) {
        final n = a.title.toLowerCase().compareTo(b.title.toLowerCase());
        if (n != 0) return n;
      }
      return b.lastSeen.compareTo(a.lastSeen);
    });
    return list;
  }
}

/// A grant for the rest of a session: kept after the link drops for [graceAfterDrop].
class SessionGrant {
  SessionGrant(this.level, this.rights, this.scope);
  final String level; // once | always | full
  Rights rights;
  FileScope scope;
  DateTime? lapsedAt;
}

const Duration graceAfterDrop = Duration(minutes: 10);
const Duration muteTime = Duration(minutes: 5);
const Duration questionTime = Duration(seconds: 60);
const int maxOpenQuestions = 3;

/// In-memory only: session grants, mutes. Gone when the app exits.
class AccessState {
  AccessState({DateTime Function()? now}) : _now = now ?? DateTime.now;
  final DateTime Function() _now;
  final Map<String, SessionGrant> _grants = {};
  final Map<String, DateTime> _muted = {};

  SessionGrant? grantFor(String key) {
    final g = _grants[key];
    if (g == null) return null;
    final lapsed = g.lapsedAt;
    if (lapsed != null && _now().difference(lapsed) > graceAfterDrop) {
      _grants.remove(key);
      return null;
    }
    return g;
  }

  void allow(String key, String level, Rights rights, FileScope scope) {
    final g = _grants[key] ?? SessionGrant(level, rights, scope);
    g.rights = rights;
    g.scope = scope;
    g.lapsedAt = null;
    _grants[key] = g;
  }

  void updateRights(String key, Rights rights, {FileScope? scope}) {
    final g = _grants[key];
    if (g == null) return;
    g.rights = rights;
    if (scope != null) g.scope = scope;
  }

  void linkDropped(String key) => _grants[key]?.lapsedAt = _now();

  /// Disconnect, Remove, or a changed key.
  void revoke(String key) => _grants.remove(key);

  void clear() {
    _grants.clear();
    _muted.clear();
  }

  void mute(String key, String id) {
    final until = _now().add(muteTime);
    _muted['k:$key'] = until;
    _muted['i:$id'] = until;
  }

  bool isMuted(String key, String id) {
    bool live(String k) {
      final until = _muted[k];
      if (until == null) return false;
      if (_now().isAfter(until)) {
        _muted.remove(k);
        return false;
      }
      return true;
    }

    return live('k:$key') || live('i:$id');
  }
}

enum IncomingKind { allowNow, ask, deny }

class IncomingVerdict {
  const IncomingVerdict(this.kind, {this.level = 'once', this.reason = '', this.warnKeyChanged = false});
  final IncomingKind kind;

  /// For allowNow: once | always | full.
  final String level;

  /// For deny: denied | busy | muted.
  final String reason;
  final bool warnKeyChanged;
}

/// The receiver's decision for a call that passed the handshake. Pure.
IncomingVerdict decideIncoming({
  required Lookup lookup,
  required String keyHex,
  required String id,
  required AccessState state,
  required bool ownKey,
  required int openQuestions,
  required bool questionOpenForDevice,
}) {
  if (ownKey) return const IncomingVerdict(IncomingKind.allowNow, level: 'once');
  final c = lookup.contact;
  if (lookup.match == KeyMatch.keyChanged) {
    if (c != null && c.access == AccessLevel.blocked) return const IncomingVerdict(IncomingKind.deny, reason: 'denied');
    if (state.isMuted(keyHex, id)) return const IncomingVerdict(IncomingKind.deny, reason: 'muted');
    if (questionOpenForDevice || openQuestions >= maxOpenQuestions) {
      return const IncomingVerdict(IncomingKind.deny, reason: 'busy');
    }
    return const IncomingVerdict(IncomingKind.ask, warnKeyChanged: true);
  }
  if (c != null && c.access == AccessLevel.blocked) return const IncomingVerdict(IncomingKind.deny, reason: 'denied');
  if (state.isMuted(keyHex, id)) return const IncomingVerdict(IncomingKind.deny, reason: 'muted');
  if (c != null && c.hasKey && c.key == keyHex) {
    if (c.access == AccessLevel.always) return const IncomingVerdict(IncomingKind.allowNow, level: 'always');
    if (c.access == AccessLevel.full) return const IncomingVerdict(IncomingKind.allowNow, level: 'full');
  }
  final grant = state.grantFor(keyHex);
  if (grant != null) return const IncomingVerdict(IncomingKind.allowNow, level: 'once');
  if (questionOpenForDevice || openQuestions >= maxOpenQuestions) {
    return const IncomingVerdict(IncomingKind.deny, reason: 'busy');
  }
  return const IncomingVerdict(IncomingKind.ask);
}
