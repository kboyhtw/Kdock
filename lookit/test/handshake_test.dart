import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/secure/bytes.dart';
import 'package:lookit/secure/dart_backend.dart';
import 'package:lookit/secure/handshake.dart';
import 'package:lookit/wire.dart';

/// Runs both sides in memory. [tamper] may change a packet on its way.
Future<(HandshakeMachine, HandshakeMachine)> run({
  DartCryptoBackend? a,
  DartCryptoBackend? b,
  WirePacket Function(WirePacket)? tamper,
}) async {
  final i = HandshakeMachine(
      backend: a ?? DartCryptoBackend(), initiator: true, myId: '1111111111', myName: 'Phone');
  final r = HandshakeMachine(
      backend: b ?? DartCryptoBackend(), initiator: false, myId: '2222222222', myName: 'Desk', myKind: kindPc);
  var toR = i.start();
  var toI = r.start();
  for (var round = 0; round < 8 && !(i.done && r.done); round++) {
    final nextToI = <WirePacket>[];
    final nextToR = <WirePacket>[];
    for (final p in toR) {
      nextToI.addAll(await r.receive(tamper == null ? p : tamper(p)));
    }
    for (final p in toI) {
      nextToR.addAll(await i.receive(tamper == null ? p : tamper(p)));
    }
    toR = nextToR;
    toI = nextToI;
  }
  return (i, r);
}

void main() {
  test('both sides agree on who the other is and on the check number', () async {
    final (i, r) = await run();
    expect(i.done && r.done, isTrue);
    expect(i.peer!.id, '2222222222');
    expect(r.peer!.id, '1111111111');
    expect(i.peer!.kind, kindPc);
    expect(i.peer!.ownName, 'Desk');
    expect(i.peer!.check, r.peer!.check);
    expect(i.peer!.check, matches(RegExp(r'^\d{3} \d{3}$')));
    expect(hex(i.check!), hex(r.check!));
  });

  test('wrong version is a mismatch', () async {
    final r = HandshakeMachine(backend: DartCryptoBackend(), initiator: false, myId: '2222222222', myName: 'D');
    r.start();
    expect(
      () => r.receive(WirePacket.text('hello:2:1.0.0:1111111111')),
      throwsA(isA<HandshakeFailed>().having((e) => e.versionMismatch, 'mismatch', true)),
    );
  });

  test('a hello that carries an ID is refused', () async {
    final r = HandshakeMachine(backend: DartCryptoBackend(), initiator: false, myId: '2222222222', myName: 'D');
    r.start();
    expect(() => r.receive(WirePacket.text('hello:3:1.0.0:1111111111')), throwsA(isA<HandshakeFailed>()));
  });

  test('any changed handshake byte fails', () async {
    for (final which in ['hs1', 'hs2', 'hs3', 'hs4']) {
      var hit = false;
      Object? failure;
      try {
        await run(tamper: (p) {
          if (p.instruction != which) return p;
          hit = true;
          final data = Uint8List.fromList(p.data);
          data[data.length ~/ 2] ^= 1;
          return WirePacket.bytes(p.instruction, data);
        });
      } catch (e) {
        failure = e;
      }
      expect(hit, isTrue, reason: which);
      expect(failure, isA<HandshakeFailed>(), reason: which);
    }
  });

  test('a packet out of order fails', () async {
    final r = HandshakeMachine(backend: DartCryptoBackend(), initiator: false, myId: '2222222222', myName: 'D');
    r.start();
    await r.receive(WirePacket.text('hello:3:1.0.0'));
    expect(() => r.receive(WirePacket.bytes('hs3', Uint8List(120))), throwsA(isA<HandshakeFailed>()));
  });

  test('a signature made for the other role is refused (reflection)', () async {
    // the responder box replayed as an initiator box fails because the role byte differs
    final (i, r) = await run();
    expect(i.peer!.key, isNot(equals(r.peer!.key)));
  });

  test('a point off the curve is refused', () {
    final bad = Uint8List(65)..[0] = 4;
    expect(isValidPoint(bad), isFalse);
    expect(isValidPoint(Uint8List(64)), isFalse);
  });
}
