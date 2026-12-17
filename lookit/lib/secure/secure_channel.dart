import 'dart:async';
import '../diag.dart';
import 'dart:typed_data';

import '../pipes.dart';
import '../wire.dart';
import 'crypto_backend.dart';
import 'frames.dart';
import 'handshake.dart';

class LinkLost implements Exception {
  const LinkLost();
  @override
  String toString() => 'The link was lost.';
}

Uint8List frameNonce(int counter) {
  final nonce = Uint8List(12);
  ByteData.sublistView(nonce).setUint64(4, counter, Endian.big);
  return nonce;
}

/// A pipe with the Lookit handshake and sealed frames. Only after [established] completes does
/// it hand packets to [onPacket], and then only those of the verified peer. Anything wrong
/// (a changed, repeated, reordered, missing or plain frame) closes the link without a word.
class SecureChannel {
  SecureChannel({
    required this.pipe,
    required this.backend,
    required this.initiator,
    required this.myId,
    required this.myName,
    required this.sendTimeout,
    this.myKind = kindPhone,
    this.product = '1.0.0',
    HandshakeMachine? machine,
  }) {
    _machine = machine ??
        HandshakeMachine(
          backend: backend,
          initiator: initiator,
          myId: myId,
          myName: myName,
          myKind: myKind,
          product: product,
        );
  }

  final Pipe pipe;
  final CryptoBackend backend;
  final bool initiator;
  final String myId;
  final String myName;
  final int myKind;
  final String product;
  final Duration sendTimeout;

  late final HandshakeMachine _machine;
  final FrameSplitter _frames = FrameSplitter(limit: handshakeFrameLimit);
  final Completer<PeerIdentity> _established = Completer<PeerIdentity>();
  final Completer<void> _deadSignal = Completer<void>();
  StreamSubscription<Uint8List>? _sub;
  Future<void> _queue = Future<void>.value();
  bool _pumping = false;

  // Flow control: stop reading the socket while we are behind, so TCP slows the sender
  // instead of hundreds of MB piling up in memory.
  static const int _highWater = 8 * 1024 * 1024;
  static const int _lowWater = 2 * 1024 * 1024;
  bool _socketPaused = false;
  bool _readerFull = false;

  /// The reader sets this while it is behind (for example, writing a big file).
  set readerFull(bool value) {
    if (_readerFull == value) return;
    _readerFull = value;
    _flow();
  }

  void _flow({bool drained = false}) {
    final sub = _sub;
    if (sub == null || dead) return;
    final buffered = _frames.buffered;
    if (!_socketPaused && (_readerFull || buffered > _highWater)) {
      _socketPaused = true;
      Diag.log('flow: pause at $buffered bytes${_readerFull ? ' (reader busy)' : ''}');
      sub.pause();
    } else if (_socketPaused && !_readerFull && (buffered < _lowWater || drained)) {
      _socketPaused = false;
      Diag.log('flow: resume at $buffered bytes');
      sub.resume();
    }
  }
  int _sendCounter = 0;
  int _receiveCounter = 0;

  /// Called in order for every packet of the verified peer.
  void Function(WirePacket packet)? onPacket;

  /// Called once, when the link ends for any reason.
  void Function(Object? why)? onClosed;

  bool dead = false;
  bool get ready => _machine.done;
  PeerIdentity? get peer => _machine.peer;
  int lastRx = DateTime.now().millisecondsSinceEpoch;
  final List<WirePacket> early = [];

  /// Completes with the verified peer, or with an error (and the link is closed).
  Future<PeerIdentity> get established => _established.future;

  void start() {
    unawaited(_established.future.then<void>((_) {}, onError: (Object _) {}));
    _sub = pipe.incoming.listen(_onBytes, onDone: () => _died(), onError: (Object ex) => _died(ex));
    for (final packet in _machine.start()) {
      unawaited(_writePlain(packet).catchError((Object _) {}));
    }
  }

  void _onBytes(Uint8List bytes) {
    lastRx = DateTime.now().millisecondsSinceEpoch;
    if (dead) return;
    _frames.add(bytes);
    _flow();
    unawaited(_pump());
  }

  Future<void> _pump() async {
    if (_pumping) return;
    _pumping = true;
    try {
      while (!dead) {
        _frames.limit = _machine.done ? sealedFrameLimit : handshakeFrameLimit;
        final payload = _frames.take();
        if (payload == null) {
          _flow(drained: true);
          break;
        }
        if (!_machine.done) {
          final answers = await _machine.receive(WirePayload.decodePayload(payload));
          for (final packet in answers) {
            await _writePlain(packet);
          }
          if (_machine.done && !_established.isCompleted) _established.complete(_machine.peer);
        } else {
          final plain = await backend.open(_machine.receiveKey!, frameNonce(_receiveCounter), payload);
          if (plain == null) throw const FormatException('Frame did not verify.');
          _receiveCounter++;
          lastRx = DateTime.now().millisecondsSinceEpoch;
          _flow();
          final packet = WirePayload.decodePayload(plain);
          if (!diagIsChunk(packet.instruction)) Diag.log('rx #$_receiveCounter ${Diag.short(packet.instruction)}');
          final target = onPacket;
          if (target != null) {
            target(packet);
          } else {
            early.add(packet);
          }
        }
      }
    } catch (ex) {
      _died(ex);
      unawaited(pipe.close());
    } finally {
      _pumping = false;
    }
  }

  Future<void> _writePlain(WirePacket packet) {
    final payload = WirePayload.encodePayload(packet, headroom: 4);
    ByteData.sublistView(payload).setInt32(0, payload.length - 4, Endian.little);
    return _enqueue(() => pipe.send(payload));
  }

  /// Seals and sends. The sealing and the write sit in one queue entry, so the counter order
  /// is the order on the wire.
  Future<void> send(WirePacket packet) {
    if (dead) return Future<void>.error(const LinkLost());
    if (!_machine.done) return Future<void>.error(StateError('Not ready.'));
    final plain = WirePayload.encodePayload(packet);
    if (plain.length > WireCodec.maximumPayload) {
      return Future<void>.error(StateError('Packet too large.'));
    }
    if (!diagIsChunk(packet.instruction)) Diag.log('tx ${Diag.short(packet.instruction)}');
    return _enqueue(() async {
      var sealed = await backend.seal(_machine.sendKey!, frameNonce(_sendCounter), plain, headroom: 4);
      _sendCounter++;
      // Bytes back from an Android platform channel can be read-only: copy only then.
      try {
        ByteData.sublistView(sealed).setInt32(0, sealed.length - 4, Endian.little);
      } on UnsupportedError {
        sealed = Uint8List.fromList(sealed);
        ByteData.sublistView(sealed).setInt32(0, sealed.length - 4, Endian.little);
      }
      await pipe.send(sealed);
    });
  }

  Future<void> _enqueue(Future<void> Function() job) {
    final done = Completer<void>();
    _queue = _queue.then((_) async {
      if (dead) {
        done.completeError(const LinkLost());
        return;
      }
      try {
        await Future.any<void>([job().timeout(sendTimeout), _deadSignal.future]);
        if (dead && !done.isCompleted) throw const LinkLost();
        if (!done.isCompleted) done.complete();
      } catch (ex) {
        if (!done.isCompleted) done.completeError(ex);
        _died(ex);
        unawaited(pipe.close());
      }
    });
    return done.future;
  }

  void _died([Object? why]) {
    if (dead) return;
    Diag.log('channel died: $why');
    dead = true;
    if (!_deadSignal.isCompleted) _deadSignal.complete();
    if (!_established.isCompleted) {
      _established.completeError(why is HandshakeFailed ? why : (why ?? const LinkLost()));
    }
    final cb = onClosed;
    onClosed = null;
    cb?.call(why);
    unawaited(_release());
  }

  Future<void> _release() async {
    final send = _machine.sendKey;
    final receive = _machine.receiveKey;
    try {
      if (send != null) await backend.releaseKey(send);
      if (receive != null) await backend.releaseKey(receive);
    } catch (_) {}
  }

  Future<void> close() async {
    final was = dead;
    if (!was) Diag.log('channel closed here by ${Diag.caller()}');
    dead = true;
    onClosed = null;
    onPacket = null;
    if (!_deadSignal.isCompleted) _deadSignal.complete();
    if (!_established.isCompleted) _established.completeError(const LinkLost());
    try {
      await _sub?.cancel();
    } catch (_) {}
    if (!was) {
      try {
        await pipe.close();
      } catch (_) {}
      unawaited(_release());
    }
  }
}
