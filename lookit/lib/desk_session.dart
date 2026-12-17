import 'dart:async';
import 'dart:io';
import 'dart:math';

import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:path/path.dart' as p;

import 'access_gate.dart';
import 'contacts.dart';
import 'desk_hub.dart';
import 'diag.dart';
import 'file_roots.dart';
import 'h264_frames.dart';
import 'incoming.dart';
import 'pipes.dart';
import 'screen_buffer.dart';
import 'secure/bytes.dart';
import 'secure/handshake.dart';
import 'secure/secure_channel.dart';
import 'transfer.dart';
import 'wire.dart';

const int protocolVersion = 3;
const String productVersion = '1.0.0';
const int lanPort = 12604;

/// Waits and limits. Tests make them short.
class Timings {
  const Timings({
    this.backoff = const [1, 2, 4, 8, 15, 30],
    this.quietTries = 10,
    this.hello = const Duration(seconds: 30),
    this.putAnswer = const Duration(seconds: 15),
    this.confirmTries = 6,
    this.confirmGap = const Duration(milliseconds: 700),
    this.confirmWait = const Duration(seconds: 20),
    this.stall = const Duration(seconds: 45),
    this.tick = const Duration(seconds: 5),
    this.ringFresh = const Duration(seconds: 10),
    this.sendTimeout = const Duration(seconds: 60),
    this.eventsRetry = const Duration(seconds: 3),
    this.backoffUnit = const Duration(seconds: 1),
    this.ringIgnore = const Duration(seconds: 60),
    this.keepGrace = const Duration(minutes: 15),
    this.question = const Duration(seconds: 60),
  });

  /// How long a question to the user stays open.
  final Duration question;

  /// Seconds before each try, then the last value again.
  final List<int> backoff;
  final int quietTries;
  final Duration hello;
  final Duration putAnswer;
  final int confirmTries;
  final Duration confirmGap;
  final Duration confirmWait;
  final Duration stall;
  final Duration tick;
  final Duration ringFresh;
  final Duration sendTimeout;
  final Duration eventsRetry;

  /// One backoff step. Tests shrink it so the schedule stays the same but is quick.
  final Duration backoffUnit;

  /// After the user disconnects, rings from that device are ignored for this long (the PC redials).
  final Duration ringIgnore;

  /// How long after a drop the phone is kept awake for unfinished copies.
  final Duration keepGrace;
}

class ChatLine {
  ChatLine({
    required this.who,
    required this.text,
    required this.mine,
    this.system = false,
    this.fileName,
    this.transferId,
  });

  final String who;
  final String text;
  final bool mine;
  final bool system;
  final String? fileName;

  /// A chat file: its progress and state live in the transfer with this id.
  final String? transferId;
}

class LocalEntry {
  LocalEntry(this.name, this.path, this.isFolder, this.size);

  final String name;
  final String path;
  final bool isFolder;
  final int size;

  String get sizeText {
    if (isFolder) return 'Folder';
    if (size < 1024) return '$size B';
    if (size < 1024 * 1024) return '${(size / 1024).toStringAsFixed(1)} KB';
    return '${(size / 1024 / 1024).toStringAsFixed(1)} MB';
  }
}

class PermitAsk {
  PermitAsk(this.id, this.kind, this.fromId);
  final String id;
  final String kind;
  final String fromId;

  String get title {
    switch (kind) {
      case 'files':
        return '$fromId wants to browse files on this phone.';
      case 'share':
        return '$fromId wants you to watch their screen.';
      case 'watch':
        return '$fromId wants to watch this phone. Sharing the phone screen comes later.';
      default:
        return '$fromId asked for $kind.';
    }
  }
}

class PictureQuality {
  const PictureQuality(this.title, this.detail, this.quality, this.delayMs, this.maxWidth);
  final String title;
  final String detail;
  final int quality;
  final int delayMs;
  final int maxWidth;
}

enum LinkState { connecting, connected, reconnecting, disconnected }

/// The name the PC gives a file: every character Windows does not allow becomes an underscore.
String pcFileName(String name) {
  final clean = name.replaceAll(RegExp(r'[<>:"/\\|?*\x00-\x1f]'), '_').trim();
  return clean.isEmpty ? 'file' : clean;
}

bool sameFolder(String a, String b) {
  String norm(String value) => value.replaceAll('/', '\\').replaceAll(RegExp(r'\\+$'), '').toLowerCase();
  return norm(a) == norm(b);
}

String _newId() {
  final random = Random.secure();
  final bytes = List<int>.generate(16, (_) => random.nextInt(256));
  return bytes.map((b) => b.toRadixString(16).padLeft(2, '0')).join();
}

class _Denied implements Exception {
  const _Denied(this.reason);
  final String reason;

  String get text {
    switch (reason) {
      case 'timeout':
        return 'The other device did not answer in time.';
      case 'busy':
        return 'The other device is busy. Try again in a moment.';
      case 'muted':
        return 'The other device said no a moment ago. Try again later.';
      default:
        return 'The other device said no.';
    }
  }
}

class _KeyChanged implements Exception {
  const _KeyChanged();
}

/// One secure link. Until access is allowed it passes on only `access:` packets.
class _Link {
  _Link(this.channel) {
    channel.onPacket = _onPacket;
    channel.onClosed = (why) => _died(why);
  }

  final SecureChannel channel;
  PeerIdentity? peer;
  bool open = false;
  bool _dead = false;
  int gen = 0;
  void Function(WirePacket packet)? sink;
  void Function(_Link link)? onDead;
  void Function(String instruction)? onAccess;
  String accessLevel = 'once';
  final List<WirePacket> pending = [];
  Future<void> inbound = Future<void>.value();

  /// Packets queued on [inbound] and not yet handled. Past [_busyAt] the socket is paused.
  int inboundDepth = 0;
  static const int _busyAt = 64;
  static const int _freeAt = 16;

  void queueInbound(Future<void> Function() handle) {
    inboundDepth++;
    if (inboundDepth >= _busyAt) channel.readerFull = true;
    inbound = inbound.then((_) => handle()).catchError((Object _) {}).whenComplete(() {
      inboundDepth--;
      if (inboundDepth <= _freeAt) channel.readerFull = false;
    });
  }

  bool get dead => _dead || channel.dead;
  String get peerId => peer?.id ?? '';
  String get peerKey => peer?.keyHex ?? '';
  int get lastRx => channel.lastRx;

  void start() => channel.start();

  void _onPacket(WirePacket packet) {
    if (!open) {
      if (packet.instruction.toLowerCase().startsWith('access:')) {
        onAccess?.call(packet.instruction);
      } else {
        // anything but the access answer before Allow ends the link
        _died(const FormatException('Packet before access.'));
        unawaited(channel.close());
      }
      return;
    }
    final target = sink;
    if (target != null) {
      target(packet);
    } else if (pending.length >= 512) {
      _died(const FormatException('Too many packets before the link was taken.'));
      unawaited(channel.close());
    } else {
      pending.add(packet);
    }
  }

  Future<void> send(WirePacket packet) {
    if (dead) return Future<void>.error(const LinkLost());
    return channel.send(packet);
  }

  void _died([Object? why]) {
    if (_dead) return;
    _dead = true;
    onDead?.call(this);
  }

  Future<void> close() async {
    _dead = true;
    onDead = null;
    sink = null;
    onAccess = null;
    await channel.close();
  }
}

class _ListWait {
  _ListWait(this.folder);
  final String folder;
  final Completer<List<RemoteFile>> done = Completer<List<RemoteFile>>();
}

/// One other device: its link, chat, files, screen and transfers.
class DeskSession extends ChangeNotifier {
  DeskSession(this.hub, this.address, {String peerId = ''}) : peerId = peerId {
    if (peerId.isEmpty && RegExp(r'^\d{10}$').hasMatch(address)) this.peerId = address;
  }

  final DeskHub hub;

  /// What we dial: a 10-digit desk ID or a LAN address.
  final String address;

  /// The 10-digit desk ID of the other device, from its hello.
  String peerId;

  LinkState state = LinkState.connecting;
  String status = 'Connecting…';
  bool opened = false;
  bool userStopped = false;
  bool visible = false;
  int unread = 0;
  String folder = '';
  bool filesOpen = false;
  bool viewing = false;
  PermitAsk? permit;

  /// The verified key of the other device (hex). Empty before the first link.
  String peerKey = '';
  String peerName = '';

  /// once | always | full: how the other device was allowed in.
  String level = 'once';

  /// What the other device may do on this link. All false at the start.
  Rights rights = Rights.none;

  /// Which part of the phone the other device may reach.
  FileScope scope = FileScope.lookit;

  /// What the other device lets us do to it (the viewer side).
  Rights hostRights = Rights.none;
  bool keyProblem = false;
  bool offerName = false;
  String waitingCheck = '';
  bool _allowNewKey = false;
  _Link? _waiting;
  bool _viewerRole = false;
  bool _wantControl = false;

  bool get hostingFiles => rights.files;
  set hostingFiles(bool value) {
    rights = rights.copyWith(files: value);
    _syncGrant();
  }

  bool get waitingForAnswer => _waiting != null;
  int qualityIndex = 3;

  static const List<PictureQuality> qualities = [
    PictureQuality('Original', 'Full resolution', 92, 16, 0),
    PictureQuality('Best', '2560 px', 88, 20, 2560),
    PictureQuality('High', '1920 px, sharp text', 84, 30, 1920),
    PictureQuality('Balanced', '1600 px', 75, 40, 1600),
    PictureQuality('Speed', '1280 px', 58, 60, 1280),
    PictureQuality('Lowest', '960 px', 42, 90, 960),
  ];

  final List<ChatLine> messages = [];
  final List<RemoteFile> files = [];
  final List<Transfer> transfers = [];
  final ScreenBuffer screen = ScreenBuffer();

  _Link? _link;
  int _gen = 0;
  int _attempts = 0;
  bool _dialing = false;
  int _dialToken = 0;
  Timer? _retryTimer;
  Timer? _tickTimer;
  Timer? _progressTimer;
  bool _resumeView = false;
  bool _needKey = false;
  bool _awaitKey = false;
  String _lastMark = '';
  final Map<String, Completer<int>> _resumeWait = {};
  final List<_ListWait> _listWaits = [];
  final Map<String, String> _asks = {};
  final Set<String> _stopped = {};
  final Set<String> _serving = {};
  final Map<String, String> _servingPath = {};
  int _presentAt = 0;
  Timer? _presentTimer;
  bool _disposed = false;

  bool get connected => state == LinkState.connected && _link != null && !_link!.dead;
  bool get reconnecting => state == LinkState.reconnecting;
  bool get hasUnfinished => transfers.any((t) => t.isActive);

  /// When the link last dropped (null while connected or never dropped).
  DateTime? droppedAt;

  String get label {
    final id = peerId.isNotEmpty ? peerId : address;
    if (id.length == 10 && RegExp(r'^\d+$').hasMatch(id)) {
      return '${id.substring(0, 3)} ${id.substring(3, 6)} ${id.substring(6)}';
    }
    return id;
  }

  int get lastRx => _link?.lastRx ?? 0;

  Transfer? transferById(String? id) {
    if (id == null) return null;
    for (final t in transfers) {
      if (t.id == id) return t;
    }
    return null;
  }

  @override
  void notifyListeners() {
    if (_disposed) return;
    super.notifyListeners();
  }

  // ---------------------------------------------------------------- linking

  /// First connection, started by the user.
  Future<void> connectNow() async {
    userStopped = false;
    await _dial(auto: false);
  }

  /// Tries once. [auto] is true for every redial.
  Future<void> _dial({required bool auto}) async {
    if (_dialing || userStopped) return;
    _dialing = true;
    final token = ++_dialToken;
    final firstTime = !opened;
    state = firstTime ? LinkState.connecting : LinkState.reconnecting;
    if (firstTime) status = 'Connecting…';
    keyProblem = false;
    notifyListeners();
    _Link? link;
    String? failure;
    var stop = false;
    var offline = false;
    try {
      link = await _open(auto, token);
    } on _Denied catch (ex) {
      failure = ex.text;
      stop = true;
    } on _KeyChanged {
      failure = 'This device has a different key than before. It may not be the same device.';
      keyProblem = true;
      rights = Rights.none;
      hub.access.revoke(peerKey);
      stop = true;
    } on CallFailed catch (ex) {
      offline = ex.offline;
      failure = ex.message;
      if (!ex.offline) stop = !auto;
    } catch (ex) {
      failure = ex.toString().replaceFirst('Exception: ', '').replaceFirst('StateError: ', '');
    } finally {
      if (token == _dialToken) _dialing = false;
    }
    if (token != _dialToken) {
      // a ring replaced this attempt
      if (link != null) unawaited(link.close());
      return;
    }
    if (link != null) {
      final target = hub.claim(this, link.peerKey);
      if (target != this) {
        hub.drop(this);
        hub.setActive(target);
        if (target.connected) {
          // the same device is already linked: keep that link, drop the new one
          unawaited(link.close());
          return;
        }
      }
      target._install(link);
      return;
    }
    if (firstTime) {
      // never connected: report and leave the list, unless the key needs a decision
      if (failure != null) status = failure;
      state = LinkState.disconnected;
      if (keyProblem) {
        userStopped = true;
        hub.changed(this);
        notifyListeners();
        return;
      }
      hub.failedFirst(this, failure ?? status);
      return;
    }
    if (stop) {
      state = LinkState.disconnected;
      if (keyProblem) userStopped = true;
      if (failure != null) status = failure;
      notifyListeners();
      hub.changed(this);
      return;
    }
    if (!offline) _attempts++;
    status = offline ? (failure ?? 'Waiting for the connection to the server…') : 'Reconnecting…';
    notifyListeners();
    _scheduleRetry(offline: offline);
  }

  /// Dials [address]. When the device cannot be reached that way, tries the other route once: a local
  /// address falls back to the device's ID through the server (the phone is on another network now), an ID
  /// falls back to the last local address (the server is unreachable but both are on the same network).
  /// Once a device has answered, its answer stands: a refusal or a changed key is never retried elsewhere.
  Future<_Link?> _open(bool auto, int token) async {
    final raw = address.trim();
    final other = _otherRoute(raw);
    _reached = false;
    try {
      return await _openVia(raw, auto, token);
    } catch (first, stack) {
      if (other == null || _reached || token != _dialToken || first is _Denied || first is _KeyChanged) rethrow;
      Diag.log('dial: $raw failed ($first), trying $other');
      try {
        return await _openVia(other, auto, token);
      } catch (second) {
        Diag.log('dial: $other failed too ($second)');
        if (_reached || second is _Denied || second is _KeyChanged) rethrow;
        // the first route's reason is the one the user expects to read
        Error.throwWithStackTrace(first, stack);
      }
    }
  }

  /// True once a dial got a secure link: from then on failures are the device's answer, not the route.
  bool _reached = false;

  /// The second way to reach this device, or null.
  String? _otherRoute(String raw) {
    final tenDigits = RegExp(r'^\d{10}$');
    if (_looksLikeAddress(raw)) {
      var id = peerId;
      if (!tenDigits.hasMatch(id) && peerKey.isNotEmpty) id = hub.contacts.byKey(peerKey)?.id ?? '';
      // a link restored after a restart knows only its address: the contact last seen there has the ID
      if (!tenDigits.hasMatch(id)) id = hub.contacts.byLastAddress(raw)?.id ?? '';
      return tenDigits.hasMatch(id) && hub.server.isNotEmpty ? id : null;
    }
    final id = raw.replaceAll(RegExp(r'\D'), '');
    final last = hub.contacts.byId(id)?.lastAddress.trim() ?? '';
    return last.isNotEmpty && _looksLikeAddress(last) ? last : null;
  }

  Future<_Link?> _openVia(String raw, bool auto, int token) async {
    Pipe pipe;
    if (_looksLikeAddress(raw)) {
      final parts = _splitHost(raw);
      pipe = hub.pipes(PipeTarget.tcp(parts.$1, parts.$2));
    } else {
      final id = raw.replaceAll(RegExp(r'\D'), '');
      if (id.length != 10) {
        throw Exception('Enter a 10-digit Lookit ID, or an address such as 192.168.1.20.');
      }
      if (!hub.online) {
        if (!auto) throw Exception('This phone is still connecting. Wait until it shows Online.');
        throw const CallFailed('Waiting for the connection to the server…', offline: true);
      }
      status = 'Calling ${formatId(id)}…';
      notifyListeners();
      final join = await hub.call(id);
      pipe = hub.pipes(PipeTarget.ws(hub.wsUri('/api/join/$join')));
    }
    if (token != _dialToken) {
      await pipe.close();
      return null;
    }
    final link = await _handshake(pipe, initiator: true);
    _reached = true;
    if (token != _dialToken) {
      await link.close();
      return null;
    }
    if (!_looksLikeAddress(raw) && link.peerId != raw.replaceAll(RegExp(r'\D'), '')) {
      await link.close();
      throw Exception('The device that answered is not the one you called.');
    }
    try {
      _checkKey(link);
      await _waitForAccess(link, token);
    } catch (_) {
      await link.close();
      rethrow;
    }
    return link;
  }

  Future<_Link> _handshake(Pipe pipe, {required bool initiator}) => _secureLink(hub, pipe, initiator: initiator);

  /// A different key than we know for this device: stop and explain. "Connect anyway" is the user's choice.
  void _checkKey(_Link link) {
    if (_allowNewKey) return;
    if (peerKey.isNotEmpty && link.peerKey != peerKey) throw const _KeyChanged();
    final lookup = hub.contacts.lookup(link.peerId, link.peerKey);
    if (lookup.match == KeyMatch.keyChanged) throw const _KeyChanged();
  }

  Future<void> _waitForAccess(_Link link, int token) async {
    final done = Completer<String>();
    link.onAccess = (ins) {
      final parts = ins.split(':');
      final verb = parts.length > 1 ? parts[1].toLowerCase() : '';
      if (verb == 'wait') {
        status = 'Waiting for the other device to say yes…';
        waitingCheck = link.peer?.check ?? '';
        notifyListeners();
      } else if (verb == 'ok' && !done.isCompleted) {
        // packets right behind the ok are held, in order, until this session takes the link
        link.open = true;
        final level = parts.length > 2 ? parts[2].toLowerCase() : 'once';
        done.complete(const {'once', 'always', 'full'}.contains(level) ? level : 'once');
      } else if (verb == 'no' && !done.isCompleted) {
        done.completeError(_Denied(parts.length > 2 ? parts[2].toLowerCase() : 'denied'));
      }
    };
    link.onDead = (_) {
      if (!done.isCompleted) done.completeError(const LinkLost());
    };
    _waiting = link;
    waitingCheck = link.peer?.check ?? '';
    // an answer from a person can take a minute
    try {
      // What the other device says here is what we may do THERE. What it may do here is ours to give: once.
      await done.future.timeout(const Duration(seconds: 90), onTimeout: () => throw const _Denied('timeout'));
      link.accessLevel = 'once';
    } finally {
      _waiting = null;
      waitingCheck = '';
      link.onAccess = null;
      link.onDead = null;
    }
    link.open = true;
  }

  /// A call arrived and the user (or the stored access) said yes: [link] is open.
  // ignore: library_private_types_in_public_api
  Future<void> adoptSecured(_Link link) async {
    if (userStopped) {
      await link.close();
      return;
    }
    _dialToken++;
    _dialing = false;
    _retryTimer?.cancel();
    _install(link);
  }

  void _install(_Link link) {
    if (_disposed) {
      unawaited(link.close());
      return;
    }
    final old = _link;
    final reconnectedFromDrop = opened && !(old != null && !old.dead);
    _link = link;
    link.gen = ++_gen;
    if (old != null && !old.dead) {
      // replaced while alive: treat it like a drop for everything waiting on the old link
      _failWaiters();
      for (final t in transfers) {
        if (!t.isFinal && t.state == TransferState.confirming) t.reconnectedWhileConfirming = true;
      }
    }
    if (old != null) unawaited(old.close());
    link.onDead = _onLinkDead;
    final peer = link.peer!;
    // who this is: stored, never replaced by a claim
    final changedKey = peerKey.isNotEmpty && peerKey != peer.keyHex;
    if (changedKey) hub.access.revoke(peerKey);
    final contact = hub.contacts.record(
      id: peer.id,
      keyHex: peer.keyHex,
      ownName: peer.ownName,
      kind: peer.kind,
      address: address,
      acceptNewKey: _allowNewKey,
    );
    _allowNewKey = false;
    peerKey = peer.keyHex;
    peerId = peer.id;
    peerName = contact.title;
    level = link.accessLevel;
    hub.contacts.event(contact, HistoryKind.connected, level);
    // rights come back on a redial inside the grant; a new link starts with none
    final grant = hub.access.grantFor(peerKey);
    final full = _storedAccess(contact) == AccessLevel.full;
    if (grant != null) {
      rights = grant.rights;
      scope = grant.scope;
    } else {
      rights = Rights.none;
      scope = contact.scope;
    }
    if (full) scope = contact.scope;
    hub.access.allow(peerKey, level, rights, scope);
    link.sink = (packet) {
      // Screen packets skip the file queue: their own screen queue keeps them in order, and a
      // picture must not wait behind a file piece being written to storage.
      if (packet.instruction.startsWith('remote:')) {
        unawaited(_onPacket(link, packet));
        return;
      }
      link.queueInbound(() => _onPacket(link, packet));
    };
    final queued = List<WirePacket>.of(link.pending);
    link.pending.clear();
    for (final packet in queued) {
      link.sink!(packet);
    }
    final first = !opened;
    opened = true;
    userStopped = false;
    _attempts = 0;
    _retryTimer?.cancel();
    state = LinkState.connected;
    droppedAt = null;
    status = 'Connected';
    keyProblem = false;
    messages.add(ChatLine(
      who: 'Lookit',
      text: first ? 'Connected to $label.' : (reconnectedFromDrop ? 'Connected again.' : 'Connected to $label.'),
      mine: false,
      system: true,
    ));
    if (changedKey) {
      messages.add(ChatLine(who: 'Lookit', text: 'This device has a new key. Its old access was removed.', mine: false, system: true));
    }
    if (!contact.named && !contact.nameAsked) offerName = true;
    hub.linked(this);
    notifyListeners();
    if (link.dead) {
      _onLinkDead(link);
      return;
    }
    unawaited(_afterConnect(link));
  }

  Future<void> _afterConnect(_Link link) async {
    try {
      if (filesOpen) await browse(folder);
      if (viewing || _resumeView) {
        _resumeView = false;
        _beginView();
        await _send(WirePacket.text('remote:resume'));
      }
    } catch (_) {}
    if (link.dead) return;
    _resumeTransfers();
    _startTick();
    notifyListeners();
  }

  void _onLinkDead(_Link link) {
    if (link != _link) return;
    _failWaiters();
    if (!userStopped) droppedAt = DateTime.now();
    if (peerKey.isNotEmpty) hub.access.linkDropped(peerKey);
    final wasConnected = state == LinkState.connected;
    if (wasConnected || state == LinkState.connecting) {
      state = userStopped ? LinkState.disconnected : LinkState.reconnecting;
    }
    if (viewing) _resumeView = true;
    viewing = false;
    _viewerRole = false;
    hostRights = Rights.none;
    _serving.clear();
    for (final t in transfers) {
      if (t.isFinal) continue;
      if (t.state == TransferState.confirming) t.reconnectedWhileConfirming = true;
      if (t.kind == TransferKind.chatReceive) {
        _fail(t, 'The link was lost while receiving');
        continue;
      }
      t.waitingForAccess = false;
      t.state = TransferState.paused;
      t.note = 'Paused - reconnecting';
    }
    status = userStopped ? 'Disconnected.' : 'Reconnecting…';
    notifyListeners();
    hub.changed(this);
    if (!userStopped) _scheduleRetry();
  }

  void _scheduleRetry({bool offline = false}) {
    if (userStopped || _dialing || _disposed) return;
    final t = hub.timings;
    if (!offline && !hasUnfinished && _attempts >= t.quietTries) {
      state = LinkState.disconnected;
      status = 'Disconnected.';
      notifyListeners();
      hub.changed(this);
      return;
    }
    final step = offline ? t.backoff.last : t.backoff[min(_attempts, t.backoff.length - 1)];
    _retryTimer?.cancel();
    _retryTimer = Timer(t.backoffUnit * step, () {
      unawaited(_dial(auto: true));
    });
  }

  /// Tries again now: the app came back, or the events link returned.
  void retryNow() {
    if (userStopped || connected || _disposed) return;
    if (_dialing) return;
    _retryTimer?.cancel();
    _attempts = 0;
    unawaited(_dial(auto: true));
  }

  /// The Reconnect button.
  void reconnect() {
    userStopped = false;
    _attempts = 0;
    _retryTimer?.cancel();
    // a fresh attempt: an automatic one that is running must not decide for the user
    _dialToken++;
    _dialing = false;
    unawaited(_dial(auto: false));
  }

  /// "Connect anyway": the user accepts the new key of this device.
  void connectAnyway() {
    _allowNewKey = true;
    reconnect();
  }

  /// Stops reconnecting and closes the link. Unfinished transfers are cancelled; originals stay.
  Future<void> stop() async {
    userStopped = true;
    _dialToken++;
    _dialing = false;
    _retryTimer?.cancel();
    _tickTimer?.cancel();
    final waiting = _waiting;
    _waiting = null;
    if (waiting != null) {
      // the question on the other device goes away
      try {
        await waiting.send(WirePacket.text('access:cancel'));
      } catch (_) {}
      await waiting.close();
    }
    for (final t in transfers.toList()) {
      if (t.isActive) _cancel(t, tell: true, why: 'Stopped');
    }
    final link = _link;
    _link = null;
    _failWaiters();
    state = LinkState.disconnected;
    status = 'Disconnected.';
    filesOpen = false;
    rights = Rights.none;
    viewing = false;
    _resumeView = false;
    files.clear();
    screen.clear();
    notifyListeners();
    if (link != null) {
      try {
        await link.close();
      } catch (_) {}
    }
    hub.changed(this);
  }

  Future<void> disconnect({bool user = false}) async {
    if (user) await hub.disconnect(this);
  }


  void setVisible(bool value) {
    if (visible == value) return;
    visible = value;
    if (value) {
      unread = 0;
      if (viewing && _needKey && connected) {
        // frames were skipped while hidden: tell the PC where we are and ask for a full picture
        _needKey = false;
        _awaitKey = true;
        final mark = _lastMark;
        unawaited(() async {
          try {
            if (mark.isNotEmpty) await _send(WirePacket.text('remote:ack:$mark'));
            await _applyQuality();
          } catch (_) {}
        }());
      }
    } else if (viewing) {
      _needKey = true;
    }
    notifyListeners();
  }

  // ------------------------------------------------------------------- chat

  Future<void> sendChat(String text) async {
    final body = text.trim();
    if (body.isEmpty || !connected) return;
    await _send(WirePacket.text('MSG:${hub.name}', body));
    messages.add(ChatLine(who: 'You', text: body, mine: true));
    notifyListeners();
  }

  /// Sends a file from the phone into the chat. It is read from disk piece by piece.
  Future<Transfer?> sendAttachment(String path, {Uint8List? bytes}) async {
    if (state != LinkState.connected && state != LinkState.reconnecting) return null;
    final name = pcFileName(p.basename(path));
    final total = bytes?.length ?? await File(path).length();
    final t = Transfer(
      id: _newId(),
      kind: TransferKind.chatSend,
      name: name,
      total: total,
      peerLabel: label,
      localPath: path,
      bytes: bytes,
    );
    transfers.add(t);
    messages.add(ChatLine(who: 'You', text: name, mine: true, fileName: name, transferId: t.id));
    _kick(t);
    notifyListeners();
    return t;
  }

  Future<void> requestFiles() async {
    if (!connected) return;
    if (filesOpen) {
      await browse('');
      return;
    }
    await _ask('files');
  }

  Future<void> requestWatch({bool control = false}) async {
    if (!connected) return;
    if (viewing) return;
    _wantControl = control;
    await _ask('watch');
  }

  /// Asks the other device to let us take control while we watch.
  Future<void> requestControl() async {
    if (!connected || !viewing || hostRights.control) return;
    await _ask('control');
  }

  Future<void> _ask(String kind) async {
    final id = _newId();
    _asks[id] = kind;
    final waiting = kind == 'files'
        ? 'Asked to browse their files.'
        : kind == 'control'
            ? 'Asked to control their screen.'
            : 'Asked to watch their screen.';
    messages.add(ChatLine(who: 'You', text: waiting, mine: true, system: true));
    notifyListeners();
    await _send(WirePacket.text('permit:$id:$kind'));
  }

  /// The phone's user answered a question from the other device. Returns false when the
  /// answer must wait (the user was sent to allow "All files access" first).
  Future<bool> answerPermit(bool allow, {FileScope scope = FileScope.lookit}) async {
    final ask = permit;
    if (ask == null) return true;
    if (!connected) {
      permit = null;
      notifyListeners();
      return true;
    }
    if (allow && ask.kind == 'files' && scope == FileScope.storage && !await hub.storage.hasAllFiles()) {
      _say('To share the whole phone, allow “All files access” for Lookit. Then choose again.');
      await hub.storage.openSettings();
      return false;
    }
    permit = null;
    notifyListeners();
    if (ask.kind == 'watch' || ask.kind == 'control') {
      await _send(WirePacket.text('permit-answer:${ask.id}:deny'));
      if (ask.kind == 'watch') _say('Sharing this phone’s screen comes later.');
      return true;
    }
    if (allow && ask.kind == 'files') {
      rights = rights.copyWith(files: true);
      this.scope = scope;
      _syncGrant();
      final contact = hub.contacts.byKey(peerKey);
      if (contact != null && const {AccessLevel.always, AccessLevel.full}.contains(_storedAccess(contact))) {
        hub.contacts.setScope(contact, scope);
      }
      if (contact != null) {
        hub.contacts.event(contact, HistoryKind.access, scope == FileScope.storage ? 'files: whole phone storage' : 'files: Lookit folder');
      }
    }
    await _send(WirePacket.text('permit-answer:${ask.id}:${allow ? 'allow' : 'deny'}'));
    if (allow && ask.kind == 'share') {
      _viewerRole = true;
      _beginView();
    }
    notifyListeners();
    return true;
  }

  /// The other device asks for something. Full control answers yes by itself; the rest asks the user.
  Future<void> _onPermit(String id, String kind) async {
    // One open question at a time. A second one, or the same id again, is refused: the answer
    // the user gives must belong to exactly the kind that was shown.
    if (permit != null) {
      await _send(WirePacket.text('permit-answer:$id:deny'));
      return;
    }
    final ask = PermitAsk(id, kind, peerName.isEmpty ? label : peerName);
    final contact = hub.contacts.byKey(peerKey);
    final auto = _storedAccess(contact) == AccessLevel.full;
    if (kind != 'files' && kind != 'share') {
      // the phone does not share its screen and cannot be controlled
      permit = ask;
      await answerPermit(false);
      return;
    }
    permit = ask;
    if (kind == 'files' && rights.files) {
      await answerPermit(true, scope: scope);
      return;
    }
    if (auto) {
      await answerPermit(true, scope: kind == 'files' ? (contact?.scope ?? FileScope.lookit) : FileScope.lookit);
      return;
    }
    hub.changed(this);
    notifyListeners();
  }

  // ------------------------------------------------------------- files, PC

  Future<void> browse(String path) async {
    if (!connected) return;
    folder = path;
    filesOpen = true;
    hub.changed(this);
    notifyListeners();
    await _send(WirePacket.text('files:getdrives:${hub.name}', path));
  }

  Future<void> transferRemote(String source, String destFolder, bool move) async {
    if (!connected || source.isEmpty || destFolder.isEmpty) return;
    final verb = move ? 'files:movefile' : 'files:copyfile';
    await _send(WirePacket.text('$verb:${hub.name}', '$source\t$destFolder'));
    await browse(folder);
  }

  Future<void> deleteRemote(RemoteFile file) async {
    if (!connected) throw StateError('Not connected to the PC. The original could not be removed.');
    await _send(WirePacket.text('files:delete', file.path));
  }

  Future<void> makeFolder(String name) async {
    if (!connected || folder.isEmpty || name.trim().isEmpty) return;
    await _send(WirePacket.text('files:mkdir', '$folder\t${name.trim()}'));
  }

  // ----------------------------------------------------------- files, phone

  Future<String> ensureLocalRoot() async {
    final root = hub.root ?? await hub.ensureRoot();
    return root.path;
  }

  /// The places the phone's own user can reach: the Lookit folder, and the rest of the
  /// storage once "All files access" is on.
  Future<FileRoots> userRoots() async {
    final permission = await hub.storage.hasAllFiles();
    final volumes = permission ? await hub.storage.volumes() : const <DriveRoot>[];
    return FileRoots.build(
      lookit: await ensureLocalRoot(),
      scope: FileScope.storage,
      permission: permission,
      storage: volumes,
    );
  }

  Future<List<DriveRoot>> phoneRoots() async => (await userRoots()).roots;

  Future<List<LocalEntry>> listPhone(String path) async {
    final roots = await userRoots();
    final local = await ensureLocalRoot();
    final resolved = (path.isEmpty ? null : roots.resolve(path)) ?? roots.resolve(local) ?? local;
    final dir = Directory(resolved);
    if (!dir.existsSync()) return [];
    final entries = <LocalEntry>[];
    try {
      await for (final entity in dir.list()) {
        final name = p.basename(entity.path);
        if (name.startsWith('.') || name.endsWith('.lookitpart')) continue;
        if (roots.resolve(entity.path) == null) continue;
        if (entity is Directory) {
          entries.add(LocalEntry(name, entity.path, true, 0));
        } else if (entity is File) {
          entries.add(LocalEntry(name, entity.path, false, entity.lengthSync()));
        }
      }
    } on FileSystemException {
      return entries;
    }
    entries.sort((a, b) {
      if (a.isFolder != b.isFolder) return a.isFolder ? -1 : 1;
      return a.name.toLowerCase().compareTo(b.name.toLowerCase());
    });
    return entries;
  }

  /// Copies or moves inside the phone. Nothing is overwritten and an original is
  /// removed only after the copy has the same size.
  Future<void> transferLocal(String from, String destFolder, bool move) async {
    final roots = await userRoots();
    final src = roots.resolve(from);
    final dst = roots.resolve(destFolder.isEmpty ? await ensureLocalRoot() : destFolder);
    if (src == null || dst == null) return;
    if (move && (roots.isRoot(src) || roots.coversRoot(src) || roots.coversHidden(src))) return;
    await _copyOrMove(roots, src, dst, move);
  }

  /// Both paths are canonical and inside the allowed roots. Returns the new path.
  Future<String?> _copyOrMove(FileRoots roots, String src, String targetDir, bool move) async {
    final name = p.basename(src);
    if (p.equals(p.dirname(src), targetDir)) return null;
    final isDir = FileSystemEntity.typeSync(src, followLinks: false) == FileSystemEntityType.directory;
    final need = isDir ? _treeSize(roots, Directory(src)) : File(src).lengthSync();
    await _ensureSpace(targetDir, need);
    final dest = _freePath(targetDir, name);
    if (isDir) {
      if (p.isWithin(src, dest) || p.equals(src, dest)) return null;
      if (move) {
        try {
          await Directory(src).rename(dest);
          return dest;
        } catch (_) {}
      }
      await _copyTree(roots, Directory(src), Directory(dest));
      if (move && _treeSize(roots, Directory(src)) == _treeSize(roots, Directory(dest))) {
        await Directory(src).delete(recursive: true);
      }
      return dest;
    }
    if (move) {
      try {
        await File(src).rename(dest);
        unawaited(hub.storage.scan(dest));
        return dest;
      } catch (_) {}
    }
    await File(src).copy(dest);
    unawaited(hub.storage.scan(dest));
    if (move && File(dest).lengthSync() == File(src).lengthSync()) {
      await File(src).delete();
    }
    return dest;
  }

  /// Throws a plain message when [need] bytes do not fit in [dir]. Unknown free space is allowed.
  Future<void> _ensureSpace(String dir, int need) async {
    if (need <= 0) return;
    final free = await hub.storage.freeSpace(dir);
    if (free != null && free < need) throw StateError('Not enough space on the phone.');
  }

  /// Files below [dir], links and hidden folders (Android/data) not counted.
  int _treeSize(FileRoots roots, Directory dir) {
    var total = 0;
    try {
      for (final entity in dir.listSync(followLinks: false)) {
        if (roots.isHidden(entity.path) || FileSystemEntity.isLinkSync(entity.path)) continue;
        if (entity is Directory) {
          total += _treeSize(roots, entity);
        } else if (entity is File) {
          total += entity.lengthSync();
        }
      }
    } on FileSystemException {
      // unreadable: counts as empty
    }
    return total;
  }

  /// Copies a folder. Links are skipped (they could lead out of the roots) and so are hidden folders.
  Future<void> _copyTree(FileRoots roots, Directory from, Directory dest) async {
    await dest.create(recursive: true);
    await for (final entity in from.list(followLinks: false)) {
      if (entity is Link || roots.isHidden(entity.path)) continue;
      final target = p.join(dest.path, p.basename(entity.path));
      if (entity is Directory) {
        await _copyTree(roots, entity, Directory(target));
      } else if (entity is File) {
        await entity.copy(target);
      }
    }
  }

  Future<void> openLocal(String path, {bool chooser = false}) async {
    if (!Platform.isAndroid) return;
    try {
      await const MethodChannel('lookit/files').invokeMethod<void>('open', {
        'path': path,
        'chooser': chooser,
      });
    } catch (_) {}
  }

  Future<void> deleteLocal(String path) async {
    final roots = await userRoots();
    final c = roots.resolve(path);
    if (c == null || roots.isRoot(c) || roots.coversRoot(c) || roots.coversHidden(c)) return;
    await _deleteTree(c);
  }

  Future<void> _deleteTree(String c) async {
    final type = FileSystemEntity.typeSync(c, followLinks: false);
    if (type == FileSystemEntityType.file) {
      await File(c).delete();
    } else if (type == FileSystemEntityType.directory) {
      await Directory(c).delete(recursive: true);
    }
  }

  Future<void> makeLocalFolder(String folder, String name) async {
    final roots = await userRoots();
    final base = roots.resolve(folder.isEmpty ? await ensureLocalRoot() : folder);
    final clean = _cleanName(name);
    if (base == null || clean.isEmpty) return;
    final dest = roots.resolve(p.join(base, clean));
    if (dest == null) return;
    await Directory(dest).create(recursive: true);
  }

  String _freePath(String dir, String name) {
    var candidate = p.join(dir, name);
    if (!FileSystemEntity.isFileSync(candidate) && !FileSystemEntity.isDirectorySync(candidate)) return candidate;
    final ext = p.extension(name);
    final stem = ext.isEmpty ? name : name.substring(0, name.length - ext.length);
    for (var i = 1; i < 10000; i++) {
      candidate = p.join(dir, '$stem ($i)$ext');
      if (!FileSystemEntity.isFileSync(candidate) && !FileSystemEntity.isDirectorySync(candidate)) return candidate;
    }
    return p.join(dir, '$stem (${_newId().substring(0, 6)})$ext');
  }

  // -------------------------------------------------------------- transfers

  /// Copies a file from the PC to this phone. The returned transfer's
  /// [Transfer.finished] completes only when it is done, failed or cancelled.
  Future<Transfer?> download(
    RemoteFile file, {
    String? intoFolder,
    bool openAfter = false,
    bool chooser = false,
    Future<void> Function()? afterDone,
  }) async {
    if (file.isFolder) return null;
    final root = await ensureLocalRoot();
    var dir = root;
    if (intoFolder != null && intoFolder.isNotEmpty) {
      // the user chose this folder; it must be somewhere the phone may write
      final roots = await userRoots();
      final ok = roots.resolve(intoFolder);
      if (ok != null) dir = ok;
    }
    if (file.size > 0) {
      final free = await hub.storage.freeSpace(dir);
      if (free != null && free < file.size) {
        _say('Not enough space on the phone for ${file.name}.');
        return null;
      }
    }
    unawaited(hub.rememberSaveFolder(dir));
    final t = Transfer(
      id: _newId(),
      kind: TransferKind.download,
      name: pcFileName(file.name),
      total: file.size > 0 ? file.size : -1,
      peerLabel: label,
      remotePath: file.path,
      localPath: dir,
    );
    t.openAfter = openAfter;
    t.chooser = chooser;
    t.afterDone = afterDone;
    _planPart(t);
    transfers.add(t);
    notifyListeners();
    _kick(t);
    return t;
  }

  Future<Transfer?> upload(String remoteFolder, String name, Uint8List data, {Future<void> Function()? afterDone}) {
    return _newUpload(remoteFolder, name, '', data, afterDone);
  }

  Future<Transfer?> uploadPath(String remoteFolder, String name, String path, {Future<void> Function()? afterDone}) {
    return _newUpload(remoteFolder, name, path, null, afterDone);
  }

  Future<Transfer?> _newUpload(
    String remoteFolder,
    String name,
    String path,
    Uint8List? bytes,
    Future<void> Function()? afterDone,
  ) async {
    if (remoteFolder.trim().isEmpty) return null;
    int total;
    if (bytes != null) {
      total = bytes.length;
    } else {
      final file = File(path);
      if (!file.existsSync()) return null;
      total = await file.length();
    }
    final t = Transfer(
      id: _newId(),
      kind: TransferKind.upload,
      name: pcFileName(name),
      total: total,
      peerLabel: label,
      remoteFolder: remoteFolder,
      localPath: path,
      bytes: bytes,
    );
    t.afterDone = afterDone;
    transfers.add(t);
    notifyListeners();
    _kick(t);
    return t;
  }

  void _planPart(Transfer t) {
    var part = p.join(t.localPath, '${t.name}.lookitpart');
    final taken = transfers.any((o) => o != t && o.isActive && o.partPath == part);
    if (taken || File(part).existsSync()) {
      part = p.join(t.localPath, '${t.name}.${t.id.substring(0, 6)}.lookitpart');
    }
    t.partPath = part;
    hub.recordPart(part);
  }

  void cancelTransfer(String id) {
    final t = transferById(id);
    if (id.isEmpty) return;
    if (t == null) {
      _stopped.add(id);
      return;
    }
    _cancel(t, tell: true);
    notifyListeners();
  }

  void _cancel(Transfer t, {required bool tell, String? why}) {
    if (t.isFinal) return;
    _stopped.add(t.id);
    t.waitingForAccess = false;
    final waiter = _resumeWait.remove(t.id);
    if (waiter != null && !waiter.isCompleted) waiter.completeError(const LinkLost());
    t.finish(TransferState.cancelled, why: why);
    unawaited(_dropPart(t));
    if (tell && connected) {
      unawaited(_send(WirePacket.text('transfer:cancel', t.id)).catchError((Object _) {}));
    }
    hub.changed(this);
  }

  void _cancelFromPeer(String id) {
    final t = transferById(id);
    _stopped.add(id);
    if (t != null) {
      _cancel(t, tell: false);
      notifyListeners();
    }
  }

  Future<void> _dropPart(Transfer t) async {
    final handle = t.handle;
    t.handle = null;
    // a write that is still pending makes close() throw, and an open file cannot be deleted: try again
    for (var i = 0; i < 40 && handle != null; i++) {
      try {
        await handle.close();
        break;
      } catch (_) {
        await Future<void>.delayed(const Duration(milliseconds: 25));
      }
    }
    final part = t.partPath;
    if (part != null && !(t.kind == TransferKind.upload || t.kind == TransferKind.chatSend)) {
      hub.forgetPart(part);
      for (var i = 0; i < 40; i++) {
        try {
          final file = File(part);
          if (file.existsSync()) await file.delete();
          break;
        } catch (_) {
          await Future<void>.delayed(const Duration(milliseconds: 25));
        }
      }
    }
  }

  void dismissTransfer(String? id) {
    if (id == null || id.isEmpty) {
      transfers.removeWhere((t) => t.isFinal);
      messages.removeWhere((line) => line.transferId != null && transferById(line.transferId) == null);
    } else {
      final t = transferById(id);
      if (t != null && t.isFinal) transfers.remove(t);
      messages.removeWhere((line) => line.transferId == id && transferById(id) == null);
    }
    notifyListeners();
  }

  /// The X on a chat file or a transfer row.
  void dropLine(ChatLine line) {
    final id = line.transferId;
    final t = transferById(id);
    if (t != null) {
      if (t.isActive) {
        _cancel(t, tell: true);
      } else {
        transfers.remove(t);
      }
    }
    messages.remove(line);
    notifyListeners();
  }

  void _fail(Transfer t, String why) {
    if (t.isFinal) return;
    _stopped.add(t.id);
    t.finish(TransferState.failed, why: why);
    unawaited(_dropPart(t));
    if (connected && (t.kind == TransferKind.download || t.kind == TransferKind.incoming)) {
      unawaited(_send(WirePacket.text('transfer:cancel', t.id)).catchError((Object _) {}));
    }
    hub.changed(this);
    notifyListeners();
  }

  void _pause(Transfer t, [String? note]) {
    if (t.isFinal) return;
    t.state = TransferState.paused;
    t.note = note ?? 'Paused - reconnecting';
    notifyListeners();
  }

  void _resumeTransfers() {
    for (final t in transfers.toList()) {
      if (t.isFinal || t.waitingForAccess) continue;
      if (t.kind == TransferKind.incoming) continue;
      _kick(t);
    }
  }

  /// File access came back: transfers that waited for it go on.
  void _accessBack() {
    for (final t in transfers.toList()) {
      if (t.waitingForAccess && t.isActive) {
        t.waitingForAccess = false;
        t.state = TransferState.waiting;
        _kick(t);
      }
    }
  }

  void _accessLost() {
    final waiter = Map<String, Completer<int>>.of(_resumeWait);
    for (final entry in waiter.entries) {
      if (!entry.value.isCompleted) entry.value.complete(-2);
    }
    for (final t in transfers) {
      if (t.isActive && (t.kind == TransferKind.upload || t.kind == TransferKind.download)) {
        t.waitingForAccess = true;
        t.state = TransferState.paused;
        t.note = 'Allow file access on the PC to continue';
      }
    }
  }

  void _kick(Transfer t) {
    if (t.isFinal) return;
    if (t.driving) {
      t.again = true;
      return;
    }
    unawaited(_runDriver(t));
  }

  Future<void> _runDriver(Transfer t) async {
    t.driving = true;
    try {
      do {
        t.again = false;
        try {
          switch (t.kind) {
            case TransferKind.upload:
              await _uploadStep(t);
            case TransferKind.chatSend:
              await _chatSendStep(t);
            case TransferKind.download:
              await _downloadStep(t);
            case TransferKind.incoming:
            case TransferKind.chatReceive:
              break;
          }
        } on LinkLost {
          if (!t.isFinal) _pause(t);
        } catch (ex) {
          if (t.isFinal) continue;
          final link = _link;
          if (link == null || link.dead) {
            _pause(t);
          } else {
            _fail(t, ex.toString().replaceFirst('Exception: ', '').replaceFirst('StateError: ', ''));
          }
        }
      } while (t.again && !t.isFinal);
    } finally {
      t.driving = false;
      notifyListeners();
    }
  }

  _Link? get _live {
    final link = _link;
    if (link == null || link.dead || state != LinkState.connected) return null;
    return link;
  }

  Future<bool> _sourceReady(Transfer t) async {
    if (t.bytes != null) return true;
    final file = File(t.localPath);
    if (!file.existsSync()) {
      _fail(t, 'The file on this phone is gone');
      return false;
    }
    if (await file.length() != t.total) {
      _fail(t, 'The file on this phone changed');
      return false;
    }
    return true;
  }

  Future<Uint8List> _readSource(Transfer t, RandomAccessFile? handle, int offset, int count) async {
    final bytes = t.bytes;
    if (bytes != null) return Uint8List.sublistView(bytes, offset, offset + count);
    await handle!.setPosition(offset);
    return handle.read(count);
  }

  // ---- phone to PC

  Future<void> _uploadStep(Transfer t) async {
    final link = _live;
    if (link == null) {
      _pause(t);
      return;
    }
    if (t.sentAll) {
      await _confirmUpload(t, link);
      return;
    }
    if (!await _sourceReady(t)) return;
    t.state = TransferState.running;
    t.note = null;
    notifyListeners();
    final waiter = Completer<int>();
    _resumeWait[t.id] = waiter;
    int have;
    try {
      await link.send(WirePacket.text('files:put:${t.id}', '${t.remoteFolder}\t${t.name}\t${t.total}'));
      have = await waiter.future.timeout(hub.timings.putAnswer);
    } on TimeoutException {
      _fail(t, 'The PC did not answer. Check that the folder exists and file access is allowed.');
      return;
    } finally {
      if (identical(_resumeWait[t.id], waiter)) _resumeWait.remove(t.id);
    }
    if (t.isFinal) return;
    if (have == -2) {
      t.waitingForAccess = true;
      _pause(t, 'Allow file access on the PC to continue');
      return;
    }
    var offset = (have < 0 || have > t.total) ? 0 : have;
    t.done = offset;
    RandomAccessFile? handle;
    if (t.bytes == null) handle = await File(t.localPath).open();
    try {
      if (t.total == 0) {
        await link.send(WirePacket.bytes('Put:${t.id}:${t.name}:0:0', Uint8List(0)));
      }
      const size = 64 * 1024;
      while (offset < t.total) {
        if (t.isFinal) return;
        if (t.waitingForAccess) return;
        if (link.dead) throw const LinkLost();
        final count = offset + size < t.total ? size : t.total - offset;
        final slice = await _readSource(t, handle, offset, count);
        if (slice.isEmpty) {
          _fail(t, 'The file on this phone changed');
          return;
        }
        await link.send(WirePacket.bytes('Put:${t.id}:${t.name}:${t.total}:$offset', slice));
        offset += slice.length;
        t.done = offset;
        _progress();
      }
    } finally {
      await handle?.close();
    }
    if (t.isFinal) return;
    t.sentAll = true;
    await _confirmUpload(t, link);
  }

  Future<void> _confirmUpload(Transfer t, _Link link) async {
    t.state = TransferState.confirming;
    t.note = null;
    notifyListeners();
    final settings = hub.timings;
    for (var i = 0; i < settings.confirmTries; i++) {
      if (t.isFinal) return;
      final entries = await _listFolder(link, t.remoteFolder);
      if (t.isFinal) return;
      if (entries != null) {
        for (final entry in entries) {
          if (!entry.isFolder && entry.name.toLowerCase() == t.name.toLowerCase() && entry.size == t.total) {
            await _finishOk(t);
            return;
          }
        }
      }
      if (i < settings.confirmTries - 1) await Future<void>.delayed(settings.confirmGap);
    }
    if (t.isFinal) return;
    if (t.reconnectedWhileConfirming && t.putRounds < 3) {
      // the link dropped while we were checking and the file is not there: send it again
      t.reconnectedWhileConfirming = false;
      t.putRounds++;
      t.sentAll = false;
      t.again = true;
      return;
    }
    t.unconfirmed = true;
    t.note = 'Sent, but not confirmed';
    t.finish(TransferState.failed);
    hub.changed(this);
    notifyListeners();
  }

  Future<List<RemoteFile>?> _listFolder(_Link link, String target) async {
    final wait = _ListWait(target);
    _listWaits.add(wait);
    try {
      await link.send(WirePacket.text('files:getdrives:${hub.name}', target));
      return await wait.done.future.timeout(hub.timings.confirmWait);
    } on TimeoutException {
      return null;
    } finally {
      _listWaits.remove(wait);
    }
  }

  Future<void> _finishOk(Transfer t) async {
    final after = t.afterDone;
    t.afterDone = null;
    if (after != null) {
      try {
        await after();
        if (t.kind == TransferKind.upload) t.note = 'Moved to ${t.peerLabel}';
      } catch (ex) {
        t.note = 'Copied, but the original could not be removed';
      }
    }
    t.done = t.total < 0 ? t.done : t.total;
    t.finish(TransferState.done);
    hub.changed(this);
    notifyListeners();
  }

  // ---- chat file, phone to PC

  Future<void> _chatSendStep(Transfer t) async {
    final link = _live;
    if (link == null) {
      _pause(t);
      return;
    }
    if (!await _sourceReady(t)) return;
    t.state = TransferState.running;
    t.note = null;
    if (!t.announced) {
      await link.send(WirePacket.text('chatfile:${t.id}', '${t.name}\t${t.total}'));
      t.announced = true;
    }
    t.done = 0;
    RandomAccessFile? handle;
    if (t.bytes == null) handle = await File(t.localPath).open();
    try {
      if (t.total == 0) {
        await link.send(WirePacket.bytes('File:${t.id}:${t.name}:0:0', Uint8List(0)));
      }
      const size = 64 * 1024;
      var offset = 0;
      while (offset < t.total) {
        if (t.isFinal) return;
        if (link.dead) throw const LinkLost();
        final count = offset + size < t.total ? size : t.total - offset;
        final slice = await _readSource(t, handle, offset, count);
        if (slice.isEmpty) {
          _fail(t, 'The file on this phone changed');
          return;
        }
        await link.send(WirePacket.bytes('File:${t.id}:${t.name}:${t.total}:$offset', slice));
        offset += slice.length;
        t.done = offset;
        _progress();
      }
    } finally {
      await handle?.close();
    }
    if (t.isFinal) return;
    t.done = t.total;
    t.note = 'Sent';
    t.finish(TransferState.done);
    hub.changed(this);
  }

  // ---- PC to phone

  Future<void> _downloadStep(Transfer t) async {
    final link = _live;
    if (link == null) {
      _pause(t);
      return;
    }
    if (t.waitingForAccess) return;
    t.state = TransferState.running;
    t.note = null;
    t.lastRx = DateTime.now().millisecondsSinceEpoch;
    t.stallRetried = false;
    await Directory(p.dirname(t.partPath!)).create(recursive: true);
    // the part file is only touched on the inbound chain, so it never overlaps a chunk write
    final aligned = link.inbound.then((_) => t.isFinal ? null : _alignPart(t));
    link.inbound = aligned.catchError((Object _) {});
    await aligned;
    if (t.isFinal) return _dropPart(t);
    notifyListeners();
    await link.send(WirePacket.text('files:getfile:${hub.name}', '${t.remotePath}\tresume\t${t.done}\t${t.id}'));
  }

  /// Opens the part file for appending. It must hold exactly the bytes we counted.
  Future<void> _alignPart(Transfer t) async {
    if (t.isFinal) return;
    if (t.handle == null) {
      final file = File(t.partPath!);
      if (!file.existsSync()) {
        await file.create();
        t.done = 0;
      }
      t.handle = await file.open(mode: FileMode.append);
      if (t.isFinal) {
        // cancelled while the file was being opened: leave nothing behind
        await _dropPart(t);
        return;
      }
    }
    final handle = t.handle;
    if (handle == null) return;
    final length = await handle.length();
    if (length > t.done) {
      await handle.truncate(t.done);
      await handle.setPosition(t.done);
    } else if (length < t.done) {
      t.done = length;
    }
  }

  Future<void> _onChunk(_Link link, FileChunk chunk, Uint8List data) async {
    try {
      await _onChunkInner(link, chunk, data);
    } on FileSystemException {
      // storage full, or the folder went away
      final t = transferById(chunk.id);
      if (t != null && !t.isFinal) _fail(t, 'Could not write the file. Is the phone storage full?');
    }
  }

  Future<void> _onChunkInner(_Link link, FileChunk chunk, Uint8List data) async {
    if (_stopped.contains(chunk.id)) return;
    var t = transferById(chunk.id);
    if (t == null) {
      if (chunk.kind.toLowerCase() != 'file') return;
      final root = await ensureLocalRoot();
      final name = pcFileName(chunk.name);
      t = Transfer(
        id: chunk.id,
        kind: TransferKind.chatReceive,
        name: name,
        total: chunk.length,
        peerLabel: label,
        localPath: p.join(root, 'Chat'),
      );
      await Directory(t.localPath).create(recursive: true);
      _planPart(t);
      transfers.add(t);
      messages.add(ChatLine(who: label, text: name, mine: false, fileName: name, transferId: t.id));
    }
    if (t.isFinal) return;
    if (t.kind != TransferKind.download && t.kind != TransferKind.incoming && t.kind != TransferKind.chatReceive) return;
    t.lastRx = DateTime.now().millisecondsSinceEpoch;
    t.stallRetried = false;
    if (t.state != TransferState.running && !t.waitingForAccess) {
      t.state = TransferState.running;
      t.note = null;
    }
    await _alignPart(t);
    if (t.isFinal) return _dropPart(t);
    // the real size comes from the chunk, never from the caller
    if (t.total < 0) {
      t.total = chunk.length;
    } else if (t.total != chunk.length) {
      if (t.kind == TransferKind.incoming) {
        _fail(t, 'The size changed on the PC');
        return;
      }
      // the file changed on the PC: start again from zero
      if (t.done > 0) {
        await t.handle!.truncate(0);
        await t.handle!.setPosition(0);
        t.done = 0;
      }
      if (t.isFinal) return _dropPart(t);
      t.total = chunk.length;
      if (chunk.offset > 0) {
        if (t.kind == TransferKind.download) await _askFrom(t);
        return;
      }
    }
    var offset = chunk.offset < 0 ? t.done : chunk.offset;
    if (offset > t.done) {
      // a hole: ignore it and ask again from what we really have
      if (t.kind == TransferKind.download && !t.rerequested) {
        t.rerequested = true;
        await _askFrom(t);
      }
      return;
    }
    var body = data;
    if (offset < t.done) {
      final skip = t.done - offset;
      body = skip >= data.length ? Uint8List(0) : Uint8List.sublistView(data, skip);
      offset = t.done;
    }
    if (body.isNotEmpty) {
      final handle = t.handle;
      if (handle == null || t.isFinal) return _dropPart(t);
      await handle.writeFrom(body);
      if (t.isFinal) return _dropPart(t);
      t.done += body.length;
      t.rerequested = false;
      _progress();
    }
    if (t.done > t.total) {
      _fail(t, 'The PC sent more than expected');
      return;
    }
    if (t.done == t.total) {
      await _completeDownload(t);
    }
  }

  Future<void> _askFrom(Transfer t) async {
    final link = _live;
    if (link == null) return;
    try {
      await link.send(WirePacket.text('files:getfile:${hub.name}', '${t.remotePath}\tresume\t${t.done}\t${t.id}'));
    } catch (_) {}
  }

  Future<void> _completeDownload(Transfer t) async {
    final handle = t.handle;
    t.handle = null;
    try {
      await handle?.flush();
      await handle?.close();
    } catch (ex) {
      _fail(t, 'Could not write the file');
      return;
    }
    if (t.isFinal) {
      // cancelled around the last chunk: leave no part file, do not rename
      try {
        await File(t.partPath!).delete();
      } catch (_) {}
      return;
    }
    final part = t.partPath!;
    final dest = _freePath(p.dirname(part), t.name);
    try {
      await File(part).rename(dest);
    } catch (ex) {
      _fail(t, 'Could not save the file');
      return;
    }
    hub.forgetPart(part);
    t.savedPath = dest;
    t.partPath = null;
    unawaited(hub.storage.scan(dest));
    t.done = t.total;
    if (t.kind == TransferKind.download && t.openAfter) {
      unawaited(openLocal(dest, chooser: t.chooser));
    }
    if (t.isFinal) {
      // cancelled while the file was being renamed: no final file, no original removal
      try {
        await File(dest).delete();
      } catch (_) {}
      t.savedPath = null;
      return;
    }
    await _finishOk(t);
    unawaited(_publish(t, dest));
  }

  Future<void> _publish(Transfer t, String path) async {
    if (!Platform.isAndroid) return;
    try {
      final published = await const MethodChannel('lookit/files').invokeMethod<String>('publish', {
        'path': path,
        'name': p.basename(path),
      });
      if (published != null && published.isNotEmpty) {
        t.publishedAt = published;
        notifyListeners();
      }
    } catch (_) {}
  }

  void _startTick() {
    _tickTimer ??= Timer.periodic(hub.timings.tick, (_) => _watchdog());
  }

  Future<void> _restartFromZero(Transfer t) async {
    final link = _live;
    if (link == null) return;
    final done = link.inbound.then((_) async {
      if (t.isFinal) return;
      await _alignPart(t);
      if (t.isFinal) return;
      await t.handle!.truncate(0);
      await t.handle!.setPosition(0);
      t.done = 0;
    });
    link.inbound = done.catchError((Object _) {});
    try {
      await done;
    } catch (_) {
      return;
    }
    if (!t.isFinal) await _askFrom(t);
  }

  void _watchdog() {
    if (_disposed) return;
    final link = _live;
    if (link == null) return;
    final now = DateTime.now().millisecondsSinceEpoch;
    final limit = hub.timings.stall.inMilliseconds;
    for (final t in transfers.toList()) {
      if (t.isFinal || t.state != TransferState.running || t.waitingForAccess) continue;
      if (t.kind != TransferKind.download && t.kind != TransferKind.incoming && t.kind != TransferKind.chatReceive) continue;
      if (now - t.lastRx < limit) continue;
      if (t.kind == TransferKind.download && !t.stallRetried) {
        t.stallRetried = true;
        t.lastRx = now;
        unawaited(_askFrom(t));
      } else if (t.kind == TransferKind.download && t.done > 0 && !t.restartedFromZero) {
        // the PC stays silent about our offset: the file there may be shorter now. Start over once.
        t.restartedFromZero = true;
        t.lastRx = now;
        unawaited(_restartFromZero(t));
      } else {
        _fail(t, 'No data came from the PC');
      }
    }
  }

  // ------------------------------------------------------------------ screen

  Future<void> stopWatching() async {
    viewing = false;
    _resumeView = false;
    screen.clear();
    if (connected) {
      try {
        await _send(WirePacket.text('remote:stop'));
      } catch (_) {}
    }
    notifyListeners();
  }

  Future<void> steer(String payload) async {
    if (!viewing || !connected || payload.isEmpty || !hostRights.control) return;
    try {
      await _send(WirePacket.text('remote:input', payload));
    } catch (_) {}
  }

  /// Picture settings need only view access: they change what we see, not the PC.
  Future<void> setQuality(int quality, int delayMs, int maxWidth) async {
    if (!viewing || !connected) return;
    try {
      await _send(WirePacket.text('remote:input', 'share:$quality,$delayMs,$maxWidth,1,1'));
    } catch (_) {}
  }

  void chooseQuality(int index) {
    qualityIndex = index.clamp(0, qualities.length - 1);
    notifyListeners();
    unawaited(_applyQuality());
  }

  Future<void> _applyQuality() async {
    final preset = qualities[qualityIndex];
    await setQuality(preset.quality, preset.delayMs, preset.maxWidth);
  }

  void _beginView() {
    viewing = true;
    _awaitKey = false;
    _needKey = !visible;
    unawaited(_applyQuality());
    notifyListeners();
  }

  void _present() {
    final now = DateTime.now().millisecondsSinceEpoch;
    if (now - _presentAt < 33) {
      _presentTimer ??= Timer(const Duration(milliseconds: 33), () {
        _presentTimer = null;
        _presentAt = DateTime.now().millisecondsSinceEpoch;
        notifyListeners();
      });
      return;
    }
    _presentAt = now;
    notifyListeners();
  }

  void _progress() {
    if (_progressTimer != null) return;
    _progressTimer = Timer(const Duration(milliseconds: 120), () {
      _progressTimer = null;
      hub.changed(this);
      notifyListeners();
    });
  }

  // ------------------------------------------------------------ packet entry

  Future<void> _send(WirePacket packet) {
    final link = _link;
    if (link == null) return Future<void>.error(const LinkLost());
    return link.send(packet);
  }

  void _failWaiters() {
    for (final waiter in _resumeWait.values.toList()) {
      if (!waiter.isCompleted) waiter.completeError(const LinkLost());
    }
    _resumeWait.clear();
    for (final wait in _listWaits.toList()) {
      if (!wait.done.isCompleted) wait.done.completeError(const LinkLost());
    }
    _listWaits.clear();
  }

  Future<void> _onPacket(_Link link, WirePacket packet) async {
    if (link != _link) return;
    final instruction = packet.instruction;
    final lower = instruction.toLowerCase();
    final decision = AccessGate.decide(instruction, _gateContext());
    if (!decision.allowed) {
      // not allowed on this link: dropped, never run
      if (kDebugMode) debugPrint('refused ${commandOf(instruction)}: needs ${decision.need}');
      return;
    }

    if (lower.startsWith('remote:mark:')) {
      final seq = instruction.substring('remote:mark:'.length);
      _lastMark = seq;
      // Hidden: no ack. The PC waits 3 s for it, then goes on slowly, so nothing stalls.
      if (!visible || !viewing) {
        if (viewing) _needKey = true;
        return;
      }
      // Ack once every picture before this mark is drawn: the PC then sends only as fast as
      // this phone can decode, and no backlog of old frames builds up to be played late.
      screen.enqueue(() async {
        if (link != _link) return;
        try {
          await _send(WirePacket.text('remote:ack:$seq'));
        } catch (_) {}
      });
      return;
    }
    if (lower.startsWith('remote:frame:')) {
      if (!viewing || !visible) return;
      _awaitKey = false;
      final size = instruction.substring(13).split(',');
      final w = int.tryParse(size.elementAtOrDefault(0)) ?? 0;
      final h = int.tryParse(size.elementAtOrDefault(1)) ?? 0;
      screen.enqueue(() async {
        if (await screen.applyKeyframe(packet.data, w, h)) _present();
      });
      return;
    }
    if (lower.startsWith('remote:region:')) {
      if (!viewing || !visible || _awaitKey) return;
      final part = instruction.substring('remote:region:'.length).split(',');
      final x = int.tryParse(part.elementAtOrDefault(0)) ?? 0;
      final y = int.tryParse(part.elementAtOrDefault(1)) ?? 0;
      final w = int.tryParse(part.elementAtOrDefault(2)) ?? 0;
      final h = int.tryParse(part.elementAtOrDefault(3)) ?? 0;
      final data = Uint8List.fromList(packet.data);
      screen.enqueue(() async {
        if (await screen.applyRegion(data, x, y, w, h)) _present();
      });
      return;
    }
    if (lower.startsWith('remote:delta')) {
      if (!viewing || !visible || _awaitKey) return;
      final data = Uint8List.fromList(packet.data);
      screen.enqueue(() async {
        if (await screen.applyDelta(data)) _present();
      });
      return;
    }
    if (lower.startsWith('remote:h264:')) {
      if (!viewing || !visible) return;
      _awaitKey = false;
      final size = instruction.substring('remote:h264:'.length).split(',');
      final w = int.tryParse(size.elementAtOrDefault(0)) ?? 0;
      final h = int.tryParse(size.elementAtOrDefault(1)) ?? 0;
      final data = Uint8List.fromList(packet.data);
      screen.enqueue(() async {
        final jpeg = await H264Frames.decode(data);
        if (jpeg != null && await screen.applyRawJpeg(jpeg, w, h)) _present();
      });
      return;
    }
    if (lower.startsWith('remote:cursor:')) {
      if (!viewing || !visible) return;
      final part = instruction.substring('remote:cursor:'.length).split(',');
      final x = int.tryParse(part.elementAtOrDefault(0)) ?? 0;
      final y = int.tryParse(part.elementAtOrDefault(1)) ?? 0;
      final shown = (int.tryParse(part.elementAtOrDefault(2)) ?? 0) != 0;
      screen.setCursor(x, y, shown, packet.data.isEmpty ? null : packet.data);
      _present();
      return;
    }
    if (lower.startsWith('remote:resume')) {
      if (viewing || _resumeView) _beginView();
      return;
    }
    if (lower.startsWith('files:resume:')) {
      final id = instruction.split(':').elementAtOrDefault(2);
      final have = int.tryParse(packet.text.trim()) ?? 0;
      final waiter = _resumeWait.remove(id);
      if (waiter != null && !waiter.isCompleted) waiter.complete(have);
      return;
    }
    if (lower.startsWith('transfer:cancel')) {
      var id = packet.text.trim();
      if (id.isEmpty) id = instruction.split(':').elementAtOrDefault(2);
      if (id.isNotEmpty) _cancelFromPeer(id);
      return;
    }
    if (lower.startsWith('remote:stop')) {
      viewing = false;
      screen.clear();
      notifyListeners();
      return;
    }
    if (lower.startsWith('remote:accept')) {
      await _send(WirePacket.text('remote:ready'));
      return;
    }
    if (lower.startsWith('permit:')) {
      final parts = instruction.split(':');
      if (parts.length >= 3) await _onPermit(parts[1], parts[2].toLowerCase());
      return;
    }
    if (lower.startsWith('permit-answer:')) {
      final parts = instruction.split(':');
      if (parts.length >= 3) {
        final allow = parts[2].toLowerCase() == 'allow';
        final what = parts.length > 3 ? parts[3].toLowerCase() : '';
        messages.add(ChatLine(who: peerId, text: allow ? 'Allowed' : 'Declined', mine: false, system: true));
        final kind = _asks.remove(parts[1]);
        if (allow && kind == 'files') {
          filesOpen = true;
          await browse('');
          _accessBack();
        }
        if (allow && (kind == 'watch' || kind == 'share')) {
          hostRights = hostRights.copyWith(view: true, control: what == 'control');
          _beginView();
          if (_wantControl && !hostRights.control) unawaited(requestControl());
        }
        if (allow && kind == 'control') hostRights = hostRights.copyWith(control: true);
        notifyListeners();
      }
      return;
    }
    if (lower.startsWith('access:rights:')) {
      hostRights = Rights.parse(instruction.substring('access:rights:'.length));
      notifyListeners();
      return;
    }
    if (lower.startsWith('msg:')) {
      final sender = instruction.length > 4 ? instruction.substring(4) : peerId;
      messages.add(ChatLine(who: sender, text: packet.text, mine: false));
      if (!visible) unread++;
      hub.changed(this);
      notifyListeners();
      return;
    }
    if (lower.startsWith('chatfile:')) {
      final id = instruction.substring(9);
      if (transferById(id) != null) return;
      final meta = packet.text.split('\t');
      final name = pcFileName(meta.isNotEmpty && meta[0].isNotEmpty ? meta[0] : 'file');
      final length = meta.length > 1 ? int.tryParse(meta[1]) ?? -1 : -1;
      final root = await ensureLocalRoot();
      final t = Transfer(
        id: id,
        kind: TransferKind.chatReceive,
        name: name,
        total: length,
        peerLabel: label,
        localPath: p.join(root, 'Chat'),
      );
      await Directory(t.localPath).create(recursive: true);
      _planPart(t);
      transfers.add(t);
      messages.add(ChatLine(who: peerId, text: name, mine: false, fileName: name, transferId: id));
      if (!visible) unread++;
      notifyListeners();
      return;
    }
    if (lower.startsWith('files:list')) {
      // the full listing answers a waiting confirm; the screen shows at most 500 of it
      final all = parseListing(packet.text);
      final parent = all.isEmpty ? null : parentFolder(all.first.path);
      var consumed = false;
      for (final wait in _listWaits.toList()) {
        final match = parent == null || sameFolder(parent, wait.folder);
        if (match && !wait.done.isCompleted) {
          wait.done.complete(all);
          consumed = true;
        }
      }
      // a listing of another folder must not replace the one on screen
      // (a phone answers its top folder, which we ask for as '', with full paths)
      final shown = parent == null || folder.isEmpty ? !consumed : sameFolder(parent, folder);
      if (shown) {
        files
          ..clear()
          ..addAll(all.take(500));
      }
      filesOpen = true;
      hub.changed(this);
      notifyListeners();
      _accessBack();
      return;
    }
    if (lower.startsWith('files:closed') || lower.startsWith('files:access')) {
      filesOpen = false;
      hub.changed(this);
      files.clear();
      _accessLost();
      messages.add(ChatLine(who: peerId, text: 'File access closed.', mine: false, system: true));
      notifyListeners();
      return;
    }
    if (lower.startsWith('files:getdrives')) {
      await _serveListing(link, packet.text);
      return;
    }
    if (lower.startsWith('files:getfile')) {
      final key = _serveKey(link, packet.text);
      if (_serving.add(key)) {
        unawaited(_serveFile(link, packet.text).whenComplete(() => _serving.remove(key)));
      }
      return;
    }
    if (lower.startsWith('files:inbox:')) {
      await _acceptInbox(instruction, packet.text);
      return;
    }
    if (lower.startsWith('files:put:')) {
      await _acceptUpload(instruction, packet.text);
      return;
    }
    if (lower.startsWith('files:delete') ||
        lower.startsWith('files:mkdir') ||
        lower.startsWith('files:movefile') ||
        lower.startsWith('files:copyfile')) {
      await _localCommand(instruction, packet.text);
      return;
    }
    final chunk = parseFileChunk(instruction);
    if (chunk != null && (chunk.kind.toLowerCase() == 'file' || chunk.kind.toLowerCase() == 'put')) {
      await _onChunk(link, chunk, packet.data);
    }
  }

  // ------------------------------------------- the PC browses and copies from us

  /// What the other device may reach right now. A lost "All files access" falls back to the Lookit folder.
  Future<FileRoots> _roots() async {
    final permission = await hub.storage.hasAllFiles();
    if (scope == FileScope.storage && !permission) {
      scope = FileScope.lookit;
      _syncGrant();
      _say('Phone storage was switched off. Only the Lookit folder is shared.');
    }
    final volumes = scope == FileScope.storage ? await hub.storage.volumes() : const <DriveRoot>[];
    return FileRoots.build(
      lookit: await ensureLocalRoot(),
      scope: scope,
      permission: permission,
      storage: volumes,
    );
  }

  Future<void> _denyFiles(_Link link) async {
    try {
      await link.send(WirePacket.text('files:access', '</Denied/>'));
    } catch (_) {}
  }

  Future<void> _serveListing(_Link link, String path) async {
    if (!rights.files) {
      await _denyFiles(link);
      return;
    }
    final roots = await _roots();
    await link.send(WirePacket.text('files:list', _listing(roots, path)));
  }

  /// Packet format: folders, four U+00F3, then files. Entries end with U+00F0 and read
  /// `path TAB size TAB ticks`. An empty request lists the roots; each root has a fourth
  /// field with the name to show ("Lookit", "Phone storage", an SD card name).
  String _listing(FileRoots roots, String requested) {
    const section = 243;
    const sep = 240;
    final folders = StringBuffer();
    final fileBuf = StringBuffer();
    final end = String.fromCharCode(sep);
    if (requested.trim().isEmpty) {
      for (final r in roots.roots) {
        folders.write('${r.path}\t0\t0\t${r.name}$end');
      }
    } else {
      final resolved = roots.resolve(requested);
      if (resolved == null || !Directory(resolved).existsSync()) {
        return String.fromCharCode(section) * 4;
      }
      final shown = requested.replaceAll(RegExp(r'[\\/]+$'), '');
      var folderCount = 0;
      var fileCount = 0;
      try {
        for (final entity in Directory(resolved).listSync()) {
          final name = p.basename(entity.path);
          if (name.endsWith('.lookitpart')) continue;
          final entry = p.join(shown.isEmpty ? '/' : shown, name);
          // a link that leaves the allowed roots, or a hidden folder, is not listed
          if (roots.resolve(entry) == null) continue;
          if (entity is Directory && folderCount < 300) {
            final ticks = entity.statSync().modified.toUtc().microsecondsSinceEpoch * 10 + 621355968000000000;
            folders.write('$entry\t0\t$ticks$end');
            folderCount++;
          } else if (entity is File && fileCount < 400) {
            final stat = entity.statSync();
            final ticks = stat.modified.toUtc().microsecondsSinceEpoch * 10 + 621355968000000000;
            fileBuf.write('$entry\t${stat.size}\t$ticks$end');
            fileCount++;
          }
        }
      } on FileSystemException {
        // a card that was pulled out: the listing is empty
      }
    }
    return '$folders${String.fromCharCode(section) * 4}$fileBuf';
  }

  String _serveKey(_Link link, String raw) {
    final fields = raw.split('\t');
    final id = fields.length >= 4 && fields[3].isNotEmpty ? fields[3] : fields.first;
    return '${link.gen}:$id';
  }

  /// The PC copies a file off the phone. Runs beside the inbound packets, one per id and link.
  Future<void> _serveFile(_Link link, String raw) async {
    if (!rights.files) {
      await _denyFiles(link);
      return;
    }
    final roots = await _roots();
    final fields = raw.split('\t');
    final requested = fields.isEmpty ? raw : fields.first;
    var offset = 0;
    var id = _newId();
    // "clip" is a Windows copy-paste: it goes back as ClipFile, so the PC hands it to Explorer
    final clip = fields.length >= 2 && fields[1] == 'clip';
    final kind = clip ? 'ClipFile' : 'File';
    if (fields.length >= 4 && (fields[1] == 'resume' || clip)) {
      if (!clip) offset = int.tryParse(fields[2]) ?? 0;
      if (fields[3].isNotEmpty && fields[3].length <= 64 && RegExp(r'^[A-Za-z0-9_-]+$').hasMatch(fields[3])) id = fields[3];
    }
    final path = roots.resolve(requested);
    if (path == null || !File(path).existsSync()) return;
    _servingPath[id] = path;
    final file = File(path);
    final length = await file.length();
    if (offset < 0 || offset > length) offset = 0;
    if (offset == length && length > 0) return;
    final name = pcFileName(p.basename(path));
    RandomAccessFile handle;
    try {
      handle = await file.open();
    } catch (_) {
      return;
    }
    try {
      await handle.setPosition(offset);
      const size = 64 * 1024;
      if (length == 0) {
        await link.send(WirePacket.bytes('$kind:$id:$name:0:0', Uint8List(0)));
        return;
      }
      var sent = offset;
      while (sent < length) {
        if (link.dead || link != _link || _stopped.contains(id)) return;
        // the grant was taken away or the card went: stop at once
        if (!rights.files) return;
        final count = sent + size < length ? size : length - sent;
        final slice = await handle.read(count);
        if (slice.isEmpty) return;
        await link.send(WirePacket.bytes('$kind:$id:$name:$length:$sent', slice));
        sent += slice.length;
      }
    } catch (_) {
      // the link went; the PC asks again after it reconnects
    } finally {
      _servingPath.remove(id);
      await handle.close();
    }
  }

  /// The PC sends a file to the phone's Inbox (basic right, no files right needed). It is
  /// saved in Lookit/Inbox, answered with what we hold, and goes on after a dropped link.
  Future<void> _acceptInbox(String instruction, String meta) async {
    final id = instruction.split(':').elementAtOrDefault(2);
    if (id.isEmpty || id.length > 64 || !RegExp(r'^[A-Za-z0-9_-]+$').hasMatch(id)) return;
    final known = transferById(id);
    // an id that belongs to a chat file, a download, an upload or a put is not ours to reuse
    if (known != null && !(known.kind == TransferKind.incoming && known.inbox)) return;
    if (known != null && known.kind == TransferKind.incoming && known.state == TransferState.done) {
      await _send(WirePacket.text('files:resume:$id', '${known.total}'));
      return;
    }
    if (_stopped.contains(id)) return;
    final parts = meta.split('\t');
    final name = pcFileName(parts.elementAtOrDefault(0).isEmpty ? 'file' : parts[0]);
    final length = int.tryParse(parts.elementAtOrDefault(1)) ?? 0;
    var t = known;
    if (t == null || t.isFinal) {
      final folder = p.join(await ensureLocalRoot(), 'Inbox');
      try {
        await Directory(folder).create(recursive: true);
        await _ensureSpace(folder, length);
      } on StateError catch (ex) {
        _say('${ex.message} $name was not saved.');
        await _send(WirePacket.text('transfer:cancel', id));
        return;
      } catch (_) {
        _say('Could not save $name to the Inbox.');
        await _send(WirePacket.text('transfer:cancel', id));
        return;
      }
      t = Transfer(
        id: id,
        kind: TransferKind.incoming,
        name: name,
        total: length,
        peerLabel: label,
        localPath: folder,
      )..inbox = true;
      _planPart(t);
      transfers.add(t);
      messages.add(ChatLine(who: peerId, text: name, mine: false, fileName: name, transferId: id));
      if (!visible) unread++;
    }
    t.state = TransferState.running;
    t.note = null;
    t.lastRx = DateTime.now().millisecondsSinceEpoch;
    await _alignPart(t);
    notifyListeners();
    await _send(WirePacket.text('files:resume:$id', '${t.done}'));
  }

  /// The PC wants to put a file on the phone. Answer with exactly what we hold.
  Future<void> _acceptUpload(String instruction, String meta) async {
    if (!rights.files) return;
    final roots = await _roots();
    final id = instruction.split(':').elementAtOrDefault(2);
    if (id.isEmpty) return;
    final known = transferById(id);
    // the id of a download, chat file or upload is not ours to reuse
    if (known != null && (known.kind != TransferKind.incoming || known.inbox)) return;
    if (known != null && known.kind == TransferKind.incoming && known.state == TransferState.done) {
      // already complete: say so, and never create a second file
      await _send(WirePacket.text('files:resume:$id', '${known.total}'));
      return;
    }
    if (_stopped.contains(id)) return;
    final parts = meta.split('\t');
    final target = roots.resolve(parts.elementAtOrDefault(0));
    final name = pcFileName(parts.elementAtOrDefault(1).isEmpty ? 'file' : parts[1]);
    final length = int.tryParse(parts.elementAtOrDefault(2)) ?? 0;
    if (target == null) return;
    var t = transferById(id);
    if (t == null || t.isFinal) {
      try {
        await Directory(target).create(recursive: true);
        await _ensureSpace(target, length);
      } on StateError catch (ex) {
        _say('${ex.message} $name was not saved.');
        await _send(WirePacket.text('transfer:cancel', id));
        return;
      } catch (_) {
        _say(Directory(p.dirname(target)).existsSync()
            ? 'Could not save $name there.'
            : 'The memory card was removed. $name was not saved.');
        await _send(WirePacket.text('transfer:cancel', id));
        return;
      }
      t = Transfer(
        id: id,
        kind: TransferKind.incoming,
        name: name,
        total: length,
        peerLabel: label,
        localPath: target,
      );
      _planPart(t);
      transfers.add(t);
    }
    t.state = TransferState.running;
    t.note = null;
    t.lastRx = DateTime.now().millisecondsSinceEpoch;
    await _alignPart(t);
    notifyListeners();
    await _send(WirePacket.text('files:resume:$id', '${t.done}'));
  }

  Future<void> _localCommand(String instruction, String data) async {
    if (!rights.files) return;
    final roots = await _roots();
    final lower = instruction.toLowerCase();
    var refresh = folder;
    try {
      if (lower.startsWith('files:mkdir')) {
        final parts = data.split('\t');
        refresh = parts.elementAtOrDefault(0);
        final name = _cleanName(parts.elementAtOrDefault(1).isEmpty ? 'New folder' : parts[1]);
        final base = roots.resolve(refresh);
        final dest = base == null || name.isEmpty ? null : roots.resolve(p.join(base, name));
        if (dest != null) await Directory(dest).create(recursive: true);
      } else if (lower.startsWith('files:delete')) {
        refresh = p.dirname(data);
        final c = roots.resolve(data);
        // a root itself, or a folder that holds a root, is never deleted
        if (c != null && !roots.isRoot(c) && !roots.coversRoot(c) && !roots.coversHidden(c)) await _deleteTree(c);
      } else if (lower.startsWith('files:copyfile') || lower.startsWith('files:movefile')) {
        final move = lower.startsWith('files:movefile');
        final parts = data.split('\t');
        final src = roots.resolve(parts.elementAtOrDefault(0));
        final dst = roots.resolve(parts.elementAtOrDefault(1));
        refresh = parts.elementAtOrDefault(1);
        if (src != null && dst != null && !(move && (roots.isRoot(src) || roots.coversRoot(src) || roots.coversHidden(src)))) {
          await _copyOrMove(roots, src, dst, move);
        }
      }
    } on StateError catch (ex) {
      _say(ex.message);
    } catch (_) {}
    await _send(WirePacket.text('files:list', _listing(roots, refresh)));
  }

  // ----------------------------------------------------------------- helpers

  /// A file or folder name from the other device: no separators, never "." or "..".
  String _cleanName(String name) {
    final clean = pcFileName(name.trim());
    if (clean == '.' || clean == '..') return '';
    return clean;
  }

  void _say(String text) {
    messages.add(ChatLine(who: 'Lookit', text: text, mine: false, system: true));
    notifyListeners();
  }

  /// Keeps the grant for this device in step with the live rights and scope.
  void _syncGrant() {
    if (peerKey.isNotEmpty) hub.access.updateRights(peerKey, rights, scope: scope);
  }

  /// The access WE stored for this device, only when it is the same key. A level the other
  /// device announced never counts.
  AccessLevel? _storedAccess(Contact? c) =>
      c != null && c.hasKey && peerKey.isNotEmpty && c.key == peerKey ? c.access : null;

  /// The access or the file scope of this device changed in its details.
  void contactChanged(Contact c) {
    final wasFull = level == 'full';
    final lowered = wasFull && c.access != AccessLevel.full;
    if (c.access == AccessLevel.full) {
      level = 'full';
    } else if (lowered) {
      level = c.access == AccessLevel.always ? 'always' : 'once';
    }
    final oldScope = scope;
    if (lowered) {
      // Full ended: the files right, the scope and everything running under them go now
      rights = rights.copyWith(files: false);
      scope = FileScope.lookit;
      hub.contacts.setScope(c, FileScope.lookit);
    } else {
      scope = c.scope;
    }
    _syncGrant();
    if (lowered) {
      unawaited(_stopFileTransfers(all: true));
      if (connected) unawaited(_send(WirePacket.text('files:closed')).catchError((Object _) {}));
    } else if (oldScope == FileScope.storage && scope == FileScope.lookit) {
      unawaited(_stopFileTransfers(all: false));
    }
    notifyListeners();
    unawaited(_roots());
  }

  /// Stops uploads being written and files being served: all of them, or only those whose
  /// path is outside the roots that are allowed now.
  Future<void> _stopFileTransfers({required bool all}) async {
    final roots = all ? null : await _roots();
    bool outside(String path) => roots != null && (path.isEmpty || roots.resolve(path) == null);
    for (final t in transfers.toList()) {
      if (t.isActive && t.kind == TransferKind.incoming && !t.inbox && (all || outside(t.localPath))) {
        _cancel(t, tell: true, why: 'Access changed');
      }
    }
    for (final entry in _servingPath.entries.toList()) {
      if (all || outside(entry.value)) _stopped.add(entry.key);
    }
  }

  /// Called when the app comes forward: if "All files access" went away, fall back at once.
  void checkStoragePermission() {
    if (scope == FileScope.storage && connected) unawaited(_roots());
  }

  GateContext _gateContext() => GateContext(
        rights: rights,
        weAreViewer: viewing || _resumeView || _viewerRole || _asks.containsValue('watch') || _asks.containsValue('share'),
        weAreBrowser: filesOpen ||
            _asks.containsValue('files') ||
            transfers.any((t) => t.isActive && (t.kind == TransferKind.upload || t.kind == TransferKind.download)),
        known: (kind, id) {
          final t = transferById(id);
          switch (kind) {
            case 'chat':
              return t != null && t.kind == TransferKind.chatReceive;
            case 'inbox':
              // a file sent to the Inbox: never a chat id and never a put of the files right
              return t != null && t.kind == TransferKind.incoming && t.inbox;
            case 'file':
              return t != null && t.kind == TransferKind.download;
            case 'put':
              return t != null && t.kind == TransferKind.incoming && !t.inbox;
            case 'permit':
              return _asks.containsKey(id);
            default:
              return t != null || _resumeWait.containsKey(id);
          }
        },
      );

  bool _looksLikeAddress(String value) {
    if (value.contains(':') && !value.contains('://')) return true;
    return InternetAddress.tryParse(value) != null || value.toLowerCase() == 'localhost';
  }

  (String, int) _splitHost(String value) {
    if (value.startsWith('[')) {
      final end = value.indexOf(']');
      final host = end > 0 ? value.substring(1, end) : value;
      final port = end > 0 && value.length > end + 1 ? int.tryParse(value.substring(end + 2)) ?? lanPort : lanPort;
      return (host, port);
    }
    final colon = value.lastIndexOf(':');
    if (colon > 0 && int.tryParse(value.substring(colon + 1)) != null) {
      return (value.substring(0, colon), int.parse(value.substring(colon + 1)));
    }
    return (value, lanPort);
  }

  @override
  void dispose() {
    _disposed = true;
    _retryTimer?.cancel();
    _tickTimer?.cancel();
    _progressTimer?.cancel();
    _presentTimer?.cancel();
    final link = _link;
    _link = null;
    if (link != null) unawaited(link.close());
    for (final t in transfers) {
      unawaited(t.handle?.close() ?? Future<void>.value());
    }
    super.dispose();
  }
}

extension on List<String> {
  String elementAtOrDefault(int index) => index >= 0 && index < length ? this[index] : '';
}


/// Handshake on [pipe]. The peer is verified when this returns.
Future<_Link> _secureLink(DeskHub hub, Pipe pipe, {required bool initiator}) async {
  final channel = SecureChannel(
    pipe: pipe,
    backend: hub.backend,
    initiator: initiator,
    myId: hub.deskId,
    myName: hub.name,
    sendTimeout: hub.timings.sendTimeout,
    product: productVersion,
  );
  final link = _Link(channel);
  link.start();
  try {
    link.peer = await channel.established.timeout(hub.timings.hello);
  } catch (ex) {
    await link.close();
    if (ex is TimeoutException) throw Exception('The other device did not answer.');
    if (ex is HandshakeFailed && ex.versionMismatch) throw Exception('Update Lookit on both sides.');
    throw Exception('Could not make a safe connection to that device.');
  }
  return link;
}

/// Someone called this phone (a ring from the server, or a LAN connection). Decides who may come in.
Future<void> acceptIncoming(DeskHub hub, Pipe pipe, {String? expectId}) async {
  _Link link;
  try {
    link = await _secureLink(hub, pipe, initiator: false);
  } catch (_) {
    return;
  }
  final peer = link.peer!;
  final keyHex = peer.keyHex;
  // a ring names who calls; the verified ID must be that one
  if (expectId != null && expectId.replaceAll(RegExp(r'\D'), '') != peer.id) {
    await link.close();
    return;
  }
  // a device the user disconnected is ignored while it redials
  if (hub.ringIgnored(peer.id) || hub.ringIgnored(keyHex)) {
    await link.close();
    return;
  }
  final lookup = hub.contacts.lookup(peer.id, keyHex);
  final verdict = decideIncoming(
    lookup: lookup,
    keyHex: keyHex,
    id: peer.id,
    state: hub.access,
    ownKey: keyHex == hex(await hub.backend.identityPublic()),
    openQuestions: hub.questions.length,
    questionOpenForDevice: hub.questionOpenFor(keyHex, peer.id),
  );
  Future<void> refuse(String reason) async {
    try {
      await link.send(WirePacket.text('access:no:$reason'));
    } catch (_) {}
    hub.contacts.event(lookup.contact, HistoryKind.denied, reason, peer.id, keyHex);
    await Future<void>.delayed(const Duration(milliseconds: 50));
    await link.close();
  }

  if (verdict.kind == IncomingKind.deny) {
    await refuse(verdict.reason);
    return;
  }
  String level;
  if (verdict.kind == IncomingKind.allowNow) {
    level = verdict.level;
  } else {
    level = 'once';
    var cancelled = false;
    final q = IncomingQuestion(peer: peer, contact: lookup.contact, warnKeyChanged: verdict.warnKeyChanged);
    link.onAccess = (ins) {
      if (ins.toLowerCase().startsWith('access:cancel')) {
        // the caller gave up: the question and its notification go away now
        cancelled = true;
        q.expire();
      }
    };
    link.onDead = (_) => q.expire();
    try {
      await link.send(WirePacket.text('access:wait'));
    } catch (_) {
      return;
    }
    hub.addQuestion(q);
    final timer = Timer(hub.timings.question, q.expire);
    final answer = await q.answer.future;
    timer.cancel();
    hub.closeQuestion(q);
    link.onAccess = null;
    link.onDead = null;
    if (cancelled || link.dead) {
      await link.close();
      return;
    }
    switch (answer) {
      case null:
        await refuse('timeout');
        return;
      case QuestionAnswer.deny:
        hub.access.mute(keyHex, peer.id);
        await refuse('denied');
        return;
      case QuestionAnswer.block:
        final c = hub.contacts.record(id: peer.id, keyHex: keyHex, ownName: peer.ownName, kind: peer.kind);
        hub.contacts.setAccess(c, AccessLevel.blocked);
        hub.contacts.event(c, HistoryKind.blocked);
        await refuse('denied');
        return;
      case QuestionAnswer.allowOnce:
        level = 'once';
      case QuestionAnswer.always:
        level = 'always';
    }
    if (verdict.warnKeyChanged) {
      // the user accepted a new key: the old access of that device is gone
      hub.contacts.record(id: peer.id, keyHex: keyHex, ownName: peer.ownName, kind: peer.kind, acceptNewKey: true);
      hub.access.revoke(lookup.contact?.key ?? '');
    }
    if (level == 'always') {
      final c = hub.contacts.record(id: peer.id, keyHex: keyHex, ownName: peer.ownName, kind: peer.kind);
      hub.contacts.setAccess(c, AccessLevel.always);
      hub.contacts.event(c, HistoryKind.access, 'always');
    }
  }
  link.accessLevel = level;
  link.open = true; // ready before the ok leaves: the other side may send at once
  try {
    await link.send(WirePacket.text('access:ok:$level'));
  } catch (_) {
    await link.close();
    return;
  }
  DeskSession? session = hub.sessionForKey(keyHex);
  session ??= hub.sessionFor(peer.id);
  if (session != null && session.peerKey.isNotEmpty && session.peerKey != keyHex) session = null;
  session ??= hub.createSession(peer.id);
  await session.adoptSecured(link);
}
