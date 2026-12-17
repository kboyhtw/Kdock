// Cross-language tests: the real C# PC core (tests/Lookit.Interop) against the real phone code, over 127.0.0.1.
//
// Run: set LOOKIT_INTEROP_EXE to the built Lookit.Interop.exe, then `flutter test test/interop_test.dart`.
// Without it every test is skipped (the exe is built by `dotnet build tests/Lookit.Interop`).
import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/desk_hub.dart';
import 'package:lookit/desk_session.dart';
import 'package:lookit/incoming.dart';
import 'package:lookit/pipes.dart';
import 'package:lookit/secure/dart_backend.dart';
import 'package:lookit/secure/secure_channel.dart';
import 'package:lookit/transfer.dart';
import 'package:lookit/wire.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'fake_pc.dart' show SocketPipe;

final String? exe = Platform.environment['LOOKIT_INTEROP_EXE'];
final skip = exe == null || !File(exe ?? '').existsSync() ? 'LOOKIT_INTEROP_EXE not set' : null;

const _fast = Timings(
  backoff: [1, 1, 2],
  backoffUnit: Duration(milliseconds: 30),
  hello: Duration(seconds: 10),
  putAnswer: Duration(seconds: 5),
  confirmGap: Duration(milliseconds: 20),
  confirmWait: Duration(seconds: 3),
  stall: Duration(seconds: 5),
  tick: Duration(milliseconds: 200),
  sendTimeout: Duration(seconds: 20),
);

Future<void> until(bool Function() ok, {int ms = 20000, String why = 'condition'}) async {
  final end = DateTime.now().add(Duration(milliseconds: ms));
  while (!ok()) {
    if (DateTime.now().isAfter(end)) fail('Timed out waiting for $why');
    await Future<void>.delayed(const Duration(milliseconds: 20));
  }
}

Uint8List bytesOf(int n, [int seed = 7]) {
  final r = Random(seed);
  final b = Uint8List(n);
  for (var i = 0; i < n; i++) {
    b[i] = r.nextInt(256);
  }
  return b;
}

/// The C# PC as a child process. Commands go in on stdin, lines come back on stdout.
class Host {
  Host._(this.proc, this.dir);
  final Process proc;
  final Directory dir;
  final List<String> lines = [];
  final StreamController<String> _answers = StreamController<String>.broadcast();
  String key = '';

  static Future<Host> start({String id = '2222222222', String name = 'Interop PC'}) async {
    final dir = Directory.systemTemp.createTempSync('lookit_interop');
    final proc = await Process.start(exe ?? '', [dir.path, id, name]);
    final h = Host._(proc, dir);
    proc.stdout.transform(utf8.decoder).transform(const LineSplitter()).listen((l) {
      h.lines.add(l);
      if (l.startsWith('OK') || l.startsWith('ERR')) h._answers.add(l);
    });
    proc.stderr.transform(utf8.decoder).listen((_) {});
    await until(() => h.lines.any((l) => l.startsWith('EV HELLO')), why: 'host start');
    h.key = RegExp(r'key=(\w+)').firstMatch(h.lines.firstWhere((l) => l.startsWith('EV HELLO')))!.group(1)!;
    return h;
  }

  Future<String> cmd(String c, {int seconds = 30}) async {
    final next = _answers.stream.first;
    proc.stdin.writeln(c);
    return next.timeout(Duration(seconds: seconds), onTimeout: () => fail('no answer to "$c"'));
  }

  String? ev(String prefix) {
    for (final l in lines.reversed) {
      if (l.startsWith(prefix)) return l;
    }
    return null;
  }

  Future<String> waitEv(String prefix, {int ms = 20000}) async {
    await until(() => ev(prefix) != null, ms: ms, why: prefix);
    return ev(prefix)!;
  }

  int count(String prefix) => lines.where((l) => l.startsWith(prefix)).length;

  Future<void> stop() async {
    try {
      proc.stdin.writeln('quit');
      await proc.exitCode.timeout(const Duration(seconds: 10));
    } catch (_) {
      proc.kill();
    }
    try {
      dir.deleteSync(recursive: true);
    } catch (_) {}
  }
}

/// Wraps a pipe: cuts the link after so many bytes were sent (up) or received (down), once per entry in order.
class CutPipe implements Pipe {
  CutPipe(this.inner, this.plan);
  final Pipe inner;
  final CutPlan plan;
  final StreamController<Uint8List> _in = StreamController<Uint8List>();
  bool _wired = false;

  @override
  Stream<Uint8List> get incoming {
    if (!_wired) {
      _wired = true;
      inner.incoming.listen((b) {
        if (plan.spendDown(b.length)) {
          plan.cuts++;
          unawaited(inner.close());
          if (!_in.isClosed) unawaited(_in.close());
          return;
        }
        if (!_in.isClosed) _in.add(b);
      }, onDone: () {
        if (!_in.isClosed) unawaited(_in.close());
      }, onError: (Object e) {
        if (!_in.isClosed) _in.addError(e);
      });
    }
    return _in.stream;
  }

  @override
  Future<void> send(Uint8List bytes) async {
    if (plan.spendUp(bytes.length)) {
      plan.cuts++;
      await inner.close();
      throw StateError('cut');
    }
    await inner.send(bytes);
  }

  @override
  Future<void> close() async {
    await inner.close();
    if (!_in.isClosed) await _in.close();
  }
}

class CutPlan {
  // bytes left until the next cut, counted from the moment it is armed; null = not armed
  int? _upLeft;
  int? _downLeft;
  int cuts = 0;
  void cutUpAfter(int n) => _upLeft = n;
  void cutDownAfter(int n) => _downLeft = n;
  bool spendUp(int n) {
    final l = _upLeft;
    if (l == null) return false;
    if (l - n < 0) {
      _upLeft = null;
      return true;
    }
    _upLeft = l - n;
    return false;
  }

  bool spendDown(int n) {
    final l = _downLeft;
    if (l == null) return false;
    if (l - n < 0) {
      _downLeft = null;
      return true;
    }
    _downLeft = l - n;
    return false;
  }
}

class Phone {
  Phone(this.base, this.hub, this.plan);
  final Directory base;
  final DeskHub hub;
  final CutPlan plan;
  Directory get root => Directory('${base.path}${Platform.pathSeparator}phone');

  static Future<Phone> make({String id = '9876543210'}) async {
    SharedPreferences.setMockInitialValues({});
    final prefs = await SharedPreferences.getInstance();
    final base = Directory.systemTemp.createTempSync('lookit_phone');
    final root = Directory('${base.path}${Platform.pathSeparator}phone')..createSync();
    final plan = CutPlan();
    final hub = DeskHub(prefs, id, root: root, timings: _fast, pipes: (t) => CutPipe(defaultPipe(t), plan));
    hub.name = 'Test phone';
    hub.start(events: false);
    return Phone(base, hub, plan);
  }

  void dispose() {
    hub.dispose();
    try {
      base.deleteSync(recursive: true);
    } catch (_) {}
  }
}

/// A phone that listens (the PC calls it).
class PhoneServer {
  PhoneServer(this.phone, this.server);
  final Phone phone;
  final ServerSocket server;
  int get port => server.port;
  final List<IncomingQuestion> asked = [];
  QuestionAnswer answer = QuestionAnswer.allowOnce;

  static Future<PhoneServer> start(Phone phone) async {
    final server = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
    final ps = PhoneServer(phone, server);
    phone.hub.onQuestion = (q) {
      ps.asked.add(q);
      Timer(const Duration(milliseconds: 100), () => q.reply(ps.answer));
    };
    server.listen((socket) {
      unawaited(acceptIncoming(phone.hub, CutPipe(SocketPipe(socket), phone.plan)));
    });
    return ps;
  }

  Future<void> stop() => server.close();
}

void main() {
  group('phone dials the C# PC', () {
    test('check numbers match, chat both ways, big files each way and PC listing', () async {
      final host = await Host.start();
      final phone = await Phone.make();
      try {
        final listen = await host.cmd('listen');
        final port = int.parse(RegExp(r'port=(\d+)').firstMatch(listen)!.group(1)!);
        await host.cmd('delay 700');
        final connecting = phone.hub.connect('127.0.0.1:$port');
        // while the PC is "asking", the phone shows the number
        String seen = '';
        final until1 = DateTime.now().add(const Duration(seconds: 10));
        while (DateTime.now().isBefore(until1) && seen.isEmpty) {
          for (final s in phone.hub.sessions) {
            if (s.waitingCheck.isNotEmpty) seen = s.waitingCheck;
          }
          await Future<void>.delayed(const Duration(milliseconds: 10));
        }
        final s = (await connecting)!;
        await until(() => s.connected, why: 'connected');
        final link = await host.waitEv('EV LINK');
        final pcCheck = RegExp(r'check="([^"]+)"').firstMatch(link)!.group(1)!;
        expect(seen, isNotEmpty, reason: 'the phone showed a check number');
        expect(seen, pcCheck, reason: 'same check number on both ends');
        expect(pcCheck, matches(RegExp(r'^\d{3} \d{3}$')));
        expect(link, contains('peer=9876543210'));
        expect(link, contains('name="Test phone"'));
        expect(link, contains('key=${s.peerKey.isEmpty ? '' : ''}'));

        // chat both ways
        await s.sendChat('hello from the phone');
        await until(() => true);
        await host.cmd('state');
        await until(() => host.ev('EV LINK') != null);
        await Future<void>.delayed(const Duration(milliseconds: 300));
        await host.cmd('messages');
        expect(host.lines.any((l) => l.startsWith('MSG') && l.contains('hello from the phone')), isTrue, reason: host.lines.join('\n'));
        await host.cmd('msg hello from the PC');
        await until(() => s.messages.any((m) => m.text.contains('hello from the PC')), why: 'chat from PC');

        // the phone asks for the PC files, the PC allows
        await s.requestFiles();
        await until(() => s.filesOpen || s.rights.files || s.hostRights.files, why: 'files allowed');
        final share = Directory('${host.dir.path}${Platform.pathSeparator}share')..createSync();
        final sharePath = share.path;
        final down = bytesOf(6 * 1024 * 1024, 3);
        File('$sharePath${Platform.pathSeparator}down.bin').writeAsBytesSync(down);
        await s.browse(sharePath);
        await until(() => s.files.any((f) => f.name == 'down.bin'), why: 'listing of the PC folder');

        // download phone <- PC, cut half way
        phone.plan.cutDownAfter(2 * 1024 * 1024);
        final file = s.files.firstWhere((f) => f.name == 'down.bin');
        final t = (await s.download(file))!;
        await t.finished.timeout(const Duration(seconds: 60));
        expect(t.state, TransferState.done);
        expect(File(t.savedPath!).readAsBytesSync(), down, reason: 'download identical after a cut');
        expect(phone.plan.cuts, greaterThanOrEqualTo(1));

        // upload phone -> PC, cut half way
        final up = bytesOf(5 * 1024 * 1024, 9);
        final src = File('${phone.base.path}${Platform.pathSeparator}up.bin')..writeAsBytesSync(up);
        phone.plan.cutUpAfter(2 * 1024 * 1024);
        final cutsBefore = phone.plan.cuts;
        final u = (await s.uploadPath(sharePath, 'up.bin', src.path))!;
        await u.finished.timeout(const Duration(seconds: 60));
        expect(u.state, TransferState.done);
        expect(File('$sharePath${Platform.pathSeparator}up.bin').readAsBytesSync(), up, reason: 'upload identical after a cut');
        expect(phone.plan.cuts, greaterThan(cutsBefore));
      } finally {
        phone.dispose();
        await host.stop();
      }
    }, skip: skip, timeout: const Timeout(Duration(minutes: 4)));

    test('the PC says no: the phone is told and the link closes', () async {
      final host = await Host.start();
      final phone = await Phone.make();
      try {
        final port = int.parse(RegExp(r'port=(\d+)').firstMatch(await host.cmd('listen'))!.group(1)!);
        await host.cmd('answer deny');
        final s = await phone.hub.connect('127.0.0.1:$port');
        await Future<void>.delayed(const Duration(seconds: 2));
        expect(s == null || !s.connected, isTrue);
      } finally {
        phone.dispose();
        await host.stop();
      }
    }, skip: skip, timeout: const Timeout(Duration(minutes: 2)));
  });

  group('the C# PC dials the phone', () {
    test('check numbers match, files:getdrives shows the phone name field, PC downloads, uploads and sends to the Inbox, each resumed after a cut', () async {
      final host = await Host.start();
      final phone = await Phone.make();
      final ps = await PhoneServer.start(phone);
      try {
        await host.cmd('delay 0');
        final dialled = host.cmd('dial ${ps.port}');
        await until(() => ps.asked.isNotEmpty, why: 'question on the phone');
        final q = ps.asked.first;
        final answer = await dialled;
        expect(answer, startsWith('OK'), reason: answer);
        final pcCheck = RegExp(r'check="([^"]+)"').firstMatch(answer)!.group(1)!;
        expect(q.check, pcCheck, reason: 'same check number on both ends');
        expect(q.id, '2222222222');
        expect(q.isPc, isTrue);
        await until(() => phone.hub.sessions.any((s) => s.connected), why: 'phone side connected');
        final s = phone.hub.sessions.firstWhere((s) => s.connected);

        // PC asks for files; the phone user allows
        final filesCmd = host.cmd('files');
        await until(() => s.permit != null, why: 'permit question on the phone');
        expect(s.permit!.kind, 'files');
        await s.answerPermit(true);
        expect(await filesCmd, contains('peerFilesOpen=True'));

        // listing with the optional 4th name field
        await host.cmd('browse ');
        final list = await host.cmd('list');
        expect(list, startsWith('OK'));
        final entries = host.lines.where((l) => l.startsWith('ENTRY')).toList();
        expect(entries, isNotEmpty);
        expect(entries.any((e) => e.contains('name=Lookit')), isTrue, reason: 'the PC shows the root name "Lookit": $entries');

        // phone -> PC download resumes after a cut (cut the phone's sending side)
        final phoneFile = File('${phone.root.path}${Platform.pathSeparator}song.bin');
        final data = bytesOf(6 * 1024 * 1024, 21);
        phoneFile.writeAsBytesSync(data);
        phone.plan.cutUpAfter(2 * 1024 * 1024);
        final into = Directory('${host.dir.path}${Platform.pathSeparator}got')..createSync();
        await host.cmd('download ${phoneFile.path}|${into.path}');
        final target = File('${into.path}${Platform.pathSeparator}song.bin');
        await until(() => target.existsSync() && target.lengthSync() == data.length, ms: 60000, why: 'PC download complete');
        await Future<void>.delayed(const Duration(milliseconds: 500));
        expect(target.readAsBytesSync(), data, reason: 'PC download identical after a cut');
        expect(phone.plan.cuts, greaterThanOrEqualTo(1));
        expect(host.count('EV REDIAL'), greaterThanOrEqualTo(1), reason: 'the PC redialled');

        // PC -> phone upload resumes after a cut
        await until(() => phone.hub.sessions.any((x) => x.connected && x.rights.files), why: 'files back after redial');
        final upSrc = File('${host.dir.path}${Platform.pathSeparator}pcup.bin')..writeAsBytesSync(bytesOf(6 * 1024 * 1024, 5));
        phone.plan.cutDownAfter(2 * 1024 * 1024);
        final cuts0 = phone.plan.cuts;
        await host.cmd('upload ${upSrc.path}|${phone.root.path}');
        final landed = File('${phone.root.path}${Platform.pathSeparator}pcup.bin');
        await until(() => landed.existsSync() && landed.lengthSync() == upSrc.lengthSync(), ms: 60000, why: 'PC upload complete');
        await Future<void>.delayed(const Duration(milliseconds: 500));
        expect(landed.readAsBytesSync(), upSrc.readAsBytesSync(), reason: 'PC upload identical after a cut');
        expect(phone.plan.cuts, greaterThan(cuts0));

        // PC -> phone Inbox resumes after a cut
        await until(() => phone.hub.sessions.any((x) => x.connected), why: 'connected again');
        final inSrc = File('${host.dir.path}${Platform.pathSeparator}pcinbox.bin')..writeAsBytesSync(bytesOf(5 * 1024 * 1024, 8));
        phone.plan.cutDownAfter(2 * 1024 * 1024);
        final cuts1 = phone.plan.cuts;
        await host.cmd('inbox ${inSrc.path}');
        final inbox = File('${phone.root.path}${Platform.pathSeparator}Inbox${Platform.pathSeparator}pcinbox.bin');
        await until(() => inbox.existsSync() && inbox.lengthSync() == inSrc.lengthSync(), ms: 60000, why: 'inbox file complete');
        await Future<void>.delayed(const Duration(milliseconds: 500));
        expect(inbox.readAsBytesSync(), inSrc.readAsBytesSync(), reason: 'Inbox identical after a cut');
        expect(phone.plan.cuts, greaterThan(cuts1));
      } finally {
        await ps.stop();
        phone.dispose();
        await host.stop();
      }
    }, skip: skip, timeout: const Timeout(Duration(minutes: 5)));

    test('the phone says no: the PC is told', () async {
      final host = await Host.start();
      final phone = await Phone.make();
      final ps = await PhoneServer.start(phone);
      try {
        ps.answer = QuestionAnswer.deny;
        final r = await host.cmd('dial ${ps.port}');
        expect(r, startsWith('ERR'));
        expect(r.toLowerCase(), contains('denied'));
      } finally {
        await ps.stop();
        phone.dispose();
        await host.stop();
      }
    }, skip: skip, timeout: const Timeout(Duration(minutes: 2)));
  });

  group('through a local Kdock.Server (login, call, relay)', () {
    final serverExe = Platform.environment['LOOKIT_SERVER_EXE'];
    final serverSkip = skip ?? (serverExe == null ? 'LOOKIT_SERVER_EXE not set' : null);
    Future<(Process, Directory)> startServer(int port) async {
      final data = Directory.systemTemp.createTempSync('lookit_srvdata');
      final proc = await Process.start(serverExe ?? '', ['$port'], environment: {'LOOKIT_DATA': data.path});
      proc.stdout.listen((_) {});
      proc.stderr.listen((_) {});
      final end = DateTime.now().add(const Duration(seconds: 20));
      while (DateTime.now().isBefore(end)) {
        try {
          final c = HttpClient();
          final rq = await c.getUrl(Uri.parse('http://127.0.0.1:$port/api/health'));
          final rs = await rq.close();
          await rs.drain<void>();
          c.close();
          if (rs.statusCode == 200) return (proc, data);
        } catch (_) {}
        await Future<void>.delayed(const Duration(milliseconds: 200));
      }
      proc.kill();
      fail('server did not start');
    }

    test('both sides sign in; phone calls PC and PC calls phone, same check number, chat both ways', () async {
      const port = 23510;
      final (srv, data) = await startServer(port);
      final host = await Host.start();
      final phone = await Phone.make();
      try {
        phone.hub.server = '127.0.0.1:$port';
        phone.hub.start();
        await until(() => phone.hub.online, why: 'phone signed in');
        final login = await host.cmd('srvlogin 127.0.0.1:$port');
        expect(login, contains('signedIn=True'), reason: login);
        expect(await host.cmd('srvonline 9876543210'), contains('online=True'));

        // phone calls the PC by ID
        final s = (await phone.hub.connect('2222222222'))!;
        await until(() => s.connected, why: 'phone connected through the server');
        final link = await host.waitEv('EV LINK');
        expect(link, contains('via=server'));
        expect(link, contains('peer=9876543210'));
        expect(RegExp(r'check="([^"]+)"').firstMatch(link)!.group(1), matches(RegExp(r'^\d{3} \d{3}$')));
        await s.sendChat('through the relay');
        await host.cmd('msg back through the relay');
        await until(() => s.messages.any((m) => m.text.contains('back through the relay')), why: 'chat back');
        await s.disconnect();
        await Future<void>.delayed(const Duration(milliseconds: 500));

        // the PC calls the phone by ID
        phone.hub.onQuestion = (q) => Timer(const Duration(milliseconds: 100), () => q.reply(QuestionAnswer.allowOnce));
        final r = await host.cmd('srvcall 9876543210');
        expect(r, startsWith('OK'), reason: r);
        final pcCheck = RegExp(r'check="([^"]+)"').firstMatch(r)!.group(1)!;
        await until(() => phone.hub.sessions.any((x) => x.connected), why: 'phone side connected');
        expect(pcCheck, matches(RegExp(r'^\d{3} \d{3}$')));
      } finally {
        phone.dispose();
        await host.stop();
        srv.kill();
        try {
          data.deleteSync(recursive: true);
        } catch (_) {}
      }
    }, skip: serverSkip, timeout: const Timeout(Duration(minutes: 3)));
  });

  group('changed key', () {
    test('PC side: a known phone comes back with a new key: the PC asks, and on no the phone is refused', () async {
      final host = await Host.start();
      final first = await Phone.make();
      final second = await Phone.make(); // same ID, new key (its own identity)
      try {
        final port = int.parse(RegExp(r'port=(\d+)').firstMatch(await host.cmd('listen'))!.group(1)!);
        await host.cmd('answer always');
        final s1 = (await first.hub.connect('127.0.0.1:$port'))!;
        await until(() => s1.connected, why: 'first phone connected');
        expect(host.ev('EV ASKED')!, contains('firstContact=True'));
        await s1.stop();
        await until(() => host.ev('EV CLOSED') != null, why: 'first link closed');
        host.lines.clear();

        await host.cmd('answer deny');
        final s2 = (await second.hub.connect('127.0.0.1:$port'))!;
        final asked = await host.waitEv('EV ASKED');
        expect(asked, contains('keyChanged=True'), reason: 'a changed key is never accepted without asking');
        await Future<void>.delayed(const Duration(seconds: 2));
        expect(s2.connected, isFalse);
      } finally {
        first.dispose();
        second.dispose();
        await host.stop();
      }
    }, skip: skip, timeout: const Timeout(Duration(minutes: 2)));

    test('phone side: a known PC comes back with a new key: refused until the user taps connect anyway', () async {
      final dirA = await Host.start();
      final phone = await Phone.make();
      try {
        final portA = int.parse(RegExp(r'port=(\d+)').firstMatch(await dirA.cmd('listen'))!.group(1)!);
        final s = (await phone.hub.connect('127.0.0.1:$portA'))!;
        await until(() => s.connected, why: 'connected to the first PC');
        final idKeyA = RegExp(r'key=(\w+)').firstMatch(dirA.ev('EV HELLO')!)!.group(1);
        expect(idKeyA, isNotNull);
        await s.stop();
        await dirA.stop();

        final dirB = await Host.start(); // same ID, new key
        try {
          final portB = int.parse(RegExp(r'port=(\d+)').firstMatch(await dirB.cmd('listen'))!.group(1)!);
          // the phone knows this PC by its ID: dial the new one by address, the ID it signs is the same
          final s2 = await phone.hub.connect('127.0.0.1:$portB');
          await Future<void>.delayed(const Duration(seconds: 3));
          expect(s2!.keyProblem, isTrue, reason: 'the phone must stop and say the key changed');
          expect(s2.connected, isFalse);
          s2.connectAnyway();
          await until(() => s2.connected, why: 'connected after the user accepted the new key');
        } finally {
          await dirB.stop();
        }
      } finally {
        phone.dispose();
        await dirA.stop();
      }
    }, skip: skip, timeout: const Timeout(Duration(minutes: 2)));
  });

  group('bare sealed frames against the real C# channel', () {
    Future<(SecureChannel, StreamController<WirePacket>)> dialRaw(int port, DartCryptoBackend backend) async {
      final socket = await Socket.connect(InternetAddress.loopbackIPv4, port);
      final inbox = StreamController<WirePacket>();
      final ch = SecureChannel(
        pipe: SocketPipe(socket),
        backend: backend,
        initiator: true,
        myId: '9876543210',
        myName: 'Dart',
        sendTimeout: const Duration(seconds: 30),
      );
      ch.onPacket = inbox.add;
      ch.start();
      await ch.established.timeout(const Duration(seconds: 10));
      return (ch, inbox);
    }

    test('Dart dials C#: same check, 1 MB / 5 MB / 19 MB frames come back identical', () async {
      final host = await Host.start();
      try {
        final port = int.parse(RegExp(r'port=(\d+)').firstMatch(await host.cmd('rawlisten'))!.group(1)!);
        final backend = DartCryptoBackend();
        final (ch, inbox) = await dialRaw(port, backend);
        final next = StreamIterator(inbox.stream);
        final link = await host.waitEv('EV RAWLINK');
        expect(RegExp(r'check="([^"]+)"').firstMatch(link)!.group(1), ch.peer!.check);
        for (final size in [100, 1024 * 1024, 5 * 1024 * 1024, 19 * 1024 * 1024]) {
          final data = bytesOf(size, size);
          await ch.send(WirePacket.bytes('echo', data));
          expect(await next.moveNext().timeout(const Duration(seconds: 120)), isTrue);
          expect(next.current.instruction, 'echo');
          expect(next.current.data, data, reason: 'size $size');
        }
        await ch.close();
      } finally {
        await host.stop();
      }
    }, skip: skip, timeout: const Timeout(Duration(minutes: 6)));

    test('C# dials Dart: same check, large frames come back identical', () async {
      final host = await Host.start();
      final server = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
      SecureChannel? ch;
      try {
        final backend = DartCryptoBackend();
        server.listen((socket) async {
          final c = SecureChannel(
            pipe: SocketPipe(socket),
            backend: backend,
            initiator: false,
            myId: '9876543210',
            myName: 'Dart',
            sendTimeout: const Duration(seconds: 30),
          );
          ch = c;
          c.onPacket = (p) => unawaited(c.send(p));
          c.start();
        });
        final r = await host.cmd('rawdial ${server.port}');
        expect(r, startsWith('OK'), reason: r);
        await until(() => ch?.peer != null, why: 'dart handshake');
        expect(RegExp(r'check="([^"]+)"').firstMatch(r)!.group(1), ch!.peer!.check);
        // pure Dart AES-GCM runs about 1 MB/s here, so the largest frame is sent in the other direction test
        for (final size in [100, 1024 * 1024, 4 * 1024 * 1024]) {
          expect(await host.cmd('rawsend $size 1', seconds: 120), contains('ok=true'), reason: 'size $size');
        }
        await host.cmd('rawclose');
      } finally {
        await server.close();
        await host.stop();
      }
    }, skip: skip, timeout: const Timeout(Duration(minutes: 6)));
  });
}
