import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/desk_hub.dart';
import 'package:lookit/desk_session.dart';
import 'package:lookit/main.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'fake_pc.dart';

void main() {
  testWidgets('the switcher lists two sessions and switches between them', (tester) async {
    late Directory base;
    late FakePc one;
    late FakePc two;
    late DeskHub hub;
    late DeskSession a;
    late DeskSession b;
    await tester.runAsync(() async {
      SharedPreferences.setMockInitialValues({});
      final prefs = await SharedPreferences.getInstance();
      base = Directory.systemTemp.createTempSync('lookit_switch');
      one = FakePc(Directory('${base.path}${Platform.pathSeparator}a')..createSync(), pcId: '1111111111');
      two = FakePc(Directory('${base.path}${Platform.pathSeparator}b')..createSync(), pcId: '2222222222');
      await one.start();
      await two.start();
      hub = DeskHub(prefs, '9876543210',
          root: Directory('${base.path}${Platform.pathSeparator}phone')..createSync());
      hub.start(events: false);
      a = (await hub.connect('127.0.0.1:${one.port}'))!;
      b = (await hub.connect('127.0.0.1:${two.port}'))!;
      for (var i = 0; i < 300 && !(a.connected && b.connected); i++) {
        await Future<void>.delayed(const Duration(milliseconds: 10));
      }
    });
    expect(a.connected && b.connected, isTrue);
    expect(hub.active, b);

    await tester.pumpWidget(LookitApp(hub: hub));
    await tester.pump();
    // the title is the switcher button
    await tester.tap(find.byIcon(Icons.arrow_drop_down));
    await tester.pumpAndSettle();
    expect(find.text('Connections'), findsWidgets);
    expect(find.text('111 111 1111'), findsWidgets);
    expect(find.text('222 222 2222'), findsWidgets);

    await tester.tap(find.text('111 111 1111').last);
    await tester.pumpAndSettle();
    expect(hub.active, a);
    expect(a.visible, isTrue);
    expect(b.visible, isFalse);

    await tester.pumpWidget(const SizedBox());
    await tester.runAsync(() async {
      hub.dispose();
      await one.stop();
      await two.stop();
      try {
        base.deleteSync(recursive: true);
      } catch (_) {}
    });
    await tester.pump(const Duration(seconds: 1));
  });
}
