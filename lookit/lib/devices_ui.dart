import 'dart:async';

import 'package:flutter/material.dart';

import 'contacts.dart';
import 'desk_hub.dart';
import 'desk_session.dart';
import 'incoming.dart';
import 'secure/handshake.dart' show kindPhone;

const Color onlineGreen = Color(0xFF3DDC84);

/// "123 456" from "123456"; anything else is shown as is.
String groupCheck(String check) {
  if (RegExp(r'^\d{6}$').hasMatch(check)) return '${check.substring(0, 3)} ${check.substring(3)}';
  return check;
}

String accessText(AccessLevel level) {
  switch (level) {
    case AccessLevel.ask:
      return 'Ask every time';
    case AccessLevel.always:
      return 'Always allow';
    case AccessLevel.full:
      return 'Full control';
    case AccessLevel.blocked:
      return 'Blocked';
  }
}

String scopeText(FileScope scope) => scope == FileScope.storage ? 'Whole phone storage' : 'Lookit folder only';

/// The first page: devices you know (favourites first), a search box and a field for a new ID or address.
class DevicesView extends StatefulWidget {
  const DevicesView({super.key, required this.hub, required this.onConnect, required this.address});

  final DeskHub hub;
  final Future<void> Function(String input) onConnect;
  final TextEditingController address;

  @override
  State<DevicesView> createState() => _DevicesViewState();
}

class _DevicesViewState extends State<DevicesView> {
  String _search = '';

  DeskHub get hub => widget.hub;

  @override
  Widget build(BuildContext context) {
    final s = hub.active;
    final pending = s != null && !s.opened ? s : null;
    final connectedKeys = {
      for (final x in hub.sessions)
        if (x.connected && x.peerKey.isNotEmpty) x.peerKey,
    };
    final list = hub.contacts.sorted(connected: connectedKeys, search: _search);
    final shown = pending?.status ?? hub.message;
    return ListView(
      padding: const EdgeInsets.fromLTRB(16, 8, 16, 24),
      children: [
        if (hub.idChanged)
          Card(
            color: Theme.of(context).colorScheme.tertiaryContainer,
            child: ListTile(
              leading: const Icon(Icons.info_outline),
              title: const Text('Your Lookit ID changed'),
              subtitle: Text('Your new ID is ${hub.groupedId}. Tell the people who connect to you.'),
              trailing: TextButton(
                onPressed: () {
                  hub.dismissIdChanged();
                },
                child: const Text('OK'),
              ),
            ),
          ),
        if (pending != null) WaitingCard(session: pending),
        TextField(
          controller: widget.address,
          keyboardType: TextInputType.text,
          decoration: InputDecoration(
            labelText: 'Lookit ID or address',
            hintText: '10-digit ID, or 192.168.1.20',
            border: const OutlineInputBorder(),
            suffixIcon: IconButton(
              tooltip: 'Connect',
              icon: const Icon(Icons.arrow_forward),
              onPressed: () => unawaited(widget.onConnect(widget.address.text)),
            ),
          ),
          onSubmitted: (value) => unawaited(widget.onConnect(value)),
        ),
        if (shown.isNotEmpty && (pending == null || (pending.waitingCheck.isEmpty && !pending.keyProblem)))
          Padding(padding: const EdgeInsets.only(top: 8), child: Text(shown)),
        const SizedBox(height: 16),
        if (hub.contacts.all.isNotEmpty) ...[
          TextField(
            decoration: const InputDecoration(
              prefixIcon: Icon(Icons.search),
              hintText: 'Search by name or ID',
              border: OutlineInputBorder(),
              isDense: true,
            ),
            onChanged: (v) => setState(() => _search = v),
          ),
          const SizedBox(height: 8),
        ],
        for (final c in list) _tile(c),
        if (hub.contacts.all.isEmpty && hub.sessions.isEmpty)
          const Padding(
            padding: EdgeInsets.only(top: 24),
            child: Text(
              'Connect to a Lookit PC to chat, browse its files, and watch its screen. Sharing this phone’s screen comes later.',
              textAlign: TextAlign.center,
            ),
          ),
      ],
    );
  }

  Widget _tile(Contact c) {
    final session = c.key.isNotEmpty ? hub.sessionForKey(c.key) : hub.sessionFor(c.id);
    final live = session != null && session.connected;
    final on = live || hub.onlineIds.contains(c.id);
    final sub = c.subtitle;
    return ListTile(
      contentPadding: EdgeInsets.zero,
      leading: Stack(
        clipBehavior: Clip.none,
        children: [
          Icon(c.kind == kindPhone ? Icons.smartphone : Icons.desktop_windows_outlined, size: 32),
          Positioned(
            right: -2,
            bottom: -2,
            child: Container(
              width: 12,
              height: 12,
              decoration: BoxDecoration(
                color: on ? onlineGreen : Colors.grey,
                shape: BoxShape.circle,
                border: Border.all(color: Theme.of(context).colorScheme.surface, width: 2),
              ),
            ),
          ),
        ],
      ),
      title: Text(c.title, maxLines: 1, overflow: TextOverflow.ellipsis),
      subtitle: Text(
        [if (c.access == AccessLevel.blocked) 'Blocked', if (sub.isNotEmpty) sub, on ? 'Online' : 'Offline'].join(' - '),
        maxLines: 1,
        overflow: TextOverflow.ellipsis,
        style: Theme.of(context).textTheme.bodySmall,
      ),
      trailing: Row(
        mainAxisSize: MainAxisSize.min,
        children: [
          IconButton(
            tooltip: c.favorite ? 'Remove from favourites' : 'Add to favourites',
            icon: Icon(c.favorite ? Icons.star : Icons.star_border),
            onPressed: () => hub.contacts.setFavorite(c, !c.favorite),
          ),
          IconButton(
            tooltip: 'Details',
            icon: const Icon(Icons.chevron_right),
            onPressed: () => Navigator.of(context).push(MaterialPageRoute<void>(builder: (_) => DeviceDetailsPage(hub: hub, contact: c))),
          ),
        ],
      ),
      onTap: () {
        if (c.access == AccessLevel.blocked) {
          Navigator.of(context).push(MaterialPageRoute<void>(builder: (_) => DeviceDetailsPage(hub: hub, contact: c)));
          return;
        }
        if (session != null && session.opened) {
          hub.setActive(session);
          return;
        }
        // By ID through the server whenever this phone is online there: it works from any network. The
        // link falls back to the last local address by itself when the server cannot reach the device.
        final byId = RegExp(r'^\d{10}$').hasMatch(c.id) && (hub.online || c.lastAddress.isEmpty);
        final target = byId ? c.id : c.lastAddress;
        unawaited(widget.onConnect(target));
      },
    );
  }
}

/// A link that is being made: waiting for the other person, or a changed key.
class WaitingCard extends StatelessWidget {
  const WaitingCard({super.key, required this.session});

  final DeskSession session;

  @override
  Widget build(BuildContext context) {
    final s = session;
    if (s.keyProblem) return KeyChangedCard(session: s);
    final waiting = s.waitingCheck.isNotEmpty;
    return Card(
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text(s.label, style: Theme.of(context).textTheme.titleMedium),
            const SizedBox(height: 4),
            Text(waiting ? 'Waiting for the other device to say yes.' : s.status),
            if (waiting) ...[
              const SizedBox(height: 12),
              const Text('Check number'),
              Text(groupCheck(s.waitingCheck), style: Theme.of(context).textTheme.headlineMedium),
              const Text('It must be the same on the other device.'),
            ],
            const SizedBox(height: 8),
            Align(
              alignment: Alignment.centerRight,
              child: TextButton(onPressed: () => unawaited(s.stop()), child: const Text('Cancel')),
            ),
          ],
        ),
      ),
    );
  }
}

class KeyChangedCard extends StatelessWidget {
  const KeyChangedCard({super.key, required this.session});

  final DeskSession session;

  @override
  Widget build(BuildContext context) {
    final scheme = Theme.of(context).colorScheme;
    return Card(
      color: scheme.errorContainer,
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text('${session.label} looks different', style: Theme.of(context).textTheme.titleMedium?.copyWith(color: scheme.onErrorContainer)),
            const SizedBox(height: 4),
            Text(
              'This is not the device you connected to before. It may be a new device, or someone pretending. Connect only if you know it is theirs.',
              style: TextStyle(color: scheme.onErrorContainer),
            ),
            const SizedBox(height: 8),
            Row(
              mainAxisAlignment: MainAxisAlignment.end,
              children: [
                TextButton(onPressed: () => unawaited(session.stop()), child: const Text('Cancel')),
                FilledButton(onPressed: session.connectAnyway, child: const Text('Connect anyway')),
              ],
            ),
          ],
        ),
      ),
    );
  }
}

/// One device: name, favourite, access, files scope, history and Remove.
class DeviceDetailsPage extends StatefulWidget {
  const DeviceDetailsPage({super.key, required this.hub, required this.contact});

  final DeskHub hub;
  final Contact contact;

  @override
  State<DeviceDetailsPage> createState() => _DeviceDetailsPageState();
}

class _DeviceDetailsPageState extends State<DeviceDetailsPage> {
  DeskHub get hub => widget.hub;
  Contact get c => widget.contact;

  @override
  void initState() {
    super.initState();
    hub.addListener(_changed);
  }

  @override
  void dispose() {
    hub.removeListener(_changed);
    super.dispose();
  }

  void _changed() {
    if (mounted) setState(() {});
  }

  Future<void> _rename() async {
    final field = TextEditingController(text: c.name);
    final name = await showDialog<String>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('Name'),
        content: TextField(controller: field, autofocus: true, decoration: const InputDecoration(hintText: 'For example, Office PC')),
        actions: [
          TextButton(onPressed: () => Navigator.pop(context), child: const Text('Cancel')),
          FilledButton(onPressed: () => Navigator.pop(context, field.text), child: const Text('Save')),
        ],
      ),
    );
    if (name != null) hub.contacts.rename(c, name);
  }

  Future<void> _setAccess(AccessLevel level) async {
    if (level == AccessLevel.blocked) {
      await hub.blockContact(c);
      return;
    }
    hub.contacts.setAccess(c, level);
    hub.contactChanged(c);
  }

  Future<void> _setScope(FileScope scope) async {
    if (scope == FileScope.storage && !await hub.storage.hasAllFiles()) {
      if (!mounted) return;
      final go = await showDialog<bool>(
        context: context,
        builder: (context) => AlertDialog(
          title: const Text('Allow all files'),
          content: const Text('To share the whole phone, Lookit needs “All files access”. You will go to Android settings to allow it.'),
          actions: [
            TextButton(onPressed: () => Navigator.pop(context, false), child: const Text('Not now')),
            FilledButton(onPressed: () => Navigator.pop(context, true), child: const Text('Open settings')),
          ],
        ),
      );
      if (go != true) return;
      await hub.storage.openSettings();
      return;
    }
    hub.contacts.setScope(c, scope);
    hub.contactChanged(c);
  }

  Future<void> _remove() async {
    final ok = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: Text('Remove ${c.title}?'),
        content: const Text('The link is closed now. This device will have to ask again next time.'),
        actions: [
          TextButton(onPressed: () => Navigator.pop(context, false), child: const Text('Cancel')),
          FilledButton(onPressed: () => Navigator.pop(context, true), child: const Text('Remove')),
        ],
      ),
    );
    if (ok != true) return;
    await hub.removeContact(c);
    if (mounted) Navigator.pop(context);
  }

  @override
  Widget build(BuildContext context) {
    final history = hub.contacts.historyOf(c);
    final session = c.key.isNotEmpty ? hub.sessionForKey(c.key) : null;
    return Scaffold(
      appBar: AppBar(title: const Text('Device')),
      body: ListView(
        padding: const EdgeInsets.only(bottom: 24),
        children: [
          ListTile(
            title: Text(c.title),
            subtitle: Text([formatId(c.id), if (c.ownName.isNotEmpty) 'calls itself "${c.ownName}"'].join(' - ')),
            trailing: IconButton(tooltip: 'Rename', icon: const Icon(Icons.edit_outlined), onPressed: _rename),
          ),
          SwitchListTile(
            title: const Text('Favourite'),
            value: c.favorite,
            onChanged: (v) => hub.contacts.setFavorite(c, v),
          ),
          const Divider(),
          Padding(
            padding: const EdgeInsets.fromLTRB(16, 8, 16, 0),
            child: Text('When this device connects', style: Theme.of(context).textTheme.titleSmall),
          ),
          RadioGroup<AccessLevel>(
            groupValue: c.access,
            onChanged: (v) {
              if (v != null) unawaited(_setAccess(v));
            },
            child: Column(
              children: [
                for (final level in AccessLevel.values)
                  RadioListTile<AccessLevel>(
                    title: Text(accessText(level)),
                    subtitle: Text(_accessHelp(level)),
                    value: level,
                  ),
              ],
            ),
          ),
          const Divider(),
          Padding(
            padding: const EdgeInsets.fromLTRB(16, 8, 16, 0),
            child: Text('Files this device can reach', style: Theme.of(context).textTheme.titleSmall),
          ),
          RadioGroup<FileScope>(
            groupValue: c.scope,
            onChanged: (v) {
              if (v != null) unawaited(_setScope(v));
            },
            child: Column(
              children: [
                for (final scope in FileScope.values)
                  RadioListTile<FileScope>(
                    title: Text(scopeText(scope)),
                    subtitle: scope == FileScope.storage ? const Text('Needs “All files access” in Android settings.') : null,
                    value: scope,
                  ),
              ],
            ),
          ),
          if (session != null && session.connected)
            ListTile(
              leading: const Icon(Icons.link_off),
              title: const Text('Disconnect'),
              onTap: () => unawaited(session.disconnect(user: true)),
            ),
          const Divider(),
          Padding(
            padding: const EdgeInsets.fromLTRB(16, 8, 16, 0),
            child: Text('History', style: Theme.of(context).textTheme.titleSmall),
          ),
          if (history.isEmpty) const ListTile(title: Text('Nothing yet.')),
          for (final e in history.take(30))
            ListTile(
              dense: true,
              title: Text(_eventText(e)),
              subtitle: Text(_when(e.time)),
            ),
          const Divider(),
          ListTile(
            leading: Icon(Icons.delete_outline, color: Theme.of(context).colorScheme.error),
            title: Text('Remove this device', style: TextStyle(color: Theme.of(context).colorScheme.error)),
            onTap: _remove,
          ),
        ],
      ),
    );
  }

  String _accessHelp(AccessLevel level) {
    switch (level) {
      case AccessLevel.ask:
        return 'You are asked each time.';
      case AccessLevel.always:
        return 'It can connect without asking. Chat works; other things still ask.';
      case AccessLevel.full:
        return 'It can connect and use everything you allow here, without asking.';
      case AccessLevel.blocked:
        return 'It is refused until you unblock it.';
    }
  }

  String _eventText(HistoryEvent e) {
    switch (e.kind) {
      case HistoryKind.connected:
        return 'Connected';
      case HistoryKind.disconnected:
        return 'Disconnected';
      case HistoryKind.denied:
        return 'Denied';
      case HistoryKind.missed:
        return 'Missed';
      case HistoryKind.removed:
        return 'Removed';
      case HistoryKind.access:
        return e.note.isEmpty ? 'Access changed' : 'Access: ${e.note}';
      case HistoryKind.blocked:
        return 'Blocked';
    }
  }

  String _when(DateTime t) {
    String two(int v) => v.toString().padLeft(2, '0');
    return '${t.year}-${two(t.month)}-${two(t.day)} ${two(t.hour)}:${two(t.minute)}';
  }
}

/// "Someone wants to connect": shown as a sheet that cannot be swiped away.
Future<void> showQuestionSheet(BuildContext context, DeskHub hub, IncomingQuestion q) {
  return showModalBottomSheet<void>(
    context: context,
    isScrollControlled: true,
    isDismissible: false,
    enableDrag: false,
    builder: (sheet) => _QuestionSheet(hub: hub, question: q),
  );
}

class _QuestionSheet extends StatefulWidget {
  const _QuestionSheet({required this.hub, required this.question});

  final DeskHub hub;
  final IncomingQuestion question;

  @override
  State<_QuestionSheet> createState() => _QuestionSheetState();
}

class _QuestionSheetState extends State<_QuestionSheet> {
  // A tap meant for the screen underneath must not answer the question: the buttons wait half a second.
  bool _ready = false;
  Timer? _timer;

  @override
  void initState() {
    super.initState();
    _timer = Timer(const Duration(milliseconds: 500), () {
      if (mounted) setState(() => _ready = true);
    });
  }

  @override
  void dispose() {
    _timer?.cancel();
    super.dispose();
  }

  DeskHub get hub => widget.hub;

  @override
  Widget build(BuildContext context) {
    final q = widget.question;
    void answer(QuestionAnswer a) {
      if (_ready) q.reply(a);
    }

    final scheme = Theme.of(context).colorScheme;
    return ListenableBuilder(
      listenable: hub,
      builder: (context, _) {
        if (!hub.questions.contains(q)) {
          WidgetsBinding.instance.addPostFrameCallback((_) {
            if (context.mounted && Navigator.of(context).canPop()) Navigator.of(context).pop();
          });
        }
        return SafeArea(
          child: SingleChildScrollView(
            padding: const EdgeInsets.fromLTRB(20, 16, 20, 16),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              mainAxisSize: MainAxisSize.min,
              children: [
                Text('Someone wants to connect', style: Theme.of(context).textTheme.titleLarge),
                const SizedBox(height: 8),
                Text(q.title, style: Theme.of(context).textTheme.titleMedium),
                if (q.ownName.isNotEmpty && q.ownName != q.title) Text('calls itself "${q.ownName}"'),
                Text(q.isPc ? 'A PC' : 'A phone'),
                if (q.warnKeyChanged) ...[
                  const SizedBox(height: 12),
                  Container(
                    padding: const EdgeInsets.all(12),
                    decoration: BoxDecoration(color: scheme.errorContainer, borderRadius: BorderRadius.circular(8)),
                    child: Text(
                      'This is not the device you allowed before. It may be a new device, or someone pretending.',
                      style: TextStyle(color: scheme.onErrorContainer, fontWeight: FontWeight.w600),
                    ),
                  ),
                ],
                const SizedBox(height: 12),
                const Text('Check number'),
                Text(groupCheck(q.check), style: Theme.of(context).textTheme.headlineMedium),
                const Text('Allow only if it is the same on the other device.'),
                const SizedBox(height: 16),
                Column(
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    // Deny first and strongest: a hurried tap must not let anyone in
                    FilledButton.tonal(onPressed: _ready ? () => answer(QuestionAnswer.deny) : null, child: const Text('Deny')),
                    OutlinedButton(onPressed: _ready ? () => answer(QuestionAnswer.allowOnce) : null, child: const Text('Allow once')),
                    if (!q.warnKeyChanged)
                      OutlinedButton(onPressed: _ready ? () => answer(QuestionAnswer.always) : null, child: const Text('Always allow')),
                    TextButton(onPressed: _ready ? () => answer(QuestionAnswer.block) : null, child: const Text('Block')),
                  ].expand((w) => [w, const SizedBox(height: 8)]).toList(),
                ),
              ],
            ),
          ),
        );
      },
    );
  }
}

/// The other device asks for something. Files: Lookit folder / whole phone storage / Deny.
Future<void> showPermitSheet(BuildContext context, DeskHub hub, DeskSession owner, PermitAsk ask) async {
  final hasAll = await hub.storage.hasAllFiles();
  if (!context.mounted) return;
  var done = false;
  await showModalBottomSheet<void>(
    context: context,
    isScrollControlled: true,
    isDismissible: false,
    enableDrag: false,
    builder: (sheet) {
      Future<void> answer(bool allow, FileScope scope) async {
        if (done) return;
        done = true;
        Navigator.pop(sheet);
        if (owner.permit == ask) await owner.answerPermit(allow, scope: scope);
      }

      final isFiles = ask.kind == 'files';
      return SafeArea(
        child: SingleChildScrollView(
          padding: const EdgeInsets.fromLTRB(20, 16, 20, 16),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            mainAxisSize: MainAxisSize.min,
            children: [
              Text(owner.label, style: Theme.of(context).textTheme.titleMedium),
              const SizedBox(height: 8),
              Text(ask.title),
              if (isFiles && !hasAll) ...[
                const SizedBox(height: 8),
                const Text('For the whole phone, Android will first ask you to allow “All files access”.'),
              ],
              const SizedBox(height: 16),
              Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  if (isFiles) ...[
                    FilledButton(onPressed: () => unawaited(answer(true, FileScope.lookit)), child: const Text('Lookit folder only')),
                    OutlinedButton(onPressed: () => unawaited(answer(true, FileScope.storage)), child: const Text('Whole phone storage')),
                  ] else if (ask.kind == 'share')
                    FilledButton(onPressed: () => unawaited(answer(true, FileScope.lookit)), child: const Text('Allow')),
                  OutlinedButton(onPressed: () => unawaited(answer(false, FileScope.lookit)), child: const Text('Deny')),
                ].expand((w) => [w, const SizedBox(height: 8)]).toList(),
              ),
            ],
          ),
        ),
      );
    },
  );
}

/// After the first allowed link: offer to save a name for the device. It never blocks anything.
Future<void> offerSaveName(BuildContext context, DeskHub hub, DeskSession s) async {
  final contact = hub.contacts.byKey(s.peerKey);
  s.offerName = false;
  if (contact == null || contact.nameAsked) return;
  final field = TextEditingController(text: s.peerName);
  final name = await showDialog<String>(
    context: context,
    builder: (context) => AlertDialog(
      title: const Text('Save a name for this device?'),
      content: TextField(controller: field, decoration: const InputDecoration(hintText: 'For example, Office PC')),
      actions: [
        TextButton(onPressed: () => Navigator.pop(context), child: const Text('Not now')),
        FilledButton(onPressed: () => Navigator.pop(context, field.text), child: const Text('Save')),
      ],
    ),
  );
  if (name != null && name.trim().isNotEmpty) {
    hub.contacts.rename(contact, name);
  } else {
    hub.contacts.markNameAsked(contact);
  }
}
