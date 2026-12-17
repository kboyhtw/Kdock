import 'dart:io';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/access_gate.dart' show Rights;
import 'package:lookit/contacts.dart';
import 'package:lookit/transfer.dart';
import 'package:lookit/wire.dart';

import 'storage_scope_test.dart' show setup, done, TestStorage;
import 'transfer_test.dart' show rig, until;

void main() {
  test('item 1: a PC we call that answers "full" gets no automatic yes and no stored scope', () async {
    final r = await rig(storage: TestStorage([]));
    try {
      r.pc.accessReply = 'access:ok:full';
      final s = await r.connect();
      final key = s.peerKey;
      expect(r.hub.access.grantFor(key)?.level, 'once', reason: 'what the PC gives us says nothing about what it may take here');
      expect(s.level, 'once');
      await r.pc.conns.last.send(WirePacket.text('permit:x1:files'));
      await until(() => s.permit != null, why: 'a question, not an automatic yes');
      expect(s.rights.files, isFalse);
      // a stored scope only comes from our own contact access
      await s.answerPermit(true, scope: FileScope.lookit);
      expect(s.rights.files, isTrue);
      r.pc.accessReply = 'access:ok:always';
    } finally {
      await r.close();
    }
  });

  test('item 1b: always from the peer does not store a scope; only our stored contact does', () async {
    final r = await rig(storage: TestStorage([]));
    try {
      r.pc.accessReply = 'access:ok:always';
      final s = await r.connect();
      final c = r.hub.contacts.byKey(s.peerKey)!;
      expect(c.access, AccessLevel.ask);
      await r.pc.conns.last.send(WirePacket.text('permit:x1:files'));
      await until(() => s.permit != null, why: 'question');
      await s.answerPermit(true, scope: FileScope.storage);
      expect(c.scope, FileScope.lookit);
      expect(c.access, AccessLevel.ask);
    } finally {
      await r.close();
    }
  });

  test('item 1c: a stored grant gives at most once on a call in; always and full come only from the contact', () {
    final state = AccessState();
    state.allow('k1', 'full', Rights.none, FileScope.lookit);
    final lookup = Lookup(KeyMatch.newDevice, null);
    final v = decideIncoming(
      lookup: lookup,
      keyHex: 'k1',
      id: '1234567890',
      state: state,
      ownKey: false,
      openQuestions: 0,
      questionOpenForDevice: false,
    );
    expect(v.kind, IncomingKind.allowNow);
    expect(v.level, 'once');
  });

  test('item 1d: our stored full contact still answers yes by itself', () async {
    final r = await rig(storage: TestStorage([]));
    try {
      final s = await r.connect();
      final c = r.hub.contacts.byKey(s.peerKey)!;
      r.hub.contacts.setAccess(c, AccessLevel.full);
      r.hub.contactChanged(c);
      await r.pc.conns.last.send(WirePacket.text('permit:x1:files'));
      await until(() => s.rights.files, why: 'automatic yes');
      expect(s.permit, isNull);
    } finally {
      await r.close();
    }
  });

  test('item 2: lowering Full takes the files right, the scope and running transfers away at once', () async {
    final c = await setup(FileScope.storage);
    try {
      final s = c.s;
      final contact = c.r.hub.contacts.byKey(s.peerKey)!;
      c.r.hub.contacts.setAccess(contact, AccessLevel.full);
      c.r.hub.contacts.setScope(contact, FileScope.storage);
      c.r.hub.contactChanged(contact);
      expect(s.scope, FileScope.storage);
      final sep = Platform.pathSeparator;
      await c.pc.send(WirePacket.text('files:put:t1', '${c.shared.path}\tbig.bin\t500000'));
      await until(() => s.transfers.any((t) => t.id == 't1' && t.isActive), why: 'running put');
      c.r.hub.contacts.setAccess(contact, AccessLevel.ask);
      c.r.hub.contactChanged(contact);
      expect(s.rights.files, isFalse);
      expect(s.scope, FileScope.lookit);
      expect(contact.scope, FileScope.lookit);
      expect(c.r.hub.access.grantFor(s.peerKey)!.rights.files, isFalse);
      expect(c.r.hub.access.grantFor(s.peerKey)!.scope, FileScope.lookit);
      expect(s.transfers.firstWhere((t) => t.id == 't1').isActive, isFalse);
      await until(() => c.r.pc.seen.contains('files:closed'), why: 'the PC was told');
      expect(File('${c.shared.path}${sep}big.bin').existsSync(), isFalse);
    } finally {
      await done(c);
    }
  });

  test('item 2b: lowering only the scope stops transfers outside the new roots, not inside', () async {
    final c = await setup(FileScope.storage);
    try {
      final s = c.s;
      final contact = c.r.hub.contacts.byKey(s.peerKey)!;
      c.r.hub.contacts.setScope(contact, FileScope.storage);
      c.r.hub.contactChanged(contact);
      await c.pc.send(WirePacket.text('files:put:o1', '${c.shared.path}\toutside.bin\t500000'));
      await c.pc.send(WirePacket.text('files:put:i1', '${c.r.phone.path}\tinside.bin\t500000'));
      await until(() => s.transfers.where((t) => t.isActive).length == 2, why: 'two running puts');
      c.r.hub.contacts.setScope(contact, FileScope.lookit);
      c.r.hub.contactChanged(contact);
      expect(s.rights.files, isTrue);
      await until(() => !s.transfers.firstWhere((t) => t.id == 'o1').isActive, why: 'outside put stopped');
      expect(s.transfers.firstWhere((t) => t.id == 'i1').isActive, isTrue);
    } finally {
      await done(c);
    }
  });

  test('item 6: access:cancel removes the question at once', () async {
    final r = await rig(storage: TestStorage([]));
    try {
      final conn = await r.pc.ringPhone(r.hub);
      await until(() => r.hub.questions.isNotEmpty, why: 'a question');
      await conn.send(WirePacket.text('access:cancel'));
      await until(() => r.hub.questions.isEmpty, why: 'the question is gone', ms: 3000);
    } finally {
      await r.close();
    }
  });

  test('item 5 (put id of another kind): files:put with the id of a download, chat or upload is refused', () async {
    final c = await setup(FileScope.lookit);
    try {
      final s = c.s;
      final d = Transfer(id: 'd1', kind: TransferKind.download, name: 'a.bin', total: 10, peerLabel: 'PC', remotePath: 'X:\\a.bin', localPath: c.r.phone.path)
        ..state = TransferState.waiting;
      s.transfers.add(d);
      final before = c.r.pc.seen.where((e) => e == 'files:resume').length;
      await c.pc.send(WirePacket.text('files:put:d1', '${c.r.phone.path}\ta.bin\t10'));
      await Future<void>.delayed(const Duration(milliseconds: 400));
      expect(d.state, TransferState.waiting, reason: 'not marked running');
      expect(c.r.pc.seen.where((e) => e == 'files:resume').length, before, reason: 'not answered');
    } finally {
      await done(c);
    }
  });

  test('item 8: a file sent to the Inbox is saved in Lookit/Inbox without the files right, and resumes after a drop', () async {
    final r = await rig(storage: TestStorage([]));
    try {
      final s = await r.connect();
      expect(s.rights.files, isFalse);
      final sep = Platform.pathSeparator;
      final data = List<int>.generate(10, (n) => n + 65);
      var pc = r.pc.conns.last;
      await pc.send(WirePacket.text('files:inbox:i1', 'hello.txt\t10'));
      await until(() => (r.pc.phoneResumes['i1'] ?? []).isNotEmpty, why: 'resume answer');
      expect(r.pc.phoneResumes['i1']!.last, 0);
      await pc.send(WirePacket.bytes('Put:i1:hello.txt:10:0', Uint8List.fromList(data.sublist(0, 4))));
      await until(() => s.transfers.any((t) => t.id == 'i1' && t.done == 4), why: 'first part');
      r.pc.cutAll();
      await until(() => !s.connected, why: 'dropped');
      await until(() => s.connected, why: 'back');
      pc = r.pc.conns.last;
      expect(s.transfers.firstWhere((t) => t.id == 'i1').isActive, isTrue, reason: 'survives the drop');
      await pc.send(WirePacket.text('files:inbox:i1', 'hello.txt\t10'));
      await until(() => r.pc.phoneResumes['i1']!.length >= 2, why: 'second resume answer');
      expect(r.pc.phoneResumes['i1']!.last, 4);
      await pc.send(WirePacket.bytes('Put:i1:hello.txt:10:4', Uint8List.fromList(data.sublist(4))));
      await until(() => s.transfers.firstWhere((t) => t.id == 'i1').isFinal, why: 'done');
      final saved = File('${r.phone.path}${sep}Inbox${sep}hello.txt');
      expect(saved.existsSync(), isTrue);
      expect(saved.readAsBytesSync(), data);
      expect(Directory('${r.phone.path}${sep}Inbox').listSync().where((e) => e.path.endsWith('.lookitpart')), isEmpty);
    } finally {
      await r.close();
    }
  });

  test('item 8b: inbox ids and chat ids do not mix', () async {
    final r = await rig(storage: TestStorage([]));
    try {
      final s = await r.connect();
      final pc = r.pc.conns.last;
      await pc.send(WirePacket.text('chatfile:c1', 'chat.txt\t5'));
      await until(() => s.transfers.any((t) => t.id == 'c1'), why: 'chat transfer');
      await pc.send(WirePacket.bytes('Put:c1:chat.txt:5:0', Uint8List.fromList([1, 2, 3, 4, 5])));
      await pc.send(WirePacket.text('files:inbox:i2', 'in.txt\t5'));
      await until(() => s.transfers.any((t) => t.id == 'i2'), why: 'inbox transfer');
      await pc.send(WirePacket.bytes('File:i2:in.txt:5:0', Uint8List.fromList([1, 2, 3, 4, 5])));
      await Future<void>.delayed(const Duration(milliseconds: 400));
      expect(s.transfers.firstWhere((t) => t.id == 'c1').done, 0, reason: 'a Put chunk with a chat id is dropped');
      expect(s.transfers.firstWhere((t) => t.id == 'i2').done, 0, reason: 'a File chunk with an inbox id is dropped');
      // a chat id can not be taken over by files:inbox, and the inbox id not by files:put
      await pc.send(WirePacket.text('files:inbox:c1', 'x.txt\t5'));
      await Future<void>.delayed(const Duration(milliseconds: 300));
      expect(s.transfers.where((t) => t.id == 'c1').length, 1);
      expect(r.pc.phoneResumes['c1'], isNull);
    } finally {
      await r.close();
    }
  });

  test('item 8c: not enough space for an Inbox file is said plainly and nothing is started', () async {
    final storage = LowSpace();
    final r = await rig(storage: storage);
    try {
      final s = await r.connect();
      await r.pc.conns.last.send(WirePacket.text('files:inbox:i3', 'big.bin\t5000'));
      await until(() => r.pc.seen.contains('transfer:cancel'), why: 'the PC is told no');
      expect(s.transfers.where((t) => t.id == 'i3'), isEmpty);
      expect(s.messages.any((m) => m.text.contains('Not enough space')), isTrue);
    } finally {
      await r.close();
    }
  });
}

class LowSpace extends TestStorage {
  LowSpace() : super([]);
  @override
  Future<int?> freeSpace(String path) async => 100;
}
