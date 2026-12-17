import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/contacts.dart';
import 'package:lookit/file_roots.dart';
import 'package:path/path.dart' as p;

void main() {
  late Directory base;
  late Directory lookit;
  late Directory sdcard;
  late Directory outside;
  setUp(() {
    base = Directory.systemTemp.createTempSync('roots');
    lookit = Directory(p.join(base.path, 'Lookit'))..createSync();
    sdcard = Directory(p.join(base.path, 'storage'))..createSync();
    Directory(p.join(sdcard.path, 'Android', 'data', 'x')).createSync(recursive: true);
    Directory(p.join(sdcard.path, 'Pictures')).createSync();
    outside = Directory(p.join(base.path, 'secret'))..createSync();
    File(p.join(outside.path, 'a.txt')).writeAsStringSync('x');
  });
  tearDown(() => base.deleteSync(recursive: true));

  FileRoots roots(FileScope s, {bool perm = true}) => FileRoots.build(
      lookit: lookit.path, scope: s, permission: perm, storage: [DriveRoot('Phone storage', sdcard.path)]);

  test('lookit scope: only the Lookit folder', () {
    final r = roots(FileScope.lookit);
    expect(r.roots.length, 1);
    expect(r.resolve(p.join(lookit.path, 'a')), isNotNull);
    expect(r.resolve(p.join(sdcard.path, 'Pictures')), isNull);
  });
  test('storage scope: both, but never Android/data', () {
    final r = roots(FileScope.storage);
    expect(r.roots.length, 2);
    expect(r.resolve(p.join(sdcard.path, 'Pictures')), isNotNull);
    expect(r.resolve(p.join(sdcard.path, 'Android', 'data', 'x')), isNull);
    expect(r.resolve(p.join(sdcard.path, 'Android', 'obb')), isNull);
  });
  test('permission withdrawn: back to Lookit', () {
    final r = roots(FileScope.storage, perm: false);
    expect(r.roots.length, 1);
    expect(r.resolve(p.join(sdcard.path, 'Pictures')), isNull);
  });
  test('.. never escapes', () {
    final r = roots(FileScope.lookit);
    expect(r.resolve('${lookit.path}${p.separator}..${p.separator}secret'), isNull);
    expect(r.resolve('${lookit.path}/../secret/a.txt'), isNull);
  });
  test('a link cannot escape', () {
    final link = Link(p.join(lookit.path, 'out'));
    try {
      link.createSync(outside.path);
    } catch (_) {
      if (!Platform.isWindows) rethrow;
      Process.runSync('cmd', ['/c', 'mklink', '/J', link.path, outside.path]);
      if (!Directory(link.path).existsSync()) {
        markTestSkipped('links not allowed here');
        return;
      }
    }
    final r = roots(FileScope.lookit);
    expect(r.resolve(p.join(lookit.path, 'out', 'a.txt')), isNull);
    expect(r.resolve(p.join(lookit.path, 'out')), isNull);
  });
  test('roots cannot be deleted', () {
    final r = roots(FileScope.storage);
    expect(r.isRoot(r.resolve(lookit.path)!), isTrue);
    expect(r.isRoot(r.resolve(sdcard.path)!), isTrue);
    expect(r.isRoot(r.resolve(p.join(sdcard.path, 'Pictures'))!), isFalse);
  });
  test('a removed card is no longer a root', () {
    final r1 = roots(FileScope.storage);
    sdcard.deleteSync(recursive: true);
    final r2 = roots(FileScope.storage);
    expect(r1.roots.length, 2);
    expect(r2.roots.length, 1);
  });

  test('item 3: protection checks ignore letter case', () {
    expect(pathWithinCi('/sd/Android/data', '/sd/ANDROID/DATA/x'), isTrue);
    expect(pathWithinCi('/sd/Android/obb', '/sd/android/OBB'), isTrue);
    expect(pathWithinCi('/sd/Lookit', '/sd/LOOKIT'), isTrue);
    expect(pathWithinCi('/sd/Lookit', '/sd/Lookit2'), isFalse);
    final r = roots(FileScope.storage);
    expect(r.isHidden(p.join(sdcard.path, 'ANDROID', 'DATA', 'x')), isTrue);
    expect(r.isHidden(p.join(sdcard.path, 'android', 'OBB')), isTrue);
    expect(r.isRoot(lookit.path.toUpperCase()), isTrue);
    expect(r.coversRoot(base.path.toUpperCase()), isTrue);
    expect(r.isHidden(p.join(sdcard.path, 'Pictures')), isFalse);
  });

  test('item 4: a folder that holds Android/data is flagged so delete and move can refuse it', () {
    final r = roots(FileScope.storage);
    expect(r.coversHidden(p.join(sdcard.path, 'Android')), isTrue);
    expect(r.coversHidden(sdcard.path), isTrue);
    expect(r.coversHidden(p.join(sdcard.path, 'Pictures')), isFalse);
  });
}
