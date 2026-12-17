import 'dart:async';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/pipes.dart';
import 'package:lookit/secure/crypto_backend.dart';
import 'package:lookit/secure/dart_backend.dart';
import 'package:lookit/secure/frames.dart';
import 'package:lookit/secure/handshake.dart';
import 'package:lookit/secure/secure_channel.dart';
import 'package:lookit/wire.dart';

/// A phone whose decrypt is slow, as over the Android platform channel.
class SlowBackend extends DartCryptoBackend {
  @override
  Future<Uint8List?> open(CipherKey key, Uint8List nonce, Uint8List sealed) async {
    await Future<void>.delayed(const Duration(milliseconds: 1));
    return super.open(key, nonce, sealed);
  }
}

/// Like a socket: the reader can pause it, and we count how often it did.
class FlowPipe implements Pipe {
  FlowPipe() {
    _in = StreamController<Uint8List>(onPause: () => pauses++);
  }
  late final StreamController<Uint8List> _in;
  FlowPipe? other;
  int pauses = 0;
  bool get paused => _in.isPaused;
  @override
  Stream<Uint8List> get incoming => _in.stream;
  @override
  Future<void> send(Uint8List bytes) async => other!._in.add(Uint8List.fromList(bytes));
  @override
  Future<void> close() async {
    if (!_in.isClosed) unawaited(_in.close());
  }
}

Future<(SecureChannel, SecureChannel, FlowPipe)> _pair() async {
  final a = FlowPipe();
  final b = FlowPipe();
  a.other = b;
  b.other = a;
  final phone = SecureChannel(pipe: a, backend: SlowBackend(), initiator: true, myId: '1111111111', myName: 'P', sendTimeout: const Duration(seconds: 5), myKind: kindPhone, product: 't');
  final pc = SecureChannel(pipe: b, backend: DartCryptoBackend(), initiator: false, myId: '2222222222', myName: 'D', sendTimeout: const Duration(seconds: 5), myKind: kindPc, product: 't');
  phone.onPacket = (_) {};
  pc.onPacket = (_) {};
  phone.start();
  pc.start();
  await Future.wait([phone.established, pc.established]);
  return (phone, pc, a);
}

void main() {
  test('a fast sender is held back when the phone cannot keep up, and every piece arrives in order', () async {
    final (phone, pc, phonePipe) = await _pair();
    final got = <String>[];
    phone.onPacket = (p) => got.add(p.instruction);
    final chunk = Uint8List(64 * 1024);
    const count = 160; // about 10 MB, far past the 8 MB mark
    for (var i = 0; i < count; i++) {
      unawaited(pc.send(WirePacket.bytes('File:d1:big.zip:${count * chunk.length}:${i * chunk.length}', chunk)));
    }
    for (var n = 0; n < 3000 && got.length < count; n++) {
      await Future<void>.delayed(const Duration(milliseconds: 5));
    }
    expect(phone.dead, isFalse);
    expect(got.length, count);
    expect(got.last, 'File:d1:big.zip:${count * chunk.length}:${(count - 1) * chunk.length}');
    expect(phonePipe.pauses, greaterThan(0));
    expect(phonePipe.paused, isFalse);
  }, timeout: const Timeout(Duration(seconds: 60)));

  test('a busy reader pauses the socket until it has caught up', () async {
    final (phone, pc, phonePipe) = await _pair();
    final got = <String>[];
    phone.onPacket = (p) => got.add(p.instruction);
    phone.readerFull = true;
    expect(phonePipe.paused, isTrue);
    await pc.send(WirePacket.text('hello'));
    await Future<void>.delayed(const Duration(milliseconds: 50));
    expect(got, isEmpty);
    phone.readerFull = false;
    for (var n = 0; n < 100 && got.isEmpty; n++) {
      await Future<void>.delayed(const Duration(milliseconds: 5));
    }
    expect(got, ['hello']);
    expect(phonePipe.paused, isFalse);
  });

  test('frame buffer grows with room to spare, so a long backlog is not copied on every read', () {
    final f = FrameSplitter();
    f.limit = 1 << 20;
    final frame = Uint8List(4 + 1000);
    ByteData.sublistView(frame).setInt32(0, 1000, Endian.little);
    for (var i = 0; i < 2000; i++) {
      f.add(frame);
    }
    var n = 0;
    while (f.take() != null) {
      n++;
    }
    expect(n, 2000);
    expect(f.buffered, 0);
  });
}
