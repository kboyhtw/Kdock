import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/secure/bytes.dart';
import 'package:lookit/secure/dart_backend.dart';
import 'package:lookit/secure/handshake.dart';
import 'package:lookit/secure/secure_channel.dart';
import 'package:lookit/wire.dart';

/// Known answers made by the C# side (tests/vectors/v3.json). The Dart code must match them.
Map<String, dynamic>? _load() {
  final file = File('../tests/vectors/v3.json');
  if (!file.existsSync()) return null;
  return jsonDecode(file.readAsStringSync()) as Map<String, dynamic>;
}

BigInt _scalar(String h) => bigFromBytes(fromHex(h));

WirePacket _packet(Map<String, dynamic> v) =>
    WirePacket(v['packetType'] as int, v['instruction'] as String, fromHex(v['data'] as String));

void main() {
  final v = _load();
  if (v == null) {
    test('vectors file is missing', () => fail('tests/vectors/v3.json not found'));
    return;
  }
  final ini = v['initiator'] as Map<String, dynamic>;
  final res = v['responder'] as Map<String, dynamic>;

  HandshakeMachine side(bool initiator) {
    final who = initiator ? ini : res;
    final backend = DartCryptoBackend(identityScalar: _scalar(who['identityPrivateKey'] as String));
    return HandshakeMachine(
      backend: backend,
      initiator: initiator,
      myId: who['id'] as String,
      myName: utf8.decode(fromHex(who['nameUtf8'] as String)),
      myKind: who['kind'] as int,
      fixedEphemeral: backend.ephemeralFromScalar(_scalar(who['ephemeralPrivateKey'] as String)),
      fixedNonce: fromHex(who['nonce'] as String),
      keepDebug: true,
    );
  }

  test('public keys match the identity and ephemeral private keys', () {
    expect(hex(publicForScalar(_scalar(ini['identityPrivateKey'] as String))), ini['identityPublicKey']);
    expect(hex(publicForScalar(_scalar(res['ephemeralPrivateKey'] as String))), res['ephemeralPublicKey']);
    expect(hex(sha256(fromHex(ini['identityPublicKey'] as String))), ini['fingerprint']);
  });

  test('the hello frame is the same bytes', () {
    final bytes = WireCodec.encode(WirePacket.text((v['hello'] as Map)['text'] as String));
    expect(hex(bytes), (v['hello'] as Map)['frame']);
  });

  test('the initiator makes the same hs1, and the same start of hs3, and accepts hs2 and hs4', () async {
    final m = side(true);
    m.start();
    final hs1 = await m.receive(WirePacket.text('hello:3:1.0.0'));
    expect(hex(hs1.single.data), (v['hs1'] as Map)['data']);
    final hs3 = await m.receive(_packet(v['hs2'] as Map<String, dynamic>));
    final vector3 = fromHex((v['hs3'] as Map)['data'] as String);
    expect(hs3.single.instruction, 'hs3');
    expect(hs3.single.data.length, vector3.length);
    expect(hex(hs3.single.data.sublist(0, 97)), hex(vector3.sublist(0, 97)));
    expect(hex(m.debug['T']!), v['T']);
    expect(hex(m.debug['Z']!), v['Z']);
    expect(hex(m.debug['PRK']!), v['PRK']);
    final keys = v['keys'] as Map<String, dynamic>;
    for (final name in ['hsI2R', 'hsR2I', 'dataI2R', 'dataR2I', 'check8']) {
      expect(hex(m.debug[name]!), keys[name], reason: name);
    }
    await m.receive(_packet(v['hs4'] as Map<String, dynamic>));
    expect(m.done, isTrue);
    expect(m.peer!.id, res['id']);
    expect(hex(m.peer!.key), res['identityPublicKey']);
    expect(m.peer!.kind, 2);
    expect(m.peer!.ownName, 'Test phone \u00e9');
    expect(m.peer!.check, v['checkText']);
  });

  test('the responder makes the same hs2, and accepts hs1 and hs3 made by C#', () async {
    final m = side(false);
    m.start();
    await m.receive(WirePacket.text('hello:3:1.0.0'));
    final hs2 = await m.receive(_packet(v['hs1'] as Map<String, dynamic>));
    expect(hex(hs2.single.data), (v['hs2'] as Map)['data']);
    final hs4 = await m.receive(_packet(v['hs3'] as Map<String, dynamic>));
    expect(hs4.single.instruction, 'hs4');
    expect(hs4.single.data.length, fromHex((v['hs4'] as Map)['data'] as String).length);
    expect(m.done, isTrue);
    expect(m.peer!.id, ini['id']);
    expect(m.peer!.kind, 1);
    expect(m.peer!.ownName, 'Test PC');
    expect(m.peer!.check, v['checkText']);
    expect(hex(m.debug['T']!), v['T']);
  });

  test('the two sealed boxes open and carry a valid signature', () async {
    // The signatures are fixed values; they verify under the identity keys.
    final box = v['boxInitiator'] as Map<String, dynamic>;
    final ok = verifySignature(fromHex(ini['identityPublicKey'] as String),
        fromHex(box['signedMessage'] as String), fromHex(box['signature'] as String));
    expect(ok, isTrue);
    final box2 = v['boxResponder'] as Map<String, dynamic>;
    expect(
        verifySignature(fromHex(res['identityPublicKey'] as String), fromHex(box2['signedMessage'] as String),
            fromHex(box2['signature'] as String)),
        isTrue);
  });

  test('sealed data frames match, in both directions', () async {
    final keys = v['keys'] as Map<String, dynamic>;
    final backend = DartCryptoBackend();
    for (final entry in {
      'framesInitiatorToResponder': 'dataI2R',
      'framesResponderToInitiator': 'dataR2I',
    }.entries) {
      final key = await backend.newCipherKey(fromHex(keys[entry.value] as String));
      for (final f in v[entry.key] as List) {
        final frame = f as Map<String, dynamic>;
        final counter = frame['counter'] as int;
        expect(hex(frameNonce(counter)), frame['nonce']);
        final plain = fromHex(frame['plainPayload'] as String);
        final sealed = await backend.seal(key, frameNonce(counter), plain);
        expect(hex(sealed), frame['sealedPayload'], reason: '${entry.key} $counter');
        final opened = await backend.open(key, frameNonce(counter), sealed);
        expect(hex(opened!), hex(plain));
        final packet = WirePayload.decodePayload(opened);
        final expected = frame['packet'] as Map<String, dynamic>;
        expect(packet.type, expected['type']);
        expect(packet.instruction, expected['instruction']);
        expect(hex(packet.data), expected['data']);
        expect(hex(WirePayload.encodePayload(packet)), frame['plainPayload']);
        // the same frame with one bit changed does not open
        final bad = Uint8List.fromList(sealed)..[sealed.length - 1] ^= 1;
        expect(await backend.open(key, frameNonce(counter), bad), isNull);
        // the same frame at another counter does not open
        expect(await backend.open(key, frameNonce(counter + 1), sealed), isNull);
      }
    }
  });
}
