import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/access_gate.dart';
import 'package:lookit/contacts.dart';
import 'package:shared_preferences/shared_preferences.dart';

bool _known(String k, String id) => id == 'abc' && k != 'chat';

GateContext ctx({Rights r = Rights.none, bool viewer = false, bool browser = false}) =>
    GateContext(rights: r, weAreViewer: viewer, weAreBrowser: browser, known: _known);

void main() {
  group('gate', () {
    const files = [
      'files:getdrives', 'files:getfile:x', 'files:put:abc', 'files:mkdir:x', 'files:copyfile:x',
      'files:movefile:x', 'files:delete:x',
    ];
    test('files commands need the files right', () {
      for (final c in files) {
        expect(AccessGate.decide(c, ctx()).allowed, false, reason: c);
        expect(AccessGate.decide(c, ctx(r: const Rights(view: true, control: true, clipboard: true))).allowed, false, reason: c);
        expect(AccessGate.decide(c, ctx(r: const Rights(files: true))).allowed, true, reason: c);
      }
    });
    test('view, control, clipboard', () {
      for (final c in ['remote:ack', 'remote:ready', 'remote:resume', 'remote:accept']) {
        expect(AccessGate.decide(c, ctx()).allowed, false, reason: c);
        expect(AccessGate.decide(c, ctx(r: const Rights(view: true))).allowed, true, reason: c);
      }
      expect(AccessGate.decide('remote:input:1', ctx(r: const Rights(view: true))).allowed, false);
      expect(AccessGate.decide('remote:input:1', ctx(r: const Rights(control: true))).allowed, true);
      for (final c in ['remote:cliptext', 'remote:clipon', 'remote:clipoff', 'remote:clipget', 'remote:clipflush', 'remote:clipempty', 'remote:clipboard']) {
        expect(AccessGate.decide(c, ctx()).allowed, false, reason: c);
        expect(AccessGate.decide(c, ctx(r: const Rights(clipboard: true))).allowed, true, reason: c);
      }
    });
    test('viewer and browser only when we asked', () {
      for (final c in ['remote:frame', 'remote:delta', 'remote:region', 'remote:cursor', 'remote:stop', 'remote:h264']) {
        expect(AccessGate.decide(c, ctx()).allowed, false, reason: c);
        expect(AccessGate.decide(c, ctx(viewer: true)).allowed, true, reason: c);
      }
      for (final c in ['files:list', 'files:closed', 'files:access']) {
        expect(AccessGate.decide(c, ctx()).allowed, false, reason: c);
        expect(AccessGate.decide(c, ctx(browser: true)).allowed, true, reason: c);
      }
    });
    test('basic commands and ids', () {
      expect(AccessGate.decide('msg:hi', ctx()).allowed, true);
      expect(AccessGate.decide('File:abc:n:1:0', ctx()).allowed, false);
      expect(AccessGate.decide('permit-answer:zzz:allow', ctx()).allowed, false);
      expect(AccessGate.decide('permit-answer:abc:allow', ctx()).allowed, true);
      expect(AccessGate.decide('files:resume:abc', ctx()).allowed, true);
      expect(AccessGate.decide('files:resume:zzz', ctx()).allowed, false);
    });
    test('unknown is refused', () {
      expect(AccessGate.decide('wat:1', ctx(r: const Rights(view: true, control: true, clipboard: true, files: true))).allowed, false);
    });
  });

  group('contacts', () {
    test('migration keeps favourites, drops trust', () async {
      SharedPreferences.setMockInitialValues({
        'lookit.favorites': ['1112223334\tMum'],
        'lookit.recent': ['5556667778'],
        'lookit.trusted': ['1112223334'],
        'lookit.control': ['1112223334'],
      });
      final p = await SharedPreferences.getInstance();
      final b = ContactBook(p);
      expect(b.all.length, 2);
      expect(b.byId('1112223334')!.favorite, true);
      expect(b.byId('1112223334')!.access, AccessLevel.ask);
      expect(p.getStringList('lookit.trusted'), isNull);
    });
    test('key rules', () async {
      SharedPreferences.setMockInitialValues({});
      final b = ContactBook(await SharedPreferences.getInstance());
      b.record(id: '1111111111', keyHex: 'aa', ownName: 'X', kind: 1);
      expect(b.lookup('1111111111', 'bb').match, KeyMatch.keyChanged);
      expect(b.lookup('2222222222', 'aa').match, KeyMatch.idChanged);
      final c = b.byId('1111111111')!;
      b.setAccess(c, AccessLevel.full);
      b.setScope(c, FileScope.storage);
      b.record(id: '1111111111', keyHex: 'bb', ownName: 'X', kind: 1, acceptNewKey: true);
      expect(c.access, AccessLevel.ask);
      expect(c.scope, FileScope.lookit);
    });
    test('grants expire, mutes and busy', () {
      var now = DateTime(2030);
      final s = AccessState(now: () => now);
      s.allow('k', 'once', const Rights(), FileScope.lookit);
      s.linkDropped('k');
      now = now.add(const Duration(minutes: 9));
      expect(s.grantFor('k'), isNotNull);
      now = now.add(const Duration(minutes: 2));
      expect(s.grantFor('k'), isNull);
      s.mute('k', '1');
      expect(s.isMuted('k', '9'), true);
      now = now.add(const Duration(minutes: 6));
      expect(s.isMuted('k', '1'), false);
      final v = decideIncoming(
          lookup: Lookup(KeyMatch.newDevice, null), keyHex: 'k', id: '1', state: s, ownKey: false, openQuestions: 3, questionOpenForDevice: false);
      expect(v.reason, 'busy');
    });
  });
}
