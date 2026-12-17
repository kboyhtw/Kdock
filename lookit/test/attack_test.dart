import 'dart:async';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/contacts.dart';
import 'package:lookit/incoming.dart';
import 'package:lookit/pipes.dart';
import 'package:lookit/secure/dart_backend.dart';
import 'package:lookit/secure/handshake.dart';
import 'package:lookit/secure/secure_channel.dart';
import 'package:lookit/wire.dart';

import 'transfer_test.dart' show rig, until;

/// A pipe in memory. [tap] may change, repeat, drop or reorder what is sent.
class TapPipe implements Pipe {
  final StreamController<Uint8List> _in = StreamController<Uint8List>();
  TapPipe? other;
  List<Uint8List> Function(Uint8List frame)? tap;
  @override
  Stream<Uint8List> get incoming => _in.stream;
  @override
  Future<void> send(Uint8List bytes) async {
    final out = tap == null ? [bytes] : tap!(bytes);
    for (final f in out) {
      if (!other!._in.isClosed) other!._in.add(Uint8List.fromList(f));
    }
  }

  void inject(Uint8List bytes) => _in.add(bytes);

  @override
  Future<void> close() async {
    if (!_in.isClosed) unawaited(_in.close());
  }
}

class Pair {
  late TapPipe a = TapPipe();
  late TapPipe b = TapPipe();
  late SecureChannel i;
  late SecureChannel r;
  final List<String> got = [];
  bool rClosed = false;
  Pair() {
    a.other = b;
    b.other = a;
    i = SecureChannel(pipe: a, backend: DartCryptoBackend(), initiator: true, myId: '1111111111', myName: 'I', sendTimeout: const Duration(seconds: 2), myKind: kindPhone, product: 't');
    r = SecureChannel(pipe: b, backend: DartCryptoBackend(), initiator: false, myId: '2222222222', myName: 'R', sendTimeout: const Duration(seconds: 2), myKind: kindPc, product: 't');
    r.onPacket = (p) => got.add(p.text);
    r.onClosed = (_) => rClosed = true;
  }

  Future<void> up() async {
    i.start();
    r.start();
    await Future.wait([i.established, r.established]);
  }
}

void main() {
  test('a middleman with his own keys gives the two sides different check numbers', () async {
    final ia = TapPipe(), mra = TapPipe(), mib = TapPipe(), rb = TapPipe();
    ia.other = mra;
    mra.other = ia;
    mib.other = rb;
    rb.other = mib;
    SecureChannel make(TapPipe pipe, bool init, String id) => SecureChannel(
        pipe: pipe, backend: DartCryptoBackend(), initiator: init, myId: id, myName: id, sendTimeout: const Duration(seconds: 2), myKind: kindPc, product: 't');
    final i = make(ia, true, '1111111111');
    final mr = make(mra, false, '3333333333');
    final mi = make(mib, true, '3333333333');
    final r = make(rb, false, '2222222222');
    mr.onPacket = (p) => mi.send(p);
    mi.onPacket = (p) => mr.send(p);
    for (final c in [i, mr, mi, r]) {
      c.start();
    }
    final a = await i.established;
    final b = await r.established;
    expect(a.check, isNot(b.check), reason: 'the user would see two different numbers');
  });

  test('an altered frame closes the link', () async {
    final p = Pair();
    await p.up();
    p.a.tap = (f) {
      final c = Uint8List.fromList(f);
      c[c.length - 3] ^= 1;
      return [c];
    };
    await p.i.send(WirePacket.text('msg:x', 'hi'));
    await until(() => p.rClosed, why: 'closed');
    expect(p.got, isEmpty);
  });

  test('a repeated frame closes the link', () async {
    final p = Pair();
    await p.up();
    p.a.tap = (f) => [f, f];
    await p.i.send(WirePacket.text('msg:x', 'one'));
    await until(() => p.rClosed, why: 'closed');
    expect(p.got, ['one'], reason: 'the first copy only');
  });

  test('swapped frames close the link', () async {
    final p = Pair();
    await p.up();
    final held = <Uint8List>[];
    p.a.tap = (f) {
      if (held.isEmpty) {
        held.add(f);
        return [];
      }
      return [f, held.removeLast()];
    };
    unawaited(p.i.send(WirePacket.text('msg:x', 'one')));
    await p.i.send(WirePacket.text('msg:x', 'two'));
    await until(() => p.rClosed, why: 'closed');
    expect(p.got, isEmpty);
  });

  test('a dropped frame closes the link at the next one', () async {
    final p = Pair();
    await p.up();
    var n = 0;
    p.a.tap = (f) => n++ == 0 ? [] : [f];
    await p.i.send(WirePacket.text('msg:x', 'lost'));
    await p.i.send(WirePacket.text('msg:x', 'next'));
    await until(() => p.rClosed, why: 'closed');
    expect(p.got, isEmpty);
  });

  test('a plain, unsealed frame closes the link', () async {
    final p = Pair();
    await p.up();
    p.a.inject(Uint8List(0));
    p.b.inject(WireCodec.encode(WirePacket.text('msg:x', 'plain')));
    await until(() => p.rClosed, why: 'closed');
    expect(p.got, isEmpty);
  });

  test('a huge first frame closes the link before the handshake ends', () async {
    final p = Pair();
    p.r.start();
    final big = Uint8List(8000);
    ByteData.sublistView(big).setInt32(0, 7996, Endian.little);
    p.b.inject(big);
    await until(() => p.rClosed || p.r.dead, why: 'closed');
  });

  test('nothing but the access answer is accepted before Allow', () async {
    final r = await rig();
    try {
      final conn = await r.pc.ringPhone(r.hub);
      await conn.channel.established;
      await conn.channel.send(WirePacket.text('msg:PC', 'too early'));
      await until(() => conn.channel.dead, why: 'the phone closed the link');
      expect(r.hub.sessions, isEmpty);
    } finally {
      await r.close();
    }
  });

  test('the phone refuses commands without the right, and input with view only', () async {
    final r = await rig();
    try {
      final s = await r.connect();
      final pc = r.pc.conns.last;
      final before = r.pc.seen.length;
      for (final c in ['files:getdrives:PC', 'files:delete', 'remote:input:1', 'remote:cliptext', 'files:put:zz', 'bogus:thing']) {
        await pc.send(WirePacket.text(c, '/'));
      }
      await Future<void>.delayed(const Duration(milliseconds: 400));
      expect(r.pc.listReplies, isEmpty, reason: 'no right, no listing');
      expect(s.rights.files, isFalse);
      expect(s.connected, isTrue);
      expect(r.pc.seen.length, before);
    } finally {
      await r.close();
    }
  });

  test('a live right is taken back at once', () async {
    final r = await rig();
    try {
      final s = await r.connect();
      s.hostingFiles = true;
      final pc = r.pc.conns.last;
      await pc.send(WirePacket.text('files:getdrives:PC', ''));
      await until(() => r.pc.listReplies.isNotEmpty, why: 'listing');
      s.hostingFiles = false;
      final n = r.pc.listReplies.length;
      await pc.send(WirePacket.text('files:getdrives:PC', ''));
      await Future<void>.delayed(const Duration(milliseconds: 400));
      expect(r.pc.listReplies.length, n, reason: 'dropped, not answered');
      expect(s.connected, isTrue);
    } finally {
      await r.close();
    }
  });

  test('a changed peer key is never automatic', () async {
    final r = await rig();
    try {
      final s = await r.connect();
      final c = r.hub.contacts.byKey(s.peerKey)!;
      r.hub.contacts.setAccess(c, AccessLevel.always);
      r.pc.backend = DartCryptoBackend();
      // the PC with a new key rings: it must be asked, with the warning
      await r.pc.ringPhone(r.hub);
      await until(() => r.hub.questions.isNotEmpty, why: 'a question');
      expect(r.hub.questions.first.warnKeyChanged, isTrue);
      r.hub.questions.first.reply(QuestionAnswer.deny);
    } finally {
      await r.close();
    }
  });

  test('a hello with a different version is refused', () async {
    final p = Pair();
    p.r.start();
    p.b.inject(WireCodec.encode(WirePacket.text('hello:2:1.0.0:1111111111')));
    await until(() => p.rClosed || p.r.dead, why: 'closed');
  });
}
