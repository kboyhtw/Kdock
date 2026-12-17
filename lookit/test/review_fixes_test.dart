import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/contacts.dart';
import 'package:lookit/desk_hub.dart';
import 'package:lookit/desk_session.dart' show Timings;
import 'package:lookit/incoming.dart';
import 'package:lookit/secure/dart_backend.dart';
import 'package:lookit/secure/handshake.dart';
import 'package:lookit/secure/secure_channel.dart';
import 'package:lookit/pipes.dart';
import 'package:lookit/storage_access.dart';
import 'package:lookit/wire.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'transfer_test.dart' show rig, until;

class AllFiles extends NoStorageAccess {
  const AllFiles();
  @override
  Future<bool> hasAllFiles() async => true;
}

class MemPipe implements Pipe {
  final StreamController<Uint8List> _in = StreamController<Uint8List>();
  MemPipe? other;
  bool hang = false;
  @override
  Stream<Uint8List> get incoming => _in.stream;
  @override
  Future<void> send(Uint8List bytes) async {
    if (hang) return Completer<void>().future;
    other!._in.add(Uint8List.fromList(bytes));
  }

  @override
  Future<void> close() async {
    if (!_in.isClosed) unawaited(_in.close());
  }
}

void main() {
  test('review 1: a permit id is not reused while open, and the answer fits the kind shown', () async {
    final r = await rig(storage: const AllFiles());
    try {
      final s = await r.connect();
      final pc = r.pc.conns.last;
      await pc.send(WirePacket.text('permit:a1:files'));
      await until(() => s.permit != null, why: 'question');
      await pc.send(WirePacket.text('permit:a1:share'));
      await pc.send(WirePacket.text('permit:a2:files'));
      await until(() => r.pc.received.length >= 2, why: 'both refused');
      expect(r.pc.received, containsAll(['permit-answer:a1:deny', 'permit-answer:a2:deny']));
      expect(s.permit!.kind, 'files');
      await s.answerPermit(true);
      expect(s.rights.files, isTrue);
      expect(s.rights.view, isFalse);
      expect(s.rights.control, isFalse);
    } finally {
      await r.close();
    }
  });

  test('review 2: a name with no key never keeps always/full when a key is attached', () async {
    SharedPreferences.setMockInitialValues({
      'lookit.contacts': jsonEncode([
        {'id': '1234567890', 'key': '', 'access': 'always', 'scope': 'storage'},
      ]),
    });
    final prefs = await SharedPreferences.getInstance();
    final b = ContactBook(prefs);
    final c = b.byId('1234567890')!;
    expect(c.access, AccessLevel.ask);
    expect(c.scope, FileScope.lookit);
    b.setAccess(c, AccessLevel.full);
    expect(c.access, AccessLevel.ask, reason: 'never trusted without a key');
    b.setAccess(c, AccessLevel.blocked);
    b.record(id: '1234567890', keyHex: 'aa' * 65, ownName: 'x', kind: 1);
    expect(b.byId('1234567890')!.access, AccessLevel.blocked, reason: 'blocked stays');
  });

  test('review 3: a ring whose fromId differs from the verified ID is dropped', () async {
    final r = await rig();
    try {
      await r.pc.ringPhone(r.hub, expectId: '9999999999');
      await Future<void>.delayed(const Duration(milliseconds: 500));
      expect(r.hub.questions, isEmpty);
      expect(r.hub.sessions, isEmpty);
      await r.pc.ringPhone(r.hub, expectId: r.pc.pcId);
      await until(() => r.hub.questions.isNotEmpty, why: 'the right ID gets a question');
      r.hub.questions.first.reply(QuestionAnswer.deny);
    } finally {
      await r.close();
    }
  });

  test('review 3b: a key that differs from the stored key of the contact is "changed"', () async {
    SharedPreferences.setMockInitialValues({});
    final b = ContactBook(await SharedPreferences.getInstance());
    b.record(id: '1234567890', keyHex: 'aa' * 65, ownName: 'x', kind: 1);
    expect(b.lookup('1234567890', 'bb' * 65).match, KeyMatch.keyChanged);
    expect(b.lookup('1111111111', 'aa' * 65).match, KeyMatch.idChanged);
  });

  test('review 4: after Disconnect an always contact is still ignored; our own dial clears it', () async {
    final r = await rig();
    try {
      final s = await r.connect();
      final c = r.hub.contacts.byKey(s.peerKey)!;
      r.hub.contacts.setAccess(c, AccessLevel.always);
      await s.disconnect(user: true);
      await r.pc.ringPhone(r.hub);
      await Future<void>.delayed(const Duration(milliseconds: 300));
      expect(r.hub.sessions, isEmpty, reason: 'always does not beat the ignore time');
      expect(r.hub.questions, isEmpty);
      final again = await r.hub.connect('127.0.0.1:${r.pc.port}');
      await until(() => again!.connected, why: 'our dial clears the ignore');
      expect(r.hub.ringIgnored(again!.peerId), isFalse);
    } finally {
      await r.close();
    }
  });

  test('review 5: packets right behind access:ok are held and handled in order (dialler and receiver)', () async {
    final r = await rig();
    try {
      r.pc.afterOk.addAll([WirePacket.text('msg:PC', 'one'), WirePacket.text('msg:PC', 'two')]);
      r.pc.accessReply = 'access:ok:once';
      final s = await r.connect();
      await until(() => s.messages.where((m) => !m.system).length >= 2, why: 'both messages');
      final texts = s.messages.where((m) => !m.system).map((m) => m.text).toList();
      expect(texts, ['one', 'two']);
      expect(s.connected, isTrue);

    } finally {
      await r.close();
    }
  });

  test('review 5b: the phone as receiver is ready before its ok leaves', () async {
    final r = await rig();
    try {
      final first = await r.connect();
      final c = r.hub.contacts.byKey(first.peerKey)!;
      r.hub.contacts.setAccess(c, AccessLevel.always);
      r.pc.afterOk.add(WirePacket.text('msg:PC', 'hello at once'));
      await r.pc.ringPhone(r.hub);
      await until(() => r.hub.sessions.any((x) => x.messages.any((m) => m.text == 'hello at once')), why: 'the message right after ok');
    } finally {
      await r.close();
    }
  });

  test('review 6: rights, including the storage choice, return after a dropped link, not after closing access or Disconnect', () async {
    final r = await rig(storage: const AllFiles());
    try {
      final s = await r.connect();
      s.scope = FileScope.storage;
      s.hostingFiles = true;
      r.pc.cutAll();
      await until(() => !s.connected, why: 'dropped');
      await until(() => s.connected, why: 'back');
      expect(s.rights.files, isTrue);
      expect(s.scope, FileScope.storage);
      s.hostingFiles = false;
      r.pc.cutAll();
      await until(() => !s.connected, why: 'dropped again');
      await until(() => s.connected, why: 'back again');
      expect(s.rights.files, isFalse, reason: 'the user closed access');
      s.scope = FileScope.storage;
      s.hostingFiles = true;
      await s.disconnect(user: true);
      final again = await r.hub.connect('127.0.0.1:${r.pc.port}');
      await until(() => again!.connected, why: 'new connect');
      expect(again!.rights.files, isFalse, reason: 'Disconnect forgets the grant');
      expect(again.scope, FileScope.lookit);
    } finally {
      await r.close();
    }
  });

  test('review 6b: Block ends the grant at once', () async {
    final r = await rig(storage: const AllFiles());
    try {
      final s = await r.connect();
      s.hostingFiles = true;
      final key = s.peerKey;
      await r.hub.blockContact(r.hub.contacts.byKey(key)!);
      expect(r.hub.access.grantFor(key), isNull);
      expect(r.hub.sessions, isEmpty);
    } finally {
      await r.close();
    }
  });

  test('review 7: a send that cannot finish closes the link; queued frames stay in order without a gap', () async {
    final a = MemPipe();
    final b = MemPipe();
    a.other = b;
    b.other = a;
    final i = SecureChannel(pipe: a, backend: DartCryptoBackend(), initiator: true, myId: '1111111111', myName: 'I', sendTimeout: const Duration(milliseconds: 300), myKind: kindPhone, product: 't');
    final rr = SecureChannel(pipe: b, backend: DartCryptoBackend(), initiator: false, myId: '2222222222', myName: 'R', sendTimeout: const Duration(milliseconds: 300), myKind: kindPc, product: 't');
    final got = <String>[];
    rr.onPacket = (p) => got.add(p.text);
    i.start();
    rr.start();
    await Future.wait([i.established, rr.established]);
    final sends = <Future<void>>[];
    for (var n = 0; n < 60; n++) {
      sends.add(i.send(WirePacket.text('msg:x', '$n')));
    }
    await Future.wait(sends);
    await until(() => got.length == 60, why: 'all frames');
    expect(got, List.generate(60, (n) => '$n'));
    var closed = false;
    i.onClosed = (_) => closed = true;
    a.hang = true;
    await expectLater(i.send(WirePacket.text('msg:x', 'stuck')), throwsA(anything));
    expect(i.dead, isTrue);
    expect(closed, isTrue);
  });

  test('review 8: when the PC offers its screen and the phone accepts, the phone is the viewer', () async {
    final r = await rig();
    try {
      final s = await r.connect();
      await r.pc.conns.last.send(WirePacket.text('permit:sh1:share'));
      await until(() => s.permit != null, why: 'question');
      await s.answerPermit(true);
      await until(() => r.pc.received.contains('permit-answer:sh1:allow'), why: 'allow sent');
      expect(s.viewing, isTrue);
      await r.pc.conns.last.send(WirePacket.text('access:rights:view'));
      await until(() => s.hostRights.view, why: 'view for us');
      expect(s.connected, isTrue);
    } finally {
      await r.close();
    }
  });

  test('review 9: a put id cannot be continued with only the basic right', () async {
    final r = await rig(storage: const AllFiles());
    try {
      final s = await r.connect();
      s.hostingFiles = true;
      final pc = r.pc.conns.last;
      await pc.send(WirePacket.text('files:put:P1', '${r.phone.path}\tx.bin\t10'));
      await until(() => s.transfers.any((t) => t.id == 'P1'), why: 'put accepted');
      s.hostingFiles = false;
      await pc.send(WirePacket.text('put:P1:0', 'abcde'));
      await Future<void>.delayed(const Duration(milliseconds: 300));
      expect(s.transfers.firstWhere((t) => t.id == 'P1').done, lessThan(5), reason: 'no bytes without the right');
    } finally {
      await r.close();
    }
  });

  test('review 10: id_taken answers back off instead of looping', () async {
    var attempts = 0;
    final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
    server.listen((req) async {
      if (!req.uri.path.endsWith('/api/events')) {
        req.response.statusCode = 404;
        await req.response.close();
        return;
      }
      final ws = await WebSocketTransformer.upgrade(req);
      ws.add(jsonEncode({'type': 'challenge', 'nonce': base64.encode(List<int>.filled(32, 7)), 'v': 3}));
      ws.listen((m) {
        attempts++;
        ws.add(jsonEncode({'type': 'error', 'error': 'id_taken'}));
      });
    });
    SharedPreferences.setMockInitialValues({});
    final prefs = await SharedPreferences.getInstance();
    final dir = Directory.systemTemp.createTempSync('lookit_srv');
    final hub = DeskHub(prefs, '9876543210', root: dir, timings: const Timings(eventsRetry: Duration(milliseconds: 100)));
    hub.server = '127.0.0.1:${server.port}';
    hub.start();
    await Future<void>.delayed(const Duration(seconds: 3));
    expect(attempts, greaterThan(1));
    expect(attempts, lessThan(8), reason: 'backed off');
    expect(hub.idChanged, isTrue);
    expect(hub.authFailures, greaterThan(1));
    hub.dispose();
    await server.close(force: true);
    dir.deleteSync(recursive: true);
  });

  test('review 11: tests never open the live server', () async {
    SharedPreferences.setMockInitialValues({});
    final prefs = await SharedPreferences.getInstance();
    final dir = Directory.systemTemp.createTempSync('lookit_live');
    final hub = DeskHub(prefs, '9876543210', root: dir);
    expect(hub.server, lookitServer);
    expect(hub.liveServerBlocked, isTrue);
    hub.start();
    await Future<void>.delayed(const Duration(milliseconds: 200));
    expect(hub.online, isFalse);
    hub.dispose();
    dir.deleteSync(recursive: true);
  });
}
