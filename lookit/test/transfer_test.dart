import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/desk_hub.dart';
import 'package:lookit/desk_session.dart';
import 'package:lookit/incoming.dart';
import 'package:lookit/pipes.dart';
import 'package:lookit/storage_access.dart';
import 'package:lookit/secure/dart_backend.dart';
import 'package:lookit/transfer.dart';
import 'package:lookit/wire.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'fake_pc.dart';

const _fast = Timings(
  backoff: [1, 1, 2],
  backoffUnit: Duration(milliseconds: 30),
  hello: Duration(seconds: 5),
  putAnswer: Duration(seconds: 2),
  confirmGap: Duration(milliseconds: 20),
  confirmWait: Duration(seconds: 2),
  stall: Duration(seconds: 2),
  tick: Duration(milliseconds: 200),
  sendTimeout: Duration(seconds: 10),
);

Future<void> until(bool Function() ok, {int ms = 15000, String why = 'condition'}) async {
  final end = DateTime.now().add(Duration(milliseconds: ms));
  while (!ok()) {
    if (DateTime.now().isAfter(end)) fail('Timed out waiting for $why');
    await Future<void>.delayed(const Duration(milliseconds: 10));
  }
}

Uint8List bytesOf(int n, [int seed = 7]) {
  final r = Random(seed);
  return Uint8List.fromList(List<int>.generate(n, (_) => r.nextInt(256)));
}

class Rig {
  Rig(this.base, this.pc, this.hub);
  final Directory base;
  final FakePc pc;
  final DeskHub hub;
  late DeskSession session;
  Directory get phone => Directory('${base.path}${Platform.pathSeparator}phone');
  Directory get pcDir => pc.dir;

  Future<DeskSession> connect([FakePc? other]) async {
    final target = other ?? pc;
    final s = await hub.connect('127.0.0.1:${target.port}');
    await until(() => s!.connected, why: 'connect');
    if (other == null) session = s!;
    return s!;
  }

  Future<void> close() async {
    hub.dispose();
    await pc.stop();
    try {
      base.deleteSync(recursive: true);
    } catch (_) {}
  }
}

Future<Rig> rig({Timings timings = _fast, String id = '9876543210', PipeFactory? pipes, StorageAccess? storage}) async {
  SharedPreferences.setMockInitialValues({});
  final prefs = await SharedPreferences.getInstance();
  final base = Directory.systemTemp.createTempSync('lookit_test');
  final pcDir = Directory('${base.path}${Platform.pathSeparator}pc')..createSync();
  final phone = Directory('${base.path}${Platform.pathSeparator}phone')..createSync();
  final pc = FakePc(pcDir);
  await pc.start();
  final hub = DeskHub(prefs, id, root: phone, timings: timings, pipes: pipes, storage: storage);
  hub.start(events: false);
  return Rig(base, pc, hub);
}

void main() {
  test('a device dialled by ID falls back to its last local address when the server cannot reach it', () async {
    final r = await rig();
    try {
      final s = await r.connect();
      expect(s.peerId, '1234567890');
      expect(r.hub.contacts.byId('1234567890')?.lastAddress, '127.0.0.1:${r.pc.port}');
      await r.hub.disconnect(s);
      expect(r.hub.online, isFalse, reason: 'no server in this test');
      final again = await r.hub.connect('1234567890');
      await until(() => again!.connected, why: 'reconnect over the local address');
      expect(again!.peerId, '1234567890');
    } finally {
      await r.close();
    }
  });

  test('upload is cut half way, reconnects and the bytes are identical', () async {
    final r = await rig();
    try {
      final data = bytesOf(5 * 1024 * 1024);
      final src = File('${r.base.path}${Platform.pathSeparator}src.bin')..writeAsBytesSync(data);
      r.pc.cutAfterUpload.add(2 * 1024 * 1024);
      final s = await r.connect();
      final t = (await s.uploadPath(FakePc.share, 'big.bin', src.path))!;
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.done);
      expect(r.pc.fileFor('big.bin').readAsBytesSync(), data);
      expect(r.pc.connections, greaterThan(1));
      expect(r.pc.resumeAnswers.first, 0);
      expect(r.pc.resumeAnswers.skip(1).any((h) => h > 0), isTrue, reason: 'resumed above zero');
    } finally {
      await r.close();
    }
  });

  test('download is cut half way, reconnects and the bytes are identical', () async {
    final r = await rig();
    try {
      final data = bytesOf(5 * 1024 * 1024, 3);
      r.pc.fileFor('movie.bin').writeAsBytesSync(data);
      r.pc.cutAfterDownload.add(2 * 1024 * 1024);
      final s = await r.connect();
      final file = RemoteFile(path: '${FakePc.share}\\movie.bin', name: 'movie.bin', isFolder: false, size: data.length);
      final t = (await s.download(file))!;
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.done);
      expect(File(t.savedPath!).readAsBytesSync(), data);
      expect(r.pc.getOffsets.first, 0);
      expect(r.pc.getOffsets.skip(1).any((o) => o > 0), isTrue, reason: 'the download resumed above zero');
      expect(r.pc.connections, greaterThan(1));
      expect(Directory(r.phone.path).listSync().where((e) => e.path.endsWith('.lookitpart')), isEmpty);
    } finally {
      await r.close();
    }
  });

  test('upload cut twice still arrives whole', () async {
    final r = await rig();
    try {
      final data = bytesOf(3 * 1024 * 1024, 11);
      final src = File('${r.base.path}${Platform.pathSeparator}src.bin')..writeAsBytesSync(data);
      r.pc.cutAfterUpload.addAll([700 * 1024, 900 * 1024]);
      final s = await r.connect();
      final t = (await s.uploadPath(FakePc.share, 'twice.bin', src.path))!;
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.done);
      expect(r.pc.fileFor('twice.bin').readAsBytesSync(), data);
    } finally {
      await r.close();
    }
  });

  test('link cut while confirming: no false success, file still ends up whole', () async {
    final r = await rig();
    try {
      final data = bytesOf(300 * 1024, 5);
      final src = File('${r.base.path}${Platform.pathSeparator}src.bin')..writeAsBytesSync(data);
      r.pc.cutOnNextList = true;
      final s = await r.connect();
      // the first listing request (from connect or confirm) is cut
      final t = (await s.uploadPath(FakePc.share, 'c.bin', src.path))!;
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.done);
      expect(r.pc.fileFor('c.bin').readAsBytesSync(), data);
    } finally {
      await r.close();
    }
  });

  test('a late resume answer leaves no hole; no answer fails without sending chunks', () async {
    final r = await rig(timings: const Timings(
      backoff: [1],
      backoffUnit: Duration(milliseconds: 30),
      putAnswer: Duration(seconds: 5),
      confirmGap: Duration(milliseconds: 20),
      tick: Duration(milliseconds: 200),
    ));
    try {
      final data = bytesOf(200 * 1024, 2);
      final src = File('${r.base.path}${Platform.pathSeparator}src.bin')..writeAsBytesSync(data);
      r.pc.resumeDelay = const Duration(seconds: 3);
      final s = await r.connect();
      final t = (await s.uploadPath(FakePc.share, 'late.bin', src.path))!;
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.done);
      expect(r.pc.fileFor('late.bin').readAsBytesSync(), data);
    } finally {
      await r.close();
    }
    final q = await rig();
    try {
      final src = File('${q.base.path}${Platform.pathSeparator}src.bin')..writeAsBytesSync(bytesOf(100 * 1024));
      q.pc.answerPut = false;
      final s = await q.connect();
      final t = (await s.uploadPath(FakePc.share, 'none.bin', src.path))!;
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.failed);
      expect(q.pc.receivedOffsets, isEmpty, reason: 'no chunk sent without an answer');
    } finally {
      await q.close();
    }
  });

  test('upload move keeps the original until the PC confirmed, and keeps it if not', () async {
    final r = await rig();
    try {
      final data = bytesOf(400 * 1024, 4);
      final src = File('${r.base.path}${Platform.pathSeparator}orig.bin')..writeAsBytesSync(data);
      r.pc.cutAfterUpload.add(100 * 1024);
      final s = await r.connect();
      var deleted = false;
      final t = (await s.uploadPath(FakePc.share, 'moved.bin', src.path, afterDone: () async {
        deleted = true;
        src.deleteSync();
      }))!;
      await until(() => t.state == TransferState.paused || t.state == TransferState.running && r.pc.connections > 1 || t.isFinal);
      if (!t.isFinal) {
        expect(src.existsSync(), isTrue, reason: 'original kept while paused or sending');
        expect(deleted, isFalse);
      }
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.done);
      expect(r.pc.fileFor('moved.bin').readAsBytesSync(), data);
      expect(deleted, isTrue);
      expect(src.existsSync(), isFalse);
    } finally {
      await r.close();
    }
    final q = await rig();
    try {
      final data = bytesOf(100 * 1024, 4);
      final src = File('${q.base.path}${Platform.pathSeparator}orig.bin')..writeAsBytesSync(data);
      q.pc.hideUploads = true; // the PC never shows the file in listings
      final s = await q.connect();
      var deleted = false;
      // name ends with .hidden so the fake PC leaves it out of listings
      final t = (await s.uploadPath(FakePc.share, 'h.hidden', src.path, afterDone: () async {
        deleted = true;
      }))!;
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.failed);
      expect(t.unconfirmed, isTrue);
      expect(deleted, isFalse);
      expect(src.existsSync(), isTrue);
    } finally {
      await q.close();
    }
  });

  test('download move deletes the PC original only after the local file is complete', () async {
    final r = await rig();
    try {
      final data = bytesOf(500 * 1024, 6);
      r.pc.fileFor('mv.bin').writeAsBytesSync(data);
      r.pc.cutAfterDownload.add(128 * 1024);
      final s = await r.connect();
      final file = RemoteFile(path: '${FakePc.share}\\mv.bin', name: 'mv.bin', isFolder: false, size: data.length);
      bool? localWhole;
      final t = (await s.download(file, afterDone: () async {
        final saved = Directory(r.phone.path).listSync().whereType<File>().where((f) => f.path.endsWith('mv.bin'));
        localWhole = saved.isNotEmpty && saved.first.lengthSync() == data.length;
        await s.deleteRemote(file);
      }))!;
      await until(() => r.pc.connections > 1 || t.isFinal);
      // the second part may already have arrived whole by now: then the original may be gone
      expect(r.pc.fileFor('mv.bin').existsSync() || localWhole == true, isTrue, reason: 'PC original kept while incomplete');
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.done);
      expect(localWhole, isTrue);
      await until(() => !r.pc.fileFor('mv.bin').existsSync(), why: 'PC original deleted');
    } finally {
      await r.close();
    }
  });

  test('zero byte file, same name kept, unknown size', () async {
    final r = await rig();
    try {
      r.pc.fileFor('empty.txt').writeAsBytesSync(const []);
      r.pc.fileFor('same.txt').writeAsStringSync('from pc');
      File('${r.phone.path}${Platform.pathSeparator}same.txt').writeAsStringSync('on phone');
      final s = await r.connect();
      final e = (await s.download(RemoteFile(path: '${FakePc.share}\\empty.txt', name: 'empty.txt', isFolder: false, size: 0)))!;
      await e.finished.timeout(const Duration(seconds: 20));
      expect(e.state, TransferState.done);
      expect(File(e.savedPath!).lengthSync(), 0);
      final same = (await s.download(RemoteFile(path: '${FakePc.share}\\same.txt', name: 'same.txt', isFolder: false, size: 7)))!;
      await same.finished.timeout(const Duration(seconds: 20));
      expect(same.state, TransferState.done);
      expect(same.savedPath, isNot(endsWith('${Platform.pathSeparator}same.txt')));
      expect(File('${r.phone.path}${Platform.pathSeparator}same.txt').readAsStringSync(), 'on phone');
      expect(File(same.savedPath!).readAsStringSync(), 'from pc');
      final unknown = (await s.download(RemoteFile(path: '${FakePc.share}\\same.txt', name: 'same.txt', isFolder: false, size: -1)))!;
      await unknown.finished.timeout(const Duration(seconds: 20));
      expect(unknown.state, TransferState.done);
      expect(File(unknown.savedPath!).readAsStringSync(), 'from pc');
    } finally {
      await r.close();
    }
  });

  test('a gap in a download is never reported as complete with a hole', () async {
    final r = await rig();
    try {
      final data = bytesOf(512 * 1024, 8);
      r.pc.fileFor('gap.bin').writeAsBytesSync(data);
      r.pc.gapAt = 128 * 1024;
      final s = await r.connect();
      final t = (await s.download(RemoteFile(path: '${FakePc.share}\\gap.bin', name: 'gap.bin', isFolder: false, size: data.length)))!;
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.done);
      expect(File(t.savedPath!).readAsBytesSync(), data, reason: 'the hole was asked for again');
      expect(r.pc.getOffsets.length, greaterThan(1), reason: 'the missing part was requested again');
      expect(Directory(r.phone.path).listSync().where((e) => e.path.endsWith('.lookitpart')), isEmpty);
    } finally {
      await r.close();
    }
  });

  test('two sessions at once: dropping one leaves the other working', () async {
    final r = await rig();
    final other = FakePc(Directory('${r.base.path}${Platform.pathSeparator}pc2')..createSync(), pcId: '5555555555');
    await other.start();
    try {
      final a = await r.connect();
      final b = await r.connect(other);
      expect(r.hub.sessions.length, 2);
      expect(a.peerId, '1234567890');
      expect(b.peerId, '5555555555');
      final data = bytesOf(300 * 1024, 9);
      final src = File('${r.base.path}${Platform.pathSeparator}src.bin')..writeAsBytesSync(data);
      r.pc.cutAll();
      final t = (await b.uploadPath(FakePc.share, 'b.bin', src.path))!;
      await t.finished.timeout(const Duration(seconds: 20));
      expect(t.state, TransferState.done);
      expect(other.fileFor('b.bin').readAsBytesSync(), data);
      await until(() => a.connected, why: 'a reconnects');
      r.hub.setActive(a);
      expect(r.hub.active, a);
      expect(a.visible, isTrue);
      expect(b.visible, isFalse);
      // stop reconnecting one
      r.pc.cutAll();
      a.stop();
      await Future<void>.delayed(const Duration(milliseconds: 300));
      expect(a.connected, isFalse);
      expect(b.connected, isTrue);
    } finally {
      await other.stop();
      await r.close();
    }
  });

  test('reconnect goes on after the app went to the background', () async {
    final r = await rig();
    try {
      final s = await r.connect();
      r.hub.noteBackground();
      r.pc.cutAll();
      await until(() => !s.connected, why: 'link drop');
      await until(() => s.connected, why: 'reconnect in background');
      expect(r.pc.connections, greaterThan(1));
    } finally {
      await r.close();
    }
  });

  Future<void> changedWhileCut(int newSize, int seed) async {
    final r = await rig();
    try {
      final first = bytesOf(512 * 1024, 20);
      final second = bytesOf(newSize, seed);
      r.pc.fileFor('chg.bin').writeAsBytesSync(first);
      r.pc.cutAfterDownload.add(192 * 1024);
      // the file is replaced on the PC while the link is down
      r.pc.onDownloadCut = () => r.pc.fileFor('chg.bin').writeAsBytesSync(second);
      final s = await r.connect();
      final t = (await s.download(RemoteFile(path: '${FakePc.share}\\chg.bin', name: 'chg.bin', isFolder: false, size: first.length)))!;
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.done);
      expect(File(t.savedPath!).readAsBytesSync(), second, reason: 'exactly the new file');
      expect(Directory(r.phone.path).listSync().where((e) => e.path.endsWith('.lookitpart')), isEmpty);
    } finally {
      await r.close();
    }
  }

  test('file replaced by a larger one on the PC between cut and reconnect: final bytes exact', () => changedWhileCut(700 * 1024, 21));

  test('file replaced by a smaller one on the PC between cut and reconnect: final bytes exact', () => changedWhileCut(100 * 1024, 22));

  test('PC to phone put resumes after a reconnect when hosting is allowed, and is refused when not', () async {
    final r = await rig();
    try {
      final s = await r.connect();
      s.hostingFiles = true;
      final data = bytesOf(1024 * 1024, 30);
      final conn = r.pc.conns.last;
      final target = r.phone.path;
      final first = await conn.putToPhone('put1', target, 'in.bin', data, cutAt: 256 * 1024);
      expect(first, 0);
      await until(() => !s.connected, why: 'cut');
      await until(() => s.connected && r.pc.conns.last != conn, why: 'reconnect');
      final second = await r.pc.conns.last.putToPhone('put1', target, 'in.bin', data);
      expect(second, isNotNull);
      expect(second, greaterThan(0), reason: 'the phone said what it already had');
      await until(() => File('$target${Platform.pathSeparator}in.bin').existsSync() && File('$target${Platform.pathSeparator}in.bin').lengthSync() == data.length, why: 'whole file');
      expect(File('$target${Platform.pathSeparator}in.bin').readAsBytesSync(), data);
      expect(Directory(target).listSync().where((e) => e.path.endsWith('.lookitpart')), isEmpty);
      // not allowed: no answer, no file
      s.hostingFiles = false;
      final refused = await r.pc.conns.last.putToPhone('put2', target, 'no.bin', bytesOf(1000));
      expect(refused, isNull);
      expect(File('$target${Platform.pathSeparator}no.bin').existsSync(), isFalse);
    } finally {
      await r.close();
    }
  });

  test('two sessions transfer at once and both files are exact', () async {
    final r = await rig();
    final other = FakePc(Directory('${r.base.path}${Platform.pathSeparator}pc2')..createSync(), pcId: '5555555555');
    await other.start();
    try {
      final a = await r.connect();
      final b = await r.connect(other);
      final d1 = bytesOf(2 * 1024 * 1024, 40);
      final d2 = bytesOf(2 * 1024 * 1024, 41);
      final s1 = File('${r.base.path}${Platform.pathSeparator}s1.bin')..writeAsBytesSync(d1);
      final s2 = File('${r.base.path}${Platform.pathSeparator}s2.bin')..writeAsBytesSync(d2);
      final t1 = (await a.uploadPath(FakePc.share, 'one.bin', s1.path))!;
      final t2 = (await b.uploadPath(FakePc.share, 'two.bin', s2.path))!;
      await Future.wait([t1.finished, t2.finished]).timeout(const Duration(seconds: 40));
      expect(t1.state, TransferState.done);
      expect(t2.state, TransferState.done);
      expect(r.pc.fileFor('one.bin').readAsBytesSync(), d1);
      expect(other.fileFor('two.bin').readAsBytesSync(), d2);
    } finally {
      await other.stop();
      await r.close();
    }
  });

  test('the link is replaced during an upload and the file is still exact', () async {
    final r = await rig();
    try {
      final data = bytesOf(6 * 1024 * 1024, 50);
      final src = File('${r.base.path}${Platform.pathSeparator}src.bin')..writeAsBytesSync(data);
      final s = await r.connect();
      final t = (await s.uploadPath(FakePc.share, 'swap.bin', src.path))!;
      await until(() => t.done > 0 || t.isFinal, why: 'upload under way');
      // the other side rings: its pipe replaces the live link
      await r.pc.ringPhone(r.hub);
      await t.finished.timeout(const Duration(seconds: 40));
      expect(t.state, TransferState.done);
      expect(r.pc.fileFor('swap.bin').readAsBytesSync(), data);
    } finally {
      await r.close();
    }
  });

  test('access denied first, then allowed: the upload waits and then finishes', () async {
    final r = await rig();
    try {
      final data = bytesOf(300 * 1024, 60);
      final src = File('${r.base.path}${Platform.pathSeparator}src.bin')..writeAsBytesSync(data);
      r.pc.access = false;
      final s = await r.connect();
      final t = (await s.uploadPath(FakePc.share, 'acc.bin', src.path))!;
      await until(() => t.waitingForAccess || t.isFinal, why: 'denied');
      expect(t.isFinal, isFalse, reason: 'denied is a wait, not a failure');
      expect(r.pc.fileFor('acc.bin').existsSync(), isFalse);
      r.pc.access = true;
      await s.browse(FakePc.share);
      await t.finished.timeout(const Duration(seconds: 30));
      expect(t.state, TransferState.done);
      expect(r.pc.fileFor('acc.bin').readAsBytesSync(), data);
    } finally {
      await r.close();
    }
  });

  for (final before in [true, false]) {
    test('cancel ${before ? 'just before' : 'right after'} the last chunk: no final file, no afterDone', () async {
      final r = await rig();
      try {
        final data = bytesOf(300 * 1024, 70);
        r.pc.fileFor('last.bin').writeAsBytesSync(data);
        final s = await r.connect();
        var after = false;
        late Transfer t;
        void cancel() => s.cancelTransfer(t.id);
        if (before) {
          r.pc.beforeLastChunk = cancel;
        } else {
          r.pc.afterLastChunk = cancel;
        }
        t = (await s.download(RemoteFile(path: '${FakePc.share}\\last.bin', name: 'last.bin', isFolder: false, size: data.length), afterDone: () async {
          after = true;
        }))!;
        await t.finished.timeout(const Duration(seconds: 20));
        await Future<void>.delayed(const Duration(milliseconds: 300));
        expect(t.state, TransferState.cancelled);
        expect(after, isFalse);
        expect(Directory(r.phone.path).listSync().whereType<File>(), isEmpty, reason: 'no final file and no part file');
      } finally {
        await r.close();
      }
    });
  }

  test('a ring after Disconnect does not bring the session back, a new connect does', () async {
    late Rig r;
    r = await rig(
      timings: const Timings(
        backoff: [1],
        backoffUnit: Duration(milliseconds: 30),
        tick: Duration(milliseconds: 200),
        ringIgnore: Duration(milliseconds: 600),
      ),
    );
    try {
      final s = await r.connect();
      await s.disconnect(user: true);
      expect(r.hub.sessions, isEmpty);
      final before = r.pc.connections;
      await r.pc.ringPhone(r.hub);
      await Future<void>.delayed(const Duration(milliseconds: 300));
      expect(r.hub.sessions, isEmpty, reason: 'the redial of the PC is ignored');
      expect(r.pc.connections, before);
      // the user connects again: rings are welcome
      final again = await r.hub.connect('127.0.0.1:${r.pc.port}');
      await until(() => again!.connected, why: 'connected by the user');
      await again!.disconnect(user: true);
      await Future<void>.delayed(const Duration(milliseconds: 700));
      await r.pc.ringPhone(r.hub);
      await until(() => r.hub.questions.isNotEmpty, why: 'the phone asks, grants are gone after Disconnect');
      r.hub.questions.first.reply(QuestionAnswer.allowOnce);
      await until(() => r.hub.sessions.any((x) => x.connected), why: 'ring accepted after the quiet time');
    } finally {
      await r.close();
    }
  });

  test('a different device at the same address is refused, and its files stay out of reach', () async {
    final r = await rig();
    try {
      final s = await r.connect();
      s.hostingFiles = true;
      expect(s.peerId, '1234567890');
      r.pc.backend = DartCryptoBackend();
      r.pc.cutAll();
      await until(() => !s.connected && s.userStopped, why: 'refused');
      expect(s.keyProblem, isTrue);
      expect(s.status.toLowerCase(), contains('different key'));
      expect(s.hostingFiles, isFalse);
      final count = r.pc.connections;
      await Future<void>.delayed(const Duration(milliseconds: 400));
      expect(r.pc.connections, count, reason: 'no redial loop');
      expect(s.peerId, '1234567890');
    } finally {
      await r.close();
    }
  });

  test('a phone answers its top folder with a full path: it is shown, other folders are not mixed in', () async {
    final r = await rig();
    try {
      final s = await r.connect();
      String list(String path) => '$path\t0\t0\u00f0\u00f3\u00f3\u00f3\u00f3';
      await s.browse('');
      await Future<void>.delayed(const Duration(milliseconds: 300));
      await r.pc.conns.last.send(WirePacket.text('files:list', list('/data/app/Lookit')));
      await until(() => s.files.any((f) => f.path == '/data/app/Lookit'), why: 'top folder');
      Directory('${r.pcDir.path}${Platform.pathSeparator}Work').createSync();
      await s.browse('${FakePc.share}\\Work');
      await until(() => s.files.isEmpty, why: 'empty folder');
      await r.pc.conns.last.send(WirePacket.text('files:list', list('${FakePc.share}\\Other\\x')));
      await Future<void>.delayed(const Duration(milliseconds: 200));
      expect(s.files, isEmpty);
    } finally {
      await r.close();
    }
  });
}
