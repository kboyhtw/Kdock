import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/access_gate.dart';
import 'package:lookit/contacts.dart';
import 'package:lookit/secure/dart_backend.dart';
import 'package:lookit/server_auth.dart';
import 'package:lookit/transfer.dart';
import 'package:lookit/wire.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'fake_pc.dart';
import 'review2_test.dart' show LowSpace;
import 'storage_scope_test.dart' show TestStorage;
import 'transfer_test.dart' show rig;

void main() {
  group('server sign-in message', () {
    final nonce = Uint8List.fromList(List<int>.generate(32, (i) => i));
    String challenge({int v = 3, Uint8List? n, String type = 'challenge'}) =>
        jsonEncode({'type': type, 'v': v, 'nonce': base64Encode(n ?? nonce)});

    test('a good challenge is read', () {
      expect(parseChallenge(challenge()), nonce);
    });

    test('wrong version, wrong type, short nonce and junk are refused', () {
      expect(parseChallenge(challenge(v: 2)), isNull);
      expect(parseChallenge(challenge(v: 4)), isNull);
      expect(parseChallenge(challenge(type: 'hello')), isNull);
      expect(parseChallenge(challenge(n: Uint8List(16))), isNull);
      expect(parseChallenge(challenge(n: Uint8List(33))), isNull);
      expect(parseChallenge('not json'), isNull);
      expect(parseChallenge('[]'), isNull);
      expect(parseChallenge('{"type":"challenge","v":3,"nonce":5}'), isNull);
    });

    test('the signature is bound to the nonce, the ID and the host', () async {
      final backend = DartCryptoBackend();
      final pub = await backend.identityPublic();
      final msg = jsonDecode(await createAuth(backend, nonce, '9876543210', 'Server.Example.com:443')) as Map;
      expect(msg['type'], 'auth');
      expect(msg['v'], 3);
      expect(msg['id'], '9876543210');
      expect(msg['host'], 'server.example.com');
      expect(base64Decode(msg['key'] as String), pub);
      final sig = base64Decode(msg['sig'] as String);
      bool ok(Uint8List n, String id, String host) => verifySignature(pub, signedBytes(n, id, host), Uint8List.fromList(sig));
      expect(ok(nonce, '9876543210', 'server.example.com'), isTrue);
      expect(ok(nonce, '9876543210', 'SERVER.example.com:8080'), isTrue, reason: 'case and port do not matter');
      final other = Uint8List.fromList(nonce)..[0] ^= 1;
      expect(ok(other, '9876543210', 'server.example.com'), isFalse, reason: 'another nonce');
      expect(ok(nonce, '9876543211', 'server.example.com'), isFalse, reason: 'another ID');
      expect(ok(nonce, '9876543210', 'evil.example.com'), isFalse, reason: 'another host');
    });
    // tests/vectors/v3.json holds no server sign-in data (only the device handshake), so there is no
    // known answer from the C# side to compare with here.
  });

  group('contacts', () {
    test('migration from the old lists: names are kept, old trust is cleared', () async {
      SharedPreferences.setMockInitialValues({
        'lookit.favorites': ['1234567890\tOffice PC'],
        'lookit.recent': ['1234567890\tOffice PC', '5550001111\t', 'junk'],
        'lookit.trusted': ['1234567890'],
        'lookit.control': ['1234567890'],
      });
      final prefs = await SharedPreferences.getInstance();
      final book = ContactBook(prefs);
      expect(book.all.map((c) => c.id), ['1234567890', '5550001111']);
      final office = book.byId('1234567890')!;
      expect(office.name, 'Office PC');
      expect(office.favorite, isTrue);
      expect(office.hasKey, isFalse, reason: 'no key yet: it can never match by key');
      for (final c in book.all) {
        expect(c.access, AccessLevel.ask, reason: 'trust is not carried over');
        expect(c.scope, FileScope.lookit);
      }
      expect(prefs.containsKey('lookit.trusted'), isFalse);
      expect(prefs.containsKey('lookit.control'), isFalse);
      // the first key from the old name never inherits trust either
      final key = List.filled(65, 'ab').join();
      final c = book.record(id: '1234567890', keyHex: key, ownName: 'x', kind: 0);
      expect(c.access, AccessLevel.ask);
      expect(c.name, 'Office PC');
    });
  });

  group('grants', () {
    test('a grant is kept for 10 minutes after the link drops, then it is gone', () {
      var now = DateTime(2026, 1, 1, 12);
      final state = AccessState(now: () => now);
      state.allow('key', 'once', const Rights(files: true), FileScope.lookit);
      state.linkDropped('key');
      now = now.add(const Duration(minutes: 9, seconds: 59));
      expect(state.grantFor('key'), isNotNull, reason: 'just under 10 minutes');
      now = now.add(const Duration(seconds: 2));
      expect(state.grantFor('key'), isNull, reason: 'over 10 minutes');
      // a grant on a live link never lapses
      state.allow('live', 'once', const Rights(files: true), FileScope.lookit);
      now = now.add(const Duration(hours: 3));
      expect(state.grantFor('live'), isNotNull);
    });
  });

  group('save to and space', () {
    test('a file can be saved to a chosen folder on the phone', () async {
      final r = await rig(storage: TestStorage([]));
      try {
        final data = List<int>.generate(3000, (i) => i % 251);
        r.pc.fileFor('pic.bin').writeAsBytesSync(data);
        final s = await r.connect();
        final dest = Directory('${r.phone.path}${Platform.pathSeparator}Saved')..createSync();
        final file = RemoteFile(path: '${FakePc.share}\\pic.bin', name: 'pic.bin', isFolder: false, size: data.length);
        final t = (await s.download(file, intoFolder: dest.path))!;
        await t.finished.timeout(const Duration(seconds: 20));
        expect(t.state, TransferState.done);
        expect(File(t.savedPath!).parent.path, dest.path);
        expect(File(t.savedPath!).readAsBytesSync(), data);
        expect(r.hub.saveFolder, dest.path, reason: 'the choice is remembered');
      } finally {
        await r.close();
      }
    });

    test('not enough space: a plain message and nothing is started', () async {
      final r = await rig(storage: LowSpace());
      try {
        r.pc.fileFor('big.bin').writeAsBytesSync(List.filled(5000, 1));
        final s = await r.connect();
        final file = RemoteFile(path: '${FakePc.share}\\big.bin', name: 'big.bin', isFolder: false, size: 5000);
        final t = await s.download(file);
        expect(t, isNull);
        expect(s.messages.any((m) => m.text == 'Not enough space on the phone for big.bin.'), isTrue);
        expect(s.transfers, isEmpty);
        expect(r.pc.getOffsets, isEmpty, reason: 'the PC was never asked for the file');
      } finally {
        await r.close();
      }
    });
  });
}
