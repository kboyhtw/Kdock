// Speed of the plain framing against the sealed channel on loopback, Dart VM (JIT, test runner), PC only.
// Prints a table; asserts nothing about the numbers. Run with LOOKIT_SPEED=1.
import 'dart:async';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/secure/dart_backend.dart';
import 'package:lookit/secure/secure_channel.dart';
import 'package:lookit/wire.dart';

import 'fake_pc.dart' show SocketPipe;

final _on = Platform.environment['LOOKIT_SPEED'] == '1' ? null : 'LOOKIT_SPEED not set';

Future<(Socket, Socket)> pair() async {
  final server = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
  final accepted = server.first;
  final a = await Socket.connect(InternetAddress.loopbackIPv4, server.port);
  final b = await accepted;
  await server.close();
  a.setOption(SocketOption.tcpNoDelay, true);
  b.setOption(SocketOption.tcpNoDelay, true);
  return (a, b);
}

void report(String mode, String what, int frames, int bytes, Duration t) {
  final s = t.inMicroseconds / 1e6;
  // ignore: avoid_print
  print('dart|$mode|$what|${(frames / s).toStringAsFixed(0)} frames/s|${(bytes / s / 1048576).toStringAsFixed(0)} MB/s|${s.toStringAsFixed(1)}s');
}

Future<void> plain(String what, int size, {int? count, int seconds = 3}) async {
  final (a, b) = await pair();
  final data = Uint8List(size);
  final r = Random(1);
  for (var i = 0; i < size; i++) {
    data[i] = r.nextInt(256);
  }
  final frame = WireCodec.encode(WirePacket.bytes('File:bench', data));
  final buf = FrameBuffer();
  var frames = 0, bytes = 0;
  final done = Completer<void>();
  b.listen((chunk) {
    for (final p in buf.add(chunk)) {
      frames++;
      bytes += p.data.length;
    }
  }, onDone: () => done.complete());
  final sw = Stopwatch()..start();
  var sent = 0;
  while (count != null ? sent < count : sw.elapsed.inSeconds < seconds) {
    a.add(frame);
    await a.flush();
    sent++;
  }
  await a.close();
  await done.future;
  sw.stop();
  report('plain', what, frames, bytes, sw.elapsed);
  b.destroy();
}

Future<void> sealed(String what, int size, {int? count, int seconds = 3}) async {
  final (a, b) = await pair();
  final backend = DartCryptoBackend();
  var frames = 0, bytes = 0;
  late SecureChannel rx;
  final tx = SecureChannel(pipe: SocketPipe(a), backend: backend, initiator: true, myId: '1111111111', myName: 'a', sendTimeout: const Duration(seconds: 60));
  rx = SecureChannel(pipe: SocketPipe(b), backend: backend, initiator: false, myId: '2222222222', myName: 'b', sendTimeout: const Duration(seconds: 60));
  rx.onPacket = (p) {
    frames++;
    bytes += p.data.length;
  };
  tx.onPacket = (_) {};
  tx.start();
  rx.start();
  await Future.wait([tx.established, rx.established]).timeout(const Duration(seconds: 20));
  final data = Uint8List(size);
  final r = Random(1);
  for (var i = 0; i < size; i++) {
    data[i] = r.nextInt(256);
  }
  final sw = Stopwatch()..start();
  var sent = 0;
  while (count != null ? sent < count : sw.elapsed.inSeconds < seconds) {
    await tx.send(WirePacket.bytes('File:bench', data));
    sent++;
  }
  final until = DateTime.now().add(const Duration(seconds: 30));
  while (frames < sent && DateTime.now().isBefore(until)) {
    await Future<void>.delayed(const Duration(milliseconds: 5));
  }
  sw.stop();
  report('sealed', what, frames, bytes, sw.elapsed);
  await tx.close();
  await rx.close();
}

void main() {
  test('plain framing and sealed channel on loopback', () async {
    for (final size in [30 * 1024, 200 * 1024, 2 * 1024 * 1024]) {
      await plain('frames ${size ~/ 1024} KB', size);
      await sealed('frames ${size ~/ 1024} KB', size);
    }
    await plain('file 128 MB in 64 KB chunks', 64 * 1024, count: 2048);
    await sealed('file 128 MB in 64 KB chunks', 64 * 1024, count: 2048);
  }, skip: _on, timeout: const Timeout(Duration(minutes: 5)));
}
