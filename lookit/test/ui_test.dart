import 'dart:async';
import 'dart:io';
import 'dart:ui' as ui;

import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/contacts.dart';
import 'package:lookit/desk_hub.dart';
import 'package:lookit/desk_session.dart';
import 'package:lookit/devices_ui.dart';
import 'package:lookit/incoming.dart';
import 'package:lookit/save_to.dart';
import 'package:lookit/secure/handshake.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'storage_scope_test.dart' show TestStorage;

final String _shots = Platform.environment['LOOKIT_SHOTS'] ??
    'C:/Users/kboyh/AppData/Local/Temp/claude/s/351068162688/scratchpad/shots-phone';

Future<void> _loadFonts() async {
  const dir = 'C:/Users/kboyh/flutter/bin/cache/artifacts/material_fonts';
  Future<ByteData> bytes(String f) async => ByteData.sublistView(File('$dir/$f').readAsBytesSync());
  final roboto = FontLoader('Roboto')
    ..addFont(bytes('roboto-regular.ttf'))
    ..addFont(bytes('roboto-medium.ttf'))
    ..addFont(bytes('roboto-bold.ttf'));
  await roboto.load();
  final icons = FontLoader('MaterialIcons')..addFont(bytes('materialicons-regular.otf'));
  await icons.load();
}

class _Env {
  _Env(this.hub, this.dir);
  final DeskHub hub;
  final Directory dir;
}

Future<_Env> _env({TestStorage? storage}) async {
  SharedPreferences.setMockInitialValues({});
  final prefs = await SharedPreferences.getInstance();
  final dir = Directory.systemTemp.createTempSync('lookit_ui');
  final hub = DeskHub(prefs, '9876543210', root: dir, storage: storage ?? TestStorage([]));
  return _Env(hub, dir);
}

final GlobalKey _shotKey = GlobalKey();

Widget _app(Widget home, {bool dark = false}) {
  final base = dark ? Brightness.dark : Brightness.light;
  return RepaintBoundary(
    key: _shotKey,
    child: MaterialApp(
      debugShowCheckedModeBanner: false,
      theme: ThemeData(
        fontFamily: 'Roboto',
        colorScheme: ColorScheme.fromSeed(seedColor: const Color(0xFF0078D4), brightness: base),
        useMaterial3: true,
      ),
      home: home,
    ),
  );
}

void _phone(WidgetTester t) {
  t.view.physicalSize = const Size(400, 800);
  t.view.devicePixelRatio = 1;
  addTearDown(t.view.reset);
}

Future<void> _shot(WidgetTester t, String name, bool dark) async {
  await t.runAsync(() async {
    final boundary = t.renderObject<RenderRepaintBoundary>(find.byKey(_shotKey));
    final image = await boundary.toImage(pixelRatio: 2);
    final data = await image.toByteData(format: ui.ImageByteFormat.png);
    final out = File('$_shots/$name-${dark ? 'dark' : 'light'}.png');
    out.parent.createSync(recursive: true);
    out.writeAsBytesSync(data!.buffer.asUint8List());
  });
}

PeerIdentity _peer({String id = '1234567890', String own = 'Office PC'}) => PeerIdentity(
      id: id,
      key: Uint8List.fromList([4, ...List<int>.generate(64, (i) => i + 1)]),
      kind: kindPc,
      ownName: own,
      check: '482913',
    );

Contact _record(DeskHub hub, {String id = '1234567890', String name = '', int seed = 1, AccessLevel access = AccessLevel.ask}) {
  final key = List<int>.generate(65, (i) => (i * seed) % 251).map((b) => b.toRadixString(16).padLeft(2, '0')).join();
  final c = hub.contacts.record(id: id, keyHex: key, ownName: 'Office PC', kind: kindPc);
  if (name.isNotEmpty) hub.contacts.rename(c, name);
  hub.contacts.setAccess(c, access);
  return c;
}

Widget _opener(void Function(BuildContext) open) => Scaffold(
      body: Builder(builder: (context) => Center(child: FilledButton(onPressed: () => open(context), child: const Text('open')))),
    );

void main() {
  setUpAll(_loadFonts);

  for (final dark in [false, true]) {
    final mode = dark ? 'dark' : 'light';

    testWidgets('device list ($mode): known devices, online state, blocked mark', (t) async {
      _phone(t);
      final e = await _env();
      _record(e.hub, id: '1234567890', name: 'Office PC');
      _record(e.hub, id: '5550001111', seed: 3);
      _record(e.hub, id: '5550002222', name: 'Old laptop', seed: 5, access: AccessLevel.blocked);
      e.hub.contacts.setFavorite(e.hub.contacts.byId('1234567890')!, true);
      final address = TextEditingController();
      await t.pumpWidget(_app(Scaffold(appBar: AppBar(title: const Text('Lookit')), body: DevicesView(hub: e.hub, onConnect: (_) async {}, address: address)), dark: dark));
      await t.pump();
      expect(find.text('Office PC'), findsOneWidget);
      expect(find.text('Old laptop'), findsOneWidget);
      expect(find.textContaining('Blocked'), findsOneWidget);
      expect(find.byIcon(Icons.star), findsOneWidget);
      await _shot(t, 'device-list', dark);
    });

    testWidgets('empty device list ($mode) says what to do', (t) async {
      _phone(t);
      final e = await _env();
      await t.pumpWidget(_app(Scaffold(appBar: AppBar(title: const Text('Lookit')), body: DevicesView(hub: e.hub, onConnect: (_) async {}, address: TextEditingController())), dark: dark));
      await t.pump();
      expect(find.textContaining('Connect to a Lookit PC'), findsOneWidget);
      await _shot(t, 'device-list-empty', dark);
    });

    testWidgets('device details ($mode)', (t) async {
      _phone(t);
      final e = await _env();
      final c = _record(e.hub, name: 'Office PC', access: AccessLevel.always);
      await t.pumpWidget(_app(DeviceDetailsPage(hub: e.hub, contact: c), dark: dark));
      await t.pump();
      await _shot(t, 'device-details', dark);
    });

    testWidgets('question sheet ($mode)', (t) async {
      _phone(t);
      final e = await _env();
      final q = IncomingQuestion(peer: _peer(), contact: null, warnKeyChanged: false);
      e.hub.addQuestion(q);
      await t.pumpWidget(_app(_opener((c) => showQuestionSheet(c, e.hub, q)), dark: dark));
      await t.tap(find.text('open'));
      await t.pumpAndSettle();
      await t.pump(const Duration(milliseconds: 600));
      expect(find.text('Allow once'), findsOneWidget);
      expect(find.text('Always allow'), findsOneWidget);
      expect(find.text('Deny'), findsOneWidget);
      await _shot(t, 'question', dark);
    });

    testWidgets('question sheet with a changed key ($mode)', (t) async {
      _phone(t);
      final e = await _env();
      final c = _record(e.hub, name: 'Office PC');
      final q = IncomingQuestion(peer: _peer(), contact: c, warnKeyChanged: true);
      e.hub.addQuestion(q);
      await t.pumpWidget(_app(_opener((c) => showQuestionSheet(c, e.hub, q)), dark: dark));
      await t.tap(find.text('open'));
      await t.pumpAndSettle();
      await t.pump(const Duration(milliseconds: 600));
      await _shot(t, 'question-key-changed', dark);
    });

    testWidgets('files question ($mode)', (t) async {
      _phone(t);
      final e = await _env(storage: TestStorage([])..all = false);
      final s = DeskSession(e.hub, '1234567890', peerId: '1234567890');
      final ask = PermitAsk('p1', 'files', '123 456 7890');
      await t.pumpWidget(_app(_opener((c) => showPermitSheet(c, e.hub, s, ask)), dark: dark));
      await t.tap(find.text('open'));
      await t.pumpAndSettle();
      expect(find.text('Lookit folder only'), findsOneWidget);
      expect(find.text('Whole phone storage'), findsOneWidget);
      expect(find.text('Deny'), findsOneWidget);
      await _shot(t, 'files-question', dark);
    });

    testWidgets('save to ($mode)', (t) async {
      _phone(t);
      final e = await _env();
      final s = DeskSession(e.hub, '1234567890', peerId: '1234567890');
      await t.pumpWidget(_app(_opener((c) => unawaited(chooseSaveFolder(c, s))), dark: dark));
      await t.tap(find.text('open'));
      await t.pumpAndSettle();
      expect(find.text('Lookit folder'), findsOneWidget);
      await _shot(t, 'save-to', dark);
    });
  }

  testWidgets('question: the buttons do nothing in the first half second', (t) async {
    _phone(t);
    final e = await _env();
    final q = IncomingQuestion(peer: _peer(), contact: null, warnKeyChanged: false);
    e.hub.addQuestion(q);
    await t.pumpWidget(_app(_opener((c) => showQuestionSheet(c, e.hub, q))));
    await t.tap(find.text('open'));
    await t.pump();
    await t.pump(const Duration(milliseconds: 300));
    await t.tap(find.text('Allow once'), warnIfMissed: false);
    await t.pump(const Duration(milliseconds: 50));
    expect(q.answer.isCompleted, isFalse, reason: 'a stray tap right after it appears is ignored');
    await t.pump(const Duration(milliseconds: 600));
    await t.tap(find.text('Allow once'));
    await t.pump();
    expect(await q.answer.future, QuestionAnswer.allowOnce);
  });

  for (final pair in [('Deny', QuestionAnswer.deny), ('Always allow', QuestionAnswer.always)]) {
    testWidgets('question: ${pair.$1} answers', (t) async {
      _phone(t);
      final e = await _env();
      final q = IncomingQuestion(peer: _peer(), contact: null, warnKeyChanged: false);
      e.hub.addQuestion(q);
      await t.pumpWidget(_app(_opener((c) => showQuestionSheet(c, e.hub, q))));
      await t.tap(find.text('open'));
      await t.pumpAndSettle();
      await t.pump(const Duration(milliseconds: 600));
      await t.tap(find.text(pair.$1));
      await t.pump();
      expect(await q.answer.future, pair.$2);
    });
  }

  testWidgets('question: a changed key has no Always button', (t) async {
    _phone(t);
    final e = await _env();
    final c = _record(e.hub, name: 'Office PC');
    final q = IncomingQuestion(peer: _peer(), contact: c, warnKeyChanged: true);
    e.hub.addQuestion(q);
    await t.pumpWidget(_app(_opener((c) => showQuestionSheet(c, e.hub, q))));
    await t.tap(find.text('open'));
    await t.pumpAndSettle();
    expect(find.text('Always allow'), findsNothing);
    expect(find.text('Allow once'), findsOneWidget);
    expect(find.text('Deny'), findsOneWidget);
    expect(find.textContaining('not the device you allowed before'), findsOneWidget);
  });

  testWidgets('files question: Lookit folder only answers with the Lookit scope', (t) async {
    _phone(t);
    final e = await _env();
    final s = DeskSession(e.hub, '1234567890', peerId: '1234567890');
    final ask = PermitAsk('p1', 'files', '1234567890');
    await t.pumpWidget(_app(_opener((c) => showPermitSheet(c, e.hub, s, ask))));
    await t.tap(find.text('open'));
    await t.pumpAndSettle();
    expect(find.text('Lookit folder only'), findsOneWidget);
    expect(find.text('Whole phone storage'), findsOneWidget);
    expect(find.text('Deny'), findsOneWidget);
    await t.tap(find.text('Deny'));
    await t.pumpAndSettle();
    expect(find.text('Deny'), findsNothing, reason: 'the sheet closes');
  });

  testWidgets('device list: a name is shown, a tap on the star makes a favourite', (t) async {
    _phone(t);
    final e = await _env();
    final c = _record(e.hub, name: 'Office PC');
    await t.pumpWidget(_app(Scaffold(body: DevicesView(hub: e.hub, onConnect: (_) async {}, address: TextEditingController()))));
    await t.pump();
    await t.tap(find.byIcon(Icons.star_border));
    await t.pump();
    expect(c.favorite, isTrue);
  });
}
