import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';

import 'package:flutter/foundation.dart';
import 'package:path/path.dart' as p;
import 'package:path_provider/path_provider.dart';
import 'package:shared_preferences/shared_preferences.dart';
import 'package:web_socket_channel/io.dart';
import 'package:web_socket_channel/web_socket_channel.dart';

import 'contacts.dart';
import 'desk_session.dart';
import 'incoming.dart';
import 'keep_alive.dart';
import 'pipes.dart';
import 'secure/backend.dart';
import 'secure/crypto_backend.dart';
import 'server_auth.dart';
import 'storage_access.dart';
import 'transfer.dart';

const String lookitServer = 'kdockserver.runasp.net';

/// A call the server could not place. [message] is plain English for the user.
class CallFailed implements Exception {
  const CallFailed(this.message, {this.offline = false});
  final String message;
  final bool offline;
  @override
  String toString() => message;
}

/// This phone: its desk ID, the link to the server, and every open [DeskSession].
class DeskHub extends ChangeNotifier {
  DeskHub(
    this.prefs,
    this.deskId, {
    this.root,
    PipeFactory? pipes,
    this.timings = const Timings(),
    CryptoBackend? backend,
    StorageAccess? storage,
    ContactBook? contacts,
    AccessState? access,
  })  : pipes = pipes ?? defaultPipe,
        backend = backend ?? defaultBackend(),
        storage = storage ?? defaultStorage(),
        contacts = contacts ?? ContactBook(prefs),
        access = access ?? AccessState();

  final SharedPreferences prefs;
  String deskId;
  final PipeFactory pipes;
  final Timings timings;
  final CryptoBackend backend;
  final StorageAccess storage;
  final ContactBook contacts;
  final AccessState access;
  Directory? root;

  String server = lookitServer;
  String name = 'Android';
  bool online = false;

  /// Set when the server said the ID was taken and a new one was made. Shown once.
  bool idChanged = false;

  void dismissIdChanged() {
    idChanged = false;
    notifyListeners();
  }

  /// Shown on the connect page: why the last first connection failed.
  String message = '';

  final List<DeskSession> sessions = [];
  DeskSession? active;
  bool background = false;

  /// Questions waiting for the user ("Someone wants to connect").
  final List<IncomingQuestion> questions = [];

  /// Called when a question opens: the app shows a notification if it is in the background.
  void Function(IncomingQuestion question)? onQuestion;

  /// Desk IDs the server says are online right now.
  Set<String> onlineIds = {};

  WebSocketChannel? _events;
  StreamSubscription<dynamic>? _eventsSub;
  Timer? _eventsRetry;

  /// Asks the server every 30 s which saved devices are online, while this phone is online and in front.
  Timer? _onlineTimer;
  bool _eventsStopped = true;
  Timer? _keepTimer;
  bool _keepDirty = false;
  bool _disposed = false;
  bool _eventsBusy = false;
  Timer? _keepExpiry;
  final Map<String, DateTime> _closedByUser = {};

  /// Login refusals in a row (id_taken, bad_auth, limited): each one waits longer.
  int authFailures = 0;
  final Map<String, Completer<Map<String, dynamic>>> _replies = {};
  int _refs = 0;

  static Future<DeskHub> open() async {
    final prefs = await SharedPreferences.getInstance();
    var id = prefs.getString('lookit.deskId') ?? '';
    if (!RegExp(r'^\d{10}$').hasMatch(id)) {
      id = newDeskId();
      await prefs.setString('lookit.deskId', id);
    }
    final hub = DeskHub(prefs, id);
    hub.server = prefs.getString('lookit.server') ?? lookitServer;
    hub.name = prefs.getString('lookit.name') ?? 'Android';
    hub.root = await _sandbox();
    await hub.cleanOrphans();
    KeepAlive.listen(onCancel: hub.cancelTransfer, onTimeout: hub._keepTimedOut);
    hub.start();
    return hub;
  }

  static String newDeskId() {
    final random = Random.secure();
    final buffer = StringBuffer(1 + random.nextInt(9));
    for (var i = 0; i < 9; i++) {
      buffer.write(random.nextInt(10));
    }
    return buffer.toString();
  }

  static Future<Directory> _sandbox() async {
    final docs = await getApplicationDocumentsDirectory();
    final dir = Directory(p.join(docs.path, 'Lookit'));
    await dir.create(recursive: true);
    return dir;
  }

  /// Part files this app recorded are removed when no copy owns them any more. Nothing else is touched.
  Future<void> cleanOrphans() async {
    final recorded = prefs.getStringList(partRecordKey) ?? const <String>[];
    for (final path in recorded) {
      if (!path.endsWith('.lookitpart')) continue;
      try {
        final f = File(path);
        if (f.existsSync()) await f.delete();
      } catch (_) {}
    }
    await prefs.setStringList(partRecordKey, <String>[]);
  }

  static const String partRecordKey = 'lookit.parts';

  /// Remember a part file so cleanup after a crash touches only files this app made.
  void recordPart(String path) {
    final list = (prefs.getStringList(partRecordKey) ?? <String>[]).toList();
    if (!list.contains(path)) {
      list.add(path);
      unawaited(prefs.setStringList(partRecordKey, list));
    }
  }

  void forgetPart(String path) {
    final list = (prefs.getStringList(partRecordKey) ?? <String>[]).toList();
    if (list.remove(path)) unawaited(prefs.setStringList(partRecordKey, list));
  }

  /// The folder the user last chose to save copies into.
  String get saveFolder => prefs.getString('lookit.saveFolder') ?? '';

  Future<void> rememberSaveFolder(String path) => prefs.setString('lookit.saveFolder', path);

  Future<Directory> ensureRoot() async {
    root ??= await _sandbox();
    return root!;
  }

  String get groupedId => formatId(deskId);

  String get status => online ? 'Online' : 'Offline';

  /// Tests and debug runs never talk to the live server: they need a test server set in the settings.
  bool get liveServerBlocked =>
      (kDebugMode || Platform.environment.containsKey('FLUTTER_TEST')) && server.toLowerCase().contains('runasp.net');

  /// Loads the open links, then starts the events link.
  void start({bool events = true}) {
    _restoreOpen();
    if (events && !liveServerBlocked) {
      _eventsStopped = false;
      unawaited(_eventsLoop());
    }
  }

  void _restoreOpen() {
    final saved = prefs.getStringList('lookit.open');
    for (final entry in saved ?? const <String>[]) {
      final parts = entry.split('\t');
      final address = parts[0];
      if (address.isEmpty || sessions.any((s) => s.address == address)) continue;
      final s = DeskSession(this, address);
      s.opened = true;
      s.state = LinkState.reconnecting;
      s.status = 'Reconnecting…';
      s.folder = parts.length > 1 ? parts[1] : '';
      s.filesOpen = parts.length > 2 && parts[2] == '1';
      s.addListener(_onSessionChanged);
      sessions.add(s);
    }
    if (sessions.isNotEmpty) {
      active = sessions.first;
      active!.setVisible(!background);
      for (final s in sessions) {
        s.retryNow();
      }
    }
  }

  void _saveOpen() {
    final list = <String>[];
    for (final s in sessions) {
      if (s.opened && !s.userStopped) list.add('${s.address}\t${s.folder}\t${s.filesOpen ? 1 : 0}');
    }
    unawaited(prefs.setStringList('lookit.open', list));
  }

  void _onSessionChanged() {
    _keepDirty = true;
    _scheduleKeep();
  }

  // ----------------------------------------------------------------- sessions

  /// The user typed an address or desk ID, or tapped a device. An open device is only switched to.
  Future<DeskSession?> connect(String input, {bool allowNewKey = false}) async {
    final raw = input.trim();
    if (raw.isEmpty) return null;
    message = '';
    final key = _normalize(raw);
    if (key == null) {
      message = 'Enter a 10-digit Lookit ID, or an address such as 192.168.1.20.';
      notifyListeners();
      return null;
    }
    if (key == deskId) {
      message = 'That is this phone. Enter the ID of the other device.';
      notifyListeners();
      return null;
    }
    _closedByUser.remove(_ringKey(key));
    final found = sessionFor(key);
    if (found != null) {
      setActive(found);
      if (found.userStopped || found.state == LinkState.disconnected) found.reconnect();
      return found;
    }
    final s = DeskSession(this, key);
    s.addListener(_onSessionChanged);
    sessions.add(s);
    setActive(s);
    notifyListeners();
    await s.connectNow();
    return s;
  }

  String? _normalize(String raw) {
    if (raw.contains(':') || raw.contains('.') || raw.toLowerCase() == 'localhost') return raw;
    final digits = raw.replaceAll(RegExp(r'\D'), '');
    return digits.length == 10 ? digits : null;
  }

  DeskSession? sessionFor(String key) {
    for (final s in sessions) {
      if (s.address == key || (s.peerId.isNotEmpty && s.peerId == key)) return s;
    }
    return null;
  }

  /// Sessions are matched by the verified key, never by a claimed ID.
  DeskSession? sessionForKey(String keyHex) {
    if (keyHex.isEmpty) return null;
    for (final s in sessions) {
      if (s.peerKey == keyHex) return s;
    }
    return null;
  }

  /// Which session should own a link whose peer proved [keyHex].
  DeskSession claim(DeskSession asker, String keyHex) {
    for (final s in sessions) {
      if (s != asker && s.peerKey == keyHex && s.opened) return s;
    }
    return asker;
  }

  /// A fresh session for an incoming call.
  DeskSession createSession(String address) {
    final s = DeskSession(this, address);
    s.addListener(_onSessionChanged);
    sessions.add(s);
    final current = active;
    if (current == null || !current.connected) setActive(s);
    notifyListeners();
    return s;
  }

  void drop(DeskSession session) {
    session.removeListener(_onSessionChanged);
    sessions.remove(session);
    if (active == session) {
      active = null;
    }
    _saveOpen();
    notifyListeners();
  }

  void remove(DeskSession session) {
    drop(session);
    if (active == null) {
      final next = sessions.where((s) => s.opened).toList();
      if (next.isNotEmpty) setActive(next.first);
    }
    _syncKeep();
  }

  void failedFirst(DeskSession session, String why) {
    message = why;
    drop(session);
    notifyListeners();
  }

  void setActive(DeskSession? session) {
    active = session;
    for (final s in sessions) {
      s.setVisible(s == session && !background);
    }
    notifyListeners();
  }

  void linked(DeskSession session) {
    for (final k in {session.address, session.peerId, session.peerKey}) {
      if (k.isNotEmpty) _closedByUser.remove(_ringKey(k));
    }
    _saveOpen();
    changed(session);
  }

  void changed(DeskSession session) {
    _keepDirty = true;
    _scheduleKeep();
    _saveOpen();
    notifyListeners();
  }

  DeskSession? get pendingPermit {
    for (final s in sessions) {
      if (s.permit != null) return s;
    }
    return null;
  }

  int get unreadTotal => sessions.fold(0, (sum, s) => sum + (s == active ? 0 : s.unread));

  void cancelTransfer(String id) {
    for (final s in sessions) {
      if (s.transferById(id) != null) {
        s.cancelTransfer(id);
        return;
      }
    }
  }

  // ------------------------------------------------------------ contacts / cut off

  /// Disconnect: close, stop redialling, forget the grant. The contact stays.
  Future<void> disconnect(DeskSession s) async {
    if (s.peerKey.isNotEmpty) access.revoke(s.peerKey);
    await s.stop();
    noteClosedByUser(s);
    remove(s);
  }

  /// Remove: cut the link at once and delete the contact, its key, access, scope and grants.
  Future<void> removeContact(Contact c) async {
    access.revoke(c.key);
    for (final s in sessions.toList()) {
      if (s.peerKey == c.key || (c.key.isEmpty && s.peerId == c.id)) {
        await s.stop();
        noteClosedByUser(s);
        remove(s);
      }
    }
    contacts.remove(c);
    notifyListeners();
  }

  /// Block: cut at once; the device is refused until unblocked.
  Future<void> blockContact(Contact c) async {
    contacts.setAccess(c, AccessLevel.blocked);
    access.revoke(c.key);
    for (final s in sessions.toList()) {
      if (s.peerKey == c.key) {
        await s.stop();
        remove(s);
      }
    }
    notifyListeners();
  }

  /// The access or scope of a contact changed: live links follow at once.
  void contactChanged(Contact c) {
    for (final s in sessions) {
      if (s.peerKey.isNotEmpty && s.peerKey == c.key) s.contactChanged(c);
    }
    notifyListeners();
  }

  /// Phone storage was switched off or the permission went: every link falls back to the Lookit folder.
  void permissionLost() {
    for (final s in sessions) {
      s.checkStoragePermission();
    }
  }

  // ----------------------------------------------------------------- questions

  int get openQuestions => questions.length;

  bool questionOpenFor(String keyHex, String id) =>
      questions.any((q) => q.peer.keyHex == keyHex || q.id == id);

  void addQuestion(IncomingQuestion q) {
    questions.add(q);
    notifyListeners();
    onQuestion?.call(q);
  }

  void closeQuestion(IncomingQuestion q) {
    if (questions.remove(q)) notifyListeners();
  }

  // ----------------------------------------------------------------- lifecycle

  void noteBackground() {
    background = true;
    for (final s in sessions) {
      s.setVisible(false);
    }
  }

  /// The app came back: try every link that is down right now.
  void noteForeground() {
    background = false;
    for (final s in sessions) {
      s.setVisible(s == active);
      s.retryNow();
    }
    permissionLost();
    if (!online) {
      _eventsRetry?.cancel();
      unawaited(_eventsLoop());
    }
    _syncKeep();
  }

  /// The user pressed Disconnect. The PC redials on its own: rings from it are ignored for a while.
  void noteClosedByUser(DeskSession s) {
    final now = DateTime.now();
    for (final key in {s.address, s.peerId, s.peerKey}) {
      if (key.isNotEmpty) _closedByUser[_ringKey(key)] = now;
    }
  }

  /// True while rings from this device are ignored.
  bool ringIgnored(String idOrKey) {
    final key = _ringKey(idOrKey);
    final closed = _closedByUser[key];
    if (closed == null) return false;
    if (DateTime.now().difference(closed) < timings.ringIgnore) return true;
    _closedByUser.remove(key);
    return false;
  }

  String _ringKey(String value) {
    final digits = value.replaceAll(RegExp(r'\D'), '');
    return digits.length == 10 ? digits : value;
  }

  // ------------------------------------------------------------------- events

  Future<void> _eventsLoop() async {
    // never two loops at once: the app coming forward while one is still connecting
    if (_eventsStopped || _disposed || _eventsBusy) return;
    if (liveServerBlocked) return;
    _eventsBusy = true;
    WebSocketChannel? channel;
    try {
      unawaited(_eventsSub?.cancel());
      _eventsSub = null;
      unawaited(_events?.sink.close().catchError((Object _) {}));
      online = false;
      channel = IOWebSocketChannel.connect(wsUri('/api/events'), pingInterval: const Duration(seconds: 15));
      _events = channel;
      await channel.ready.timeout(const Duration(seconds: 15));
      final mine = channel;
      _eventsSub = channel.stream.listen((event) {
        _onEvent(mine, event);
      }, onDone: () {
        if (identical(_events, mine)) _scheduleEvents();
      }, onError: (Object _) {
        if (identical(_events, mine)) _scheduleEvents();
      });
    } catch (_) {
      // a channel that never became ready must not stay open
      if (channel != null) unawaited(channel.sink.close().catchError((Object _) {}));
      if (identical(_events, channel)) _events = null;
      online = false;
      notifyListeners();
      _scheduleEvents();
    } finally {
      _eventsBusy = false;
    }
  }

  Duration _backoff() => timings.eventsRetry * (1 << (authFailures > 6 ? 6 : authFailures));

  void _scheduleEvents() {
    online = false;
    for (final r in _replies.values) {
      if (!r.isCompleted) r.complete({'error': 'offline'});
    }
    _replies.clear();
    notifyListeners();
    _eventsRetry?.cancel();
    if (_eventsStopped) return;
    unawaited(_eventsSub?.cancel());
    _eventsSub = null;
    _eventsRetry = Timer(_backoff(), () {
      unawaited(_eventsLoop());
    });
  }

  Future<void> _answerChallenge(WebSocketChannel channel, Uint8List nonce) async {
    try {
      final text = await createAuth(backend, nonce, deskId, hostOfServer(server));
      if (identical(_events, channel)) channel.sink.add(text);
    } catch (_) {
      _scheduleEvents();
    }
  }

  void _onEvent(WebSocketChannel channel, Object? event) {
    if (!identical(_events, channel)) return;
    if (event is! String && event is! List<int>) return;
    final text = event is String ? event : utf8.decode(event as List<int>, allowMalformed: true);
    try {
      final json = jsonDecode(text);
      if (json is! Map) return;
      final type = json['type']?.toString() ?? '';
      if (type == 'challenge') {
        final nonce = parseChallenge(text);
        if (nonce == null) {
          _scheduleEvents();
          return;
        }
        unawaited(_answerChallenge(channel, nonce));
      } else if (type == 'ready') {
        online = true;
        authFailures = 0;
        notifyListeners();
        for (final s in sessions) {
          s.retryNow();
        }
        unawaited(refreshOnline());
        _onlineTimer?.cancel();
        _onlineTimer = Timer.periodic(const Duration(seconds: 30), (_) {
          if (online && !background && !_disposed) unawaited(refreshOnline());
        });
      } else if (type == 'error') {
        final error = json['error']?.toString() ?? '';
        if (error == 'id_taken') {
          authFailures++;
          // someone else holds this ID: this phone gets a new one
          deskId = newDeskId();
          idChanged = true;
          unawaited(prefs.setString('lookit.deskId', deskId));
          notifyListeners();
          _eventsRetry?.cancel();
          unawaited(_events?.sink.close().catchError((Object _) {}));
          // the first clash retries at once with the new ID; a repeat backs off
          final wait = authFailures <= 1 ? const Duration(milliseconds: 50) : _backoff();
          _eventsRetry = Timer(wait, () => unawaited(_eventsLoop()));
          return;
        }
        authFailures++;
        _scheduleEvents();
      } else if (type == 'ring') {
        final token = json['token']?.toString() ?? '';
        final from = json['fromId']?.toString() ?? '';
        if (token.isNotEmpty && !ringIgnored(from)) unawaited(acceptRing(token, from));
      } else if (type == 'call-result' || type == 'online-result') {
        final ref = json['ref']?.toString() ?? '';
        final wait = _replies.remove(ref);
        if (wait != null && !wait.isCompleted) wait.complete(json.map((k, v) => MapEntry(k.toString(), v)));
      }
    } catch (_) {}
  }

  Future<Map<String, dynamic>> _ask(Map<String, Object?> body) async {
    final channel = _events;
    if (!online || channel == null) return {'error': 'offline'};
    final ref = '${++_refs}';
    final wait = Completer<Map<String, dynamic>>();
    _replies[ref] = wait;
    channel.sink.add(jsonEncode({...body, 'ref': ref}));
    try {
      return await wait.future.timeout(const Duration(seconds: 15));
    } catch (_) {
      _replies.remove(ref);
      return {'error': 'offline'};
    }
  }

  /// Asks the server to ring [target]. Returns the token to join.
  Future<String> call(String target) async {
    final answer = await _ask({'type': 'call', 'target': target});
    final token = answer['token']?.toString() ?? '';
    if (token.isNotEmpty) return token;
    final error = answer['error']?.toString() ?? '';
    if (error == 'limited') throw const CallFailed('Too many calls just now. Wait a minute and try again.');
    throw const CallFailed('That device is not online. Open Lookit there and try again.', offline: true);
  }

  /// Which of [ids] are online. Fills [onlineIds].
  Future<void> refreshOnline() async {
    final ids = contacts.all.map((c) => c.id).where((id) => RegExp(r'^\d{10}$').hasMatch(id)).take(100).toList();
    if (ids.isEmpty) {
      onlineIds = {};
      return;
    }
    final answer = await _ask({'type': 'online', 'ids': ids});
    final list = answer['online'];
    if (list is List) {
      onlineIds = list.map((e) => e.toString()).toSet();
      notifyListeners();
    }
  }

  /// The other device rang us. The call is answered by the secure link: the ID in the ring is only a hint.
  Future<void> acceptRing(String token, String from) async {
    if (ringIgnored(from)) return;
    final pipe = pipes(PipeTarget.ws(wsUri('/api/join/$token')));
    await acceptIncoming(this, pipe, expectId: from);
  }

  // --------------------------------------------------------------------- keep

  @override
  void notifyListeners() {
    if (_disposed) return;
    super.notifyListeners();
  }

  void _scheduleKeep() {
    if (_disposed) return;
    _keepTimer ??= Timer(const Duration(milliseconds: 400), () {
      _keepTimer = null;
      if (_keepDirty) _syncKeep();
      notifyListeners();
    });
  }

  void _keepTimedOut() {
    // The system ended the foreground service (Android 15 time limit). Links stay up
    // while the app is in front; the next sync starts the service again.
    _keepDirty = true;
  }

  void _syncKeep() {
    _keepDirty = false;
    if (_disposed) return;
    final open = sessions.where((s) => s.opened && !s.userStopped).toList();
    Transfer? running;
    var busy = false;
    Duration? graceLeft;
    for (final s in sessions) {
      for (final t in s.transfers) {
        if (t.isFinal) continue;
        if (t.state == TransferState.running || t.state == TransferState.confirming) busy = true;
        if (t.state == TransferState.running && running == null && t.total > 0) running = t;
      }
      // while reconnecting, unfinished copies keep the locks, but only for a while after the drop
      final dropped = s.droppedAt;
      if (!s.connected && !s.userStopped && dropped != null && s.hasUnfinished) {
        final left = timings.keepGrace - DateTime.now().difference(dropped);
        if (left > Duration.zero) {
          busy = true;
          if (graceLeft == null || left < graceLeft) graceLeft = left;
        }
      }
    }
    _keepExpiry?.cancel();
    _keepExpiry = null;
    if (graceLeft != null) {
      _keepExpiry = Timer(graceLeft + const Duration(milliseconds: 50), () {
        _keepDirty = true;
        _syncKeep();
      });
    }
    final unfinished = sessions.any((s) => s.hasUnfinished);
    if (open.isEmpty && !unfinished) {
      unawaited(KeepAlive.stop());
      return;
    }
    final live = open.where((s) => s.connected).length;
    String text;
    if (open.isEmpty) {
      text = 'Finishing copies';
    } else if (live == 0) {
      text = open.length == 1 ? 'Reconnecting to ${open.first.label}…' : 'Reconnecting…';
    } else if (open.length == 1) {
      text = 'Connected to ${open.first.label}';
    } else {
      text = 'Connected to $live of ${open.length} devices';
    }
    unawaited(KeepAlive.show(
      text: text,
      busy: busy,
      name: running?.name,
      progress: running?.progress,
      id: running?.id,
    ));
  }

  // --------------------------------------------------------------------- HTTP

  Uri wsUri(String path, [Map<String, String>? query]) {
    final httpUri = Uri.parse(_base());
    return Uri(
      scheme: httpUri.scheme == 'https' ? 'wss' : 'ws',
      host: httpUri.host,
      port: httpUri.hasPort ? httpUri.port : null,
      path: path,
      queryParameters: query,
    );
  }

  String _base() {
    final raw = server.trim();
    if (raw.contains('://')) return raw.endsWith('/') ? raw.substring(0, raw.length - 1) : raw;
    final https = _usesHttps(raw);
    return '${https ? 'https' : 'http'}://$raw';
  }

  bool _usesHttps(String address) {
    var host = address;
    final colon = address.lastIndexOf(':');
    if (colon > 0 && int.tryParse(address.substring(colon + 1)) != null) {
      host = address.substring(0, colon);
    }
    if (host.toLowerCase() == 'localhost' || InternetAddress.tryParse(host) != null) return false;
    return host.contains('runasp.net') || host.contains('tryasp.net') || (host.contains('.') && RegExp(r'[A-Za-z]').hasMatch(host) && colon < 0);
  }

  @override
  void dispose() {
    _disposed = true;
    _eventsStopped = true;
    _eventsRetry?.cancel();
    _onlineTimer?.cancel();
    _keepTimer?.cancel();
    _keepExpiry?.cancel();
    unawaited(_eventsSub?.cancel());
    unawaited(_events?.sink.close());
    for (final q in questions.toList()) {
      q.expire();
    }
    for (final s in sessions) {
      s.removeListener(_onSessionChanged);
      unawaited(s.stop());
    }
    super.dispose();
  }
}
