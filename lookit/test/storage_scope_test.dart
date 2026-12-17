import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/contacts.dart';
import 'package:lookit/desk_session.dart';
import 'package:lookit/file_roots.dart';
import 'package:lookit/storage_access.dart';
import 'package:lookit/wire.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'fake_pc.dart';
import 'transfer_test.dart' show Rig, rig, until;

/// Phone storage for tests: the permission can be taken away, volumes can be pulled out.
class TestStorage implements StorageAccess {
  TestStorage(this.volumeList);
  bool all = true;
  final List<DriveRoot> volumeList;
  @override
  Future<bool> hasAllFiles() async => all;
  @override
  Future<void> openSettings() async {}
  @override
  Future<List<DriveRoot>> volumes() async => all ? volumeList.where((v) => Directory(v.path).existsSync()).toList() : const [];
  @override
  Future<void> scan(String path) async {}
  @override
  Future<int?> freeSpace(String path) async => null;
  @override
  Future<Map<String, String>> publicFolders() async => const {};
}

const String folderMark = '\u00f3\u00f3\u00f3\u00f3';

Future<void> mkLink(String link, String target) async {
  if (Platform.isWindows) {
    final r = await Process.run('cmd', ['/c', 'mklink', '/J', link, target]);
    if (r.exitCode != 0) fail('mklink: ${r.stderr}${r.stdout}');
  } else {
    await Link(link).create(target);
  }
}

class Scope {
  Scope(this.r, this.s, this.storage, this.shared, this.card);
  final Rig r;
  final DeskSession s;
  final TestStorage storage;
  final Directory shared;
  final Directory card;

  FakeConn get pc => r.pc.conns.last;

  /// Sends a command and waits for the next listing (or denial).
  Future<String> ask(String instruction, String data) async {
    final before = r.pc.listReplies.length;
    await pc.send(WirePacket.text(instruction, data));
    await until(() => r.pc.listReplies.length > before, why: 'reply to $instruction');
    return r.pc.listReplies.last;
  }

  List<String> names(String listing) {
    final folders = listing.split('\u00f3').first;
    return folders.split('\u00f0').where((e) => e.isNotEmpty).map((e) => e.split('\t').length > 3 ? e.split('\t')[3] : e.split('\t')[0]).toList();
  }
}

Future<Scope> setup(FileScope scope) async {
  final sep = Platform.pathSeparator;
  final temp = Directory.systemTemp.createTempSync('lookit_scope');
  final shared = Directory('${temp.path}${sep}shared')..createSync();
  final card = Directory('${temp.path}${sep}card')..createSync();
  final storage = TestStorage([DriveRoot('Phone storage', shared.path), DriveRoot('SD card', card.path, removable: true)]);
  final r = await rig(storage: storage);
  final s = await r.connect();
  s.scope = scope;
  s.hostingFiles = true;
  return Scope(r, s, storage, shared, card);
}

Future<void> done(Scope c) async {
  final base = c.shared.parent;
  await c.r.close();
  try {
    base.deleteSync(recursive: true);
  } catch (_) {}
}

void main() {
  test('scope lookit: only the Lookit folder; every file command stays inside it', () async {
    final c = await setup(FileScope.lookit);
    try {
      File('${c.shared.path}${Platform.pathSeparator}secret.txt').writeAsStringSync('x');
      final roots = c.names(await c.ask('files:getdrives:PC', ''));
      expect(roots, ['Lookit']);
      expect(await c.ask('files:getdrives:PC', c.shared.path), folderMark, reason: 'a path outside is not listed');
      await c.ask('files:delete', '${c.shared.path}${Platform.pathSeparator}secret.txt');
      expect(File('${c.shared.path}${Platform.pathSeparator}secret.txt').existsSync(), isTrue);
      await c.ask('files:mkdir', '${c.shared.path}\tmade');
      expect(Directory('${c.shared.path}${Platform.pathSeparator}made').existsSync(), isFalse);
      await c.ask('files:copyfile', '${c.shared.path}${Platform.pathSeparator}secret.txt\t${c.r.phone.path}');
      expect(File('${c.r.phone.path}${Platform.pathSeparator}secret.txt').existsSync(), isFalse);
      final before = c.r.pc.seen.length;
      await c.pc.send(WirePacket.text('files:getfile', '${c.shared.path}${Platform.pathSeparator}secret.txt'));
      await Future<void>.delayed(const Duration(milliseconds: 300));
      expect(c.r.pc.seen.skip(before).where((e) => e.toLowerCase().startsWith('file:')), isEmpty);
    } finally {
      await done(c);
    }
  });

  test('scope storage: Phone storage and the SD card are listed and usable', () async {
    final c = await setup(FileScope.storage);
    try {
      final sep = Platform.pathSeparator;
      File('${c.shared.path}${sep}pic.txt').writeAsStringSync('x');
      final roots = c.names(await c.ask('files:getdrives:PC', ''));
      expect(roots, containsAll(['Lookit', 'Phone storage', 'SD card']));
      final listing = await c.ask('files:getdrives:PC', c.shared.path);
      expect(listing, contains('pic.txt'));
      await c.ask('files:mkdir', '${c.shared.path}\tmade');
      expect(Directory('${c.shared.path}${sep}made').existsSync(), isTrue);
      await c.ask('files:copyfile', '${c.shared.path}${sep}pic.txt\t${c.card.path}');
      expect(File('${c.card.path}${sep}pic.txt').existsSync(), isTrue);
      await c.ask('files:delete', '${c.shared.path}${sep}pic.txt');
      expect(File('${c.shared.path}${sep}pic.txt').existsSync(), isFalse);
    } finally {
      await done(c);
    }
  });

  test('path escapes by .. and by a link are refused, also in storage scope', () async {
    final c = await setup(FileScope.storage);
    try {
      final sep = Platform.pathSeparator;
      final outside = Directory('${c.shared.parent.path}${sep}outside')..createSync();
      File('${outside.path}${sep}keep.txt').writeAsStringSync('x');
      expect(await c.ask('files:getdrives:PC', '${c.shared.path}$sep..${sep}outside'), folderMark);
      await mkLink('${c.shared.path}${sep}door', outside.path);
      expect(await c.ask('files:getdrives:PC', '${c.shared.path}${sep}door'), folderMark, reason: 'a link out of the roots');
      expect(c.names(await c.ask('files:getdrives:PC', c.shared.path)), isNot(contains('door')));
      await c.ask('files:delete', '${c.shared.path}${sep}door${sep}keep.txt');
      expect(File('${outside.path}${sep}keep.txt').existsSync(), isTrue);
    } finally {
      await done(c);
    }
  });

  test('the permission is taken away during a session: back to the Lookit folder at once', () async {
    final c = await setup(FileScope.storage);
    try {
      expect(c.names(await c.ask('files:getdrives:PC', '')), contains('Phone storage'));
      c.storage.all = false;
      final listing = await c.ask('files:getdrives:PC', c.shared.path);
      expect(listing, folderMark);
      expect(c.s.scope, FileScope.lookit);
      expect(c.s.messages.any((m) => m.text.contains('Phone storage was switched off')), isTrue);
    } finally {
      await done(c);
    }
  });

  test('Remove clears the scope; a changed key clears it too', () async {
    final c = await setup(FileScope.storage);
    try {
      final contact = c.r.hub.contacts.byKey(c.s.peerKey)!;
      c.r.hub.contacts.setScope(contact, FileScope.storage);
      await c.r.hub.removeContact(contact);
      expect(c.r.hub.contacts.byId(contact.id), isNull);
      expect(c.r.hub.access.grantFor(contact.key), isNull);
      final again = await c.r.hub.connect('127.0.0.1:${c.r.pc.port}');
      await until(() => again!.connected, why: 'new connect');
      expect(again!.scope, FileScope.lookit);
      expect(again.rights.files, isFalse);
    } finally {
      await done(c);
    }
    SharedPreferences.setMockInitialValues({});
    final b = ContactBook(await SharedPreferences.getInstance());
    final x = b.record(id: '1234567890', keyHex: 'aa' * 65, ownName: 'x', kind: 1);
    b.setScope(x, FileScope.storage);
    b.record(id: '1234567890', keyHex: 'bb' * 65, ownName: 'x', kind: 1, acceptNewKey: true);
    expect(b.byId('1234567890')!.scope, FileScope.lookit);
  });

  test('a root itself is never deleted or overwritten', () async {
    final c = await setup(FileScope.storage);
    try {
      await c.ask('files:delete', c.shared.path);
      expect(c.shared.existsSync(), isTrue);
      await c.ask('files:delete', c.r.phone.path);
      expect(c.r.phone.existsSync(), isTrue);
      await c.ask('files:delete', c.shared.parent.path);
      expect(c.shared.existsSync(), isTrue, reason: 'a folder holding a root');
    } finally {
      await done(c);
    }
  });

  test('a pulled out SD card ends in an empty listing and leaves the roots', () async {
    final c = await setup(FileScope.storage);
    try {
      expect(c.names(await c.ask('files:getdrives:PC', '')), contains('SD card'));
      c.card.deleteSync(recursive: true);
      expect(await c.ask('files:getdrives:PC', c.card.path), folderMark);
      expect(c.names(await c.ask('files:getdrives:PC', '')), isNot(contains('SD card')));
    } finally {
      await done(c);
    }
  });

  test('part-file cleanup removes only part files this app recorded', () async {
    final c = await setup(FileScope.lookit);
    try {
      final sep = Platform.pathSeparator;
      final mine = File('${c.r.phone.path}${sep}mine.bin.lookitpart')..writeAsStringSync('x');
      final foreign = File('${c.r.phone.path}${sep}other.bin.lookitpart')..writeAsStringSync('x');
      final notPart = File('${c.r.phone.path}${sep}photo.jpg')..writeAsStringSync('x');
      c.r.hub.recordPart(mine.path);
      c.r.hub.recordPart(notPart.path);
      await c.r.hub.cleanOrphans();
      expect(mine.existsSync(), isFalse);
      expect(foreign.existsSync(), isTrue, reason: 'never recorded');
      expect(notPart.existsSync(), isTrue, reason: 'not a part file');
    } finally {
      await done(c);
    }
  });

  test('item 4: a folder that holds Android/data cannot be deleted or moved, and a copy leaves the hidden folder out', () async {
    final c = await setup(FileScope.storage);
    try {
      final sep = Platform.pathSeparator;
      final data = File('${c.shared.path}${sep}Android${sep}data${sep}app.txt')..createSync(recursive: true);
      data.writeAsStringSync('private');
      File('${c.shared.path}${sep}Android${sep}note.txt').writeAsStringSync('n');
      final android = '${c.shared.path}${sep}Android';
      await c.ask('files:delete', android);
      expect(data.existsSync(), isTrue, reason: 'delete refused');
      await c.ask('files:movefile', '$android\t${c.card.path}');
      expect(data.existsSync(), isTrue, reason: 'move refused');
      expect(Directory('${c.card.path}${sep}Android').existsSync(), isFalse);
      await c.ask('files:copyfile', '$android\t${c.card.path}');
      expect(File('${c.card.path}${sep}Android${sep}note.txt').existsSync(), isTrue);
      expect(Directory('${c.card.path}${sep}Android${sep}data').existsSync(), isFalse, reason: 'hidden folder not copied');
      // deleting the whole storage root is refused as before
      await c.ask('files:delete', c.shared.path);
      expect(data.existsSync(), isTrue);
    } finally {
      await done(c);
    }
  });

  test('item 5: copying a folder does not follow a link out of the roots', () async {
    final c = await setup(FileScope.storage);
    try {
      final sep = Platform.pathSeparator;
      final outside = Directory('${c.shared.parent.path}${sep}outside')..createSync();
      File('${outside.path}${sep}secret.txt').writeAsStringSync('s');
      final tree = Directory('${c.shared.path}${sep}tree')..createSync();
      File('${tree.path}${sep}ok.txt').writeAsStringSync('o');
      await mkLink('${tree.path}${sep}jump', outside.path);
      await c.ask('files:copyfile', '${tree.path}\t${c.card.path}');
      expect(File('${c.card.path}${sep}tree${sep}ok.txt').existsSync(), isTrue);
      expect(File('${c.card.path}${sep}tree${sep}jump${sep}secret.txt').existsSync(), isFalse);
      expect(Directory('${c.card.path}${sep}tree${sep}jump').existsSync(), isFalse);
      expect(File('${outside.path}${sep}secret.txt').existsSync(), isTrue);
    } finally {
      await done(c);
    }
  });
}
