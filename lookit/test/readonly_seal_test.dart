import 'dart:async';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/pipes.dart';
import 'package:lookit/secure/crypto_backend.dart';
import 'package:lookit/secure/dart_backend.dart';
import 'package:lookit/secure/handshake.dart';
import 'package:lookit/secure/secure_channel.dart';
import 'package:lookit/wire.dart';

/// Bytes that come back over an Android platform channel may be read-only.
class ReadOnlyBackend extends DartCryptoBackend {
  @override
  Future<Uint8List> seal(CipherKey key, Uint8List nonce, Uint8List plain, {int headroom = 0}) async =>
      (await super.seal(key, nonce, plain, headroom: headroom)).asUnmodifiableView();

  @override
  Future<Uint8List?> open(CipherKey key, Uint8List nonce, Uint8List sealed) async {
    final plain = await super.open(key, nonce, sealed);
    return plain == null ? null : plain.asUnmodifiableView();
  }
}

class MemPipe implements Pipe {
  final StreamController<Uint8List> _in = StreamController<Uint8List>();
  MemPipe? other;
  @override
  Stream<Uint8List> get incoming => _in.stream;
  @override
  Future<void> send(Uint8List bytes) async => other!._in.add(Uint8List.fromList(bytes));
  @override
  Future<void> close() async {
    if (!_in.isClosed) unawaited(_in.close());
  }
}

void main() {
  test('sealed bytes that are read-only still go out (Android platform channel)', () async {
    final a = MemPipe();
    final b = MemPipe();
    a.other = b;
    b.other = a;
    final phone = SecureChannel(pipe: a, backend: ReadOnlyBackend(), initiator: true, myId: '1111111111', myName: 'P', sendTimeout: const Duration(seconds: 2), myKind: kindPhone, product: 't');
    final pc = SecureChannel(pipe: b, backend: DartCryptoBackend(), initiator: false, myId: '2222222222', myName: 'D', sendTimeout: const Duration(seconds: 2), myKind: kindPc, product: 't');
    final atPc = <String>[];
    final atPhone = <String>[];
    pc.onPacket = (p) => atPc.add(p.instruction);
    phone.onPacket = (p) => atPhone.add(p.instruction);
    phone.start();
    pc.start();
    await Future.wait([phone.established, pc.established]);
    await pc.send(WirePacket.text('access:ok:once'));
    await phone.send(WirePacket.text('permit:r1:files'));
    await phone.send(WirePacket.text('permit:r2:watch'));
    for (var n = 0; n < 100 && atPc.length < 2; n++) {
      await Future<void>.delayed(const Duration(milliseconds: 10));
    }
    expect(phone.dead, isFalse);
    expect(atPhone, ['access:ok:once']);
    expect(atPc, ['permit:r1:files', 'permit:r2:watch']);
  });
}
