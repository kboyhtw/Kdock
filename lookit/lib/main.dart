import 'dart:async';
import 'dart:ui' as ui;

import 'package:file_picker/file_picker.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'desk_hub.dart';
import 'diag.dart';
import 'devices_ui.dart';
import 'notify.dart';
import 'incoming.dart';
import 'desk_session.dart';
import 'file_roots.dart';
import 'save_to.dart';
import 'keep_alive.dart' as keep;
import 'transfer.dart';
import 'window_chrome.dart';
import 'wire.dart';

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  final hub = await DeskHub.open();
  runApp(LookitApp(hub: hub));
}

class LookitApp extends StatelessWidget {
  const LookitApp({super.key, required this.hub});

  final DeskHub hub;

  @override
  Widget build(BuildContext context) {
    return MaterialApp(
      title: 'Lookit',
      debugShowCheckedModeBanner: false,
      themeMode: ThemeMode.system,
      theme: ThemeData(
        colorScheme: ColorScheme.fromSeed(seedColor: const Color(0xFF0078D4)),
        useMaterial3: true,
      ),
      darkTheme: ThemeData(
        colorScheme: ColorScheme.fromSeed(seedColor: const Color(0xFF0078D4), brightness: Brightness.dark),
        useMaterial3: true,
      ),
      home: HomePage(hub: hub),
    );
  }
}

class HomePage extends StatefulWidget {
  const HomePage({super.key, required this.hub});

  final DeskHub hub;

  @override
  State<HomePage> createState() => _HomePageState();
}

class _HomePageState extends State<HomePage> with WidgetsBindingObserver {
  final GlobalKey<ScaffoldState> _scaffold = GlobalKey<ScaffoldState>();
  final TextEditingController _address = TextEditingController();
  final Set<IncomingQuestion> _asked = {};
  bool _nameBusy = false;
  bool _askedNotify = false;
  final Map<DeskSession, int> _tabs = {};
  bool _pictureFull = false;
  PermitAsk? _dialogFor;
  bool _wasViewing = false;
  bool _filesWereOpen = false;
  DeskSession? _listening;

  DeskHub get hub => widget.hub;
  DeskSession? get session => hub.active;

  int get _tab {
    final s = session;
    return s == null ? 0 : (_tabs[s] ?? 0);
  }

  set _tab(int value) {
    final s = session;
    if (s != null) _tabs[s] = value;
  }

  @override
  void initState() {
    super.initState();
    hub.addListener(_onHub);
    hub.onQuestion = _onQuestion;
    WidgetsBinding.instance.addObserver(this);
    WindowChrome.fill();
    _follow();
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) {
      hub.noteForeground();
      hub.permissionLost();
      unawaited(Notify.clear());
      _dialogFor = null;
      _checkPermit();
    } else if (state == AppLifecycleState.paused || state == AppLifecycleState.hidden) {
      hub.noteBackground();
    }
  }

  @override
  void dispose() {
    if (_pictureFull) WindowChrome.immersive(false);
    WidgetsBinding.instance.removeObserver(this);
    hub.removeListener(_onHub);
    _listening?.removeListener(_onSession);
    _address.dispose();
    if (hub.onQuestion == _onQuestion) hub.onQuestion = null;
    super.dispose();
  }

  /// Listens to whichever session is in front.
  void _follow() {
    final s = session;
    if (_listening == s) return;
    _listening?.removeListener(_onSession);
    _listening = s;
    s?.addListener(_onSession);
    _wasViewing = s?.viewing ?? false;
    _filesWereOpen = s?.filesOpen ?? false;
    if (_pictureFull && !(s?.viewing ?? false)) _setPictureFull(false);
  }

  void _onHub() {
    if (!mounted) return;
    _follow();
    _tabs.removeWhere((key, _) => !hub.sessions.contains(key));
    _checkPermit();
    _checkQuestions();
    _checkName();
    setState(() {});
  }

  void _onSession() {
    final s = session;
    if (s == null || !mounted) return;
    if (s.viewing && !_wasViewing) _tab = 2;
    if (s.filesOpen && !_filesWereOpen) _tab = 1;
    _wasViewing = s.viewing;
    _filesWereOpen = s.filesOpen;
    _checkPermit();
    setState(() {});
  }

  /// A call arrives. In the background it also becomes a notification.
  void _onQuestion(IncomingQuestion q) {
    final state = WidgetsBinding.instance.lifecycleState;
    if (state != null && state != AppLifecycleState.resumed) unawaited(Notify.question(q.title));
    unawaited(_politeNotifyAsk());
    WidgetsBinding.instance.addPostFrameCallback((_) => _checkQuestions());
  }

  Future<void> _politeNotifyAsk() async {
    if (_askedNotify) return;
    _askedNotify = true;
    await Notify.askPermission();
  }

  void _checkQuestions() {
    if (!mounted) return;
    for (final q in hub.questions) {
      if (_asked.add(q)) {
        unawaited(showQuestionSheet(context, hub, q).then((_) {
          if (!q.answer.isCompleted) q.reply(QuestionAnswer.deny);
        }));
        break;
      }
    }
  }

  void _checkName() {
    if (_nameBusy) return;
    for (final s in hub.sessions) {
      if (s.offerName && s.connected) {
        _nameBusy = true;
        WidgetsBinding.instance.addPostFrameCallback((_) async {
          if (mounted) await offerSaveName(context, hub, s);
          _nameBusy = false;
        });
        return;
      }
    }
  }

  void _checkPermit() {
    final owner = hub.pendingPermit;
    final ask = owner?.permit;
    if (owner != null && ask != null && ask != _dialogFor) {
      _dialogFor = ask;
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted) unawaited(_showPermit(owner, ask));
      });
    }
  }

  Future<void> _showPermit(DeskSession owner, PermitAsk ask) async {
    await showPermitSheet(context, hub, owner, ask);
    // a permit that stays (the user was sent to Android settings) is shown again when the app is back
  }

  void _setPictureFull(bool on) {
    if (_pictureFull == on) return;
    setState(() => _pictureFull = on);
    WindowChrome.immersive(on);
  }

  void _selectTab(int index) {
    if (index != 2 && _pictureFull) _setPictureFull(false);
    setState(() => _tab = index);
  }

  String get _tabName {
    switch (_tab) {
      case 1:
        return 'Files';
      case 2:
        return 'Screen';
      default:
        return 'Chat';
    }
  }

  bool get _hasLinks => hub.sessions.any((s) => s.opened && !s.userStopped);

  Future<void> _connectTo(String input) async {
    final text = input.trim();
    if (text.isEmpty) return;
    _address.clear();
    await hub.connect(text);
  }

  Widget _title() {
    final s = session;
    final hasList = hub.sessions.isNotEmpty;
    final Widget label;
    if (s == null || !s.opened) {
      label = const Text('Lookit');
    } else {
      label = Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Text(s.label, style: const TextStyle(fontSize: 18, fontWeight: FontWeight.w600), maxLines: 1, overflow: TextOverflow.ellipsis),
          Text('$_tabName - ${_stateText(s)}', style: Theme.of(context).textTheme.labelMedium),
        ],
      );
    }
    if (!hasList) return label;
    final others = hub.unreadTotal;
    return InkWell(
      onTap: _showSwitcher,
      borderRadius: BorderRadius.circular(8),
      child: Padding(
        padding: const EdgeInsets.symmetric(vertical: 4),
        child: Row(
          mainAxisSize: MainAxisSize.min,
          children: [
            Flexible(child: label),
            const Icon(Icons.arrow_drop_down),
            if (others > 0) const Icon(Icons.circle, size: 10, color: Color(0xFF3DDC84)),
          ],
        ),
      ),
    );
  }

  String _stateText(DeskSession s) {
    switch (s.state) {
      case LinkState.connected:
        return 'Connected';
      case LinkState.connecting:
        return 'Connecting';
      case LinkState.reconnecting:
        return 'Reconnecting';
      case LinkState.disconnected:
        return 'Disconnected';
    }
  }

  @override
  Widget build(BuildContext context) {
    final s = session;
    final onSession = s != null && s.opened;
    final body = Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        if (!onSession) Expanded(child: DevicesView(hub: hub, onConnect: _connectTo, address: _address)) else ...[
          if (!s.connected) _reconnectBar(s),
          Expanded(child: _body(s)),
        ],
      ],
    );
    return PopScope(
      canPop: !_pictureFull && !_hasLinks,
      onPopInvokedWithResult: (didPop, _) {
        if (didPop) return;
        if (_pictureFull) {
          _setPictureFull(false);
        } else {
          unawaited(keep.KeepAlive.moveToBack());
        }
      },
      child: _pictureFull
          ? Scaffold(backgroundColor: Colors.black, body: body)
          : Scaffold(
              key: _scaffold,
              appBar: AppBar(
                toolbarHeight: onSession ? 72 : null,
                title: _title(),
                leading: IconButton(
                  tooltip: 'Menu',
                  onPressed: () => _scaffold.currentState?.openDrawer(),
                  icon: const Icon(Icons.menu),
                ),
                actions: [
                  if (onSession && s.connected)
                    IconButton(
                      tooltip: 'Device details',
                      icon: const Icon(Icons.info_outline),
                      onPressed: () => _openDetails(s),
                    ),
                ],
              ),
              drawer: Drawer(child: _drawer()),
              body: body,
            ),
    );
  }

  Widget _drawer() {
    final s = session;
    final onSession = s != null && s.opened;
    return SafeArea(
      child: ListView(
        padding: EdgeInsets.zero,
        children: [
          Padding(
            padding: const EdgeInsets.fromLTRB(16, 20, 16, 8),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                const Row(
                  children: [
                    Image(image: AssetImage('assets/lookit.png'), width: 36, height: 36),
                    SizedBox(width: 10),
                    Text('Lookit', style: TextStyle(fontSize: 22, fontWeight: FontWeight.w600)),
                  ],
                ),
                const SizedBox(height: 10),
                _presence(),
                const SizedBox(height: 8),
                Text(hub.groupedId, style: Theme.of(context).textTheme.titleMedium),
                TextButton.icon(
                  onPressed: () => Clipboard.setData(ClipboardData(text: hub.deskId)),
                  icon: const Icon(Icons.copy, size: 18),
                  label: const Text('Copy ID'),
                ),
              ],
            ),
          ),
          const Divider(),
          ListTile(
            leading: const Icon(Icons.devices_outlined),
            title: const Text('Connections'),
            subtitle: Text(hub.sessions.isEmpty ? 'None open' : '${hub.sessions.length} open'),
            trailing: hub.unreadTotal > 0 ? const Icon(Icons.circle, size: 10, color: Color(0xFF3DDC84)) : null,
            onTap: () {
              Navigator.pop(context);
              _showSwitcher();
            },
          ),
          const Divider(),
          _menuTile(0, Icons.chat_bubble_outline, 'Chat', onSession),
          _menuTile(1, Icons.folder_outlined, 'Files', onSession),
          _menuTile(2, Icons.desktop_windows_outlined, 'Screen', onSession),
          const Divider(),
          ListTile(
            leading: const Icon(Icons.receipt_long_outlined),
            title: const Text('Connection log'),
            subtitle: const Text('What the links did, for fixing problems'),
            onTap: () {
              Navigator.pop(context);
              Navigator.of(context).push(MaterialPageRoute<void>(builder: (_) => const DiagPage()));
            },
          ),
        ],
      ),
    );
  }

  Widget _menuTile(int index, IconData icon, String label, bool enabled) {
    return ListTile(
      leading: Icon(icon),
      title: Text(label),
      selected: enabled && _tab == index,
      enabled: enabled,
      onTap: () {
        Navigator.pop(context);
        if (enabled) _selectTab(index);
      },
    );
  }

  Widget _presence() {
    final on = hub.online;
    return Padding(
      padding: const EdgeInsets.only(right: 4),
      child: Row(
        mainAxisSize: MainAxisSize.min,
        children: [
          Container(
            width: 9,
            height: 9,
            decoration: BoxDecoration(
              color: on ? const Color(0xFF3DDC84) : Colors.white38,
              shape: BoxShape.circle,
              boxShadow: on
                  ? const [BoxShadow(color: Color(0x883DDC84), blurRadius: 6)]
                  : null,
            ),
          ),
          const SizedBox(width: 6),
          Text(on ? 'Online' : 'Offline'),
        ],
      ),
    );
  }

  void _openDetails(DeskSession s) {
    final c = hub.contacts.byKey(s.peerKey);
    if (c == null) return;
    Navigator.of(context).push(MaterialPageRoute<void>(builder: (_) => DeviceDetailsPage(hub: hub, contact: c)));
  }

  Widget _reconnectBar(DeskSession s) {
    if (s.keyProblem) return Padding(padding: const EdgeInsets.all(8), child: KeyChangedCard(session: s));
    final down = s.state == LinkState.disconnected;
    return Material(
      color: Theme.of(context).colorScheme.surfaceContainerHigh,
      child: Column(
        children: [
          if (!down) const LinearProgressIndicator(minHeight: 3),
          Padding(
            padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 2),
            child: Row(
              children: [
                Expanded(child: Text(down ? s.status : 'Reconnecting...')),
                if (!down) TextButton(onPressed: s.stop, child: const Text('Stop')),
                if (down) TextButton(onPressed: s.reconnect, child: const Text('Reconnect')),
                TextButton(onPressed: _showSwitcher, child: const Text('Switch')),
              ],
            ),
          ),
        ],
      ),
    );
  }

  Future<void> _showSwitcher() async {
    final field = TextEditingController();
    await showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      showDragHandle: true,
      builder: (sheet) {
        return ListenableBuilder(
          listenable: hub,
          builder: (context, _) {
            return Padding(
              padding: EdgeInsets.only(bottom: MediaQuery.viewInsetsOf(context).bottom),
              child: SafeArea(
                child: ListView(
                  shrinkWrap: true,
                  children: [
                    const ListTile(title: Text('Connections', style: TextStyle(fontSize: 18, fontWeight: FontWeight.w600))),
                    if (hub.sessions.isEmpty) const ListTile(title: Text('No device is open.')),
                    for (final s in hub.sessions) _sessionTile(s, sheet),
                    const Divider(),
                    const ListTile(title: Text('Connect another device')),
                    Padding(
                      padding: const EdgeInsets.symmetric(horizontal: 16),
                      child: Row(
                        children: [
                          Expanded(
                            child: TextField(
                              controller: field,
                              decoration: const InputDecoration(
                                hintText: '10-digit ID, or 192.168.1.20',
                                border: OutlineInputBorder(),
                                isDense: true,
                              ),
                              onSubmitted: (value) {
                                Navigator.pop(sheet);
                                unawaited(_connectTo(value));
                              },
                            ),
                          ),
                          const SizedBox(width: 8),
                          FilledButton(
                            onPressed: () {
                              final value = field.text;
                              Navigator.pop(sheet);
                              unawaited(_connectTo(value));
                            },
                            child: const Text('Connect'),
                          ),
                        ],
                      ),
                    ),
                  ],
                ),
              ),
            );
          },
        );
      },
    );
    // not disposed here: the sheet is still sliding out when this line runs, and it holds the field
    // (a plain controller with no listeners is simply collected)
  }

  Widget _sessionTile(DeskSession s, BuildContext sheet) {
    Transfer? running;
    for (final t in s.transfers) {
      if (t.state == TransferState.running) {
        running = t;
        break;
      }
    }
    final stateText = running != null ? '${_stateText(s)} - ${running.statusText}' : (s.opened ? _stateText(s) : s.status);
    final color = s.connected
        ? const Color(0xFF3DDC84)
        : s.state == LinkState.disconnected
            ? Colors.white38
            : Colors.amber;
    Widget action;
    if (s.connected) {
      action = TextButton(onPressed: () => unawaited(s.disconnect(user: true)), child: const Text('Disconnect'));
    } else if (s.state == LinkState.disconnected) {
      action = Row(
        mainAxisSize: MainAxisSize.min,
        children: [
          TextButton(onPressed: s.reconnect, child: const Text('Reconnect')),
          IconButton(tooltip: 'Remove', onPressed: () => unawaited(s.disconnect(user: true)), icon: const Icon(Icons.close)),
        ],
      );
    } else {
      action = TextButton(onPressed: () => unawaited(s.stop()), child: const Text('Stop'));
    }
    return ListTile(
      selected: s == session,
      leading: Icon(Icons.circle, size: 14, color: color),
      title: Row(
        children: [
          Flexible(child: Text(s.label, maxLines: 1, overflow: TextOverflow.ellipsis)),
          if (s.unread > 0) const Padding(padding: EdgeInsets.only(left: 6), child: Icon(Icons.circle, size: 9, color: Color(0xFF3DDC84))),
        ],
      ),
      subtitle: Text(stateText, maxLines: 1, overflow: TextOverflow.ellipsis),
      trailing: action,
      onTap: () {
        hub.setActive(s);
        Navigator.pop(sheet);
      },
    );
  }

  Widget _body(DeskSession s) {
    switch (_tab) {
      case 1:
        return FilesPane(key: ValueKey(s), session: s);
      case 2:
        return ScreenPane(
          key: ValueKey(s),
          session: s,
          fullscreen: _pictureFull,
          onEnterFullscreen: () => _setPictureFull(true),
          onExitFullscreen: () => _setPictureFull(false),
        );
      default:
        return ChatPane(key: ValueKey(s), session: s);
    }
  }
}

class ChatPane extends StatefulWidget {
  const ChatPane({super.key, required this.session});

  final DeskSession session;

  @override
  State<ChatPane> createState() => _ChatPaneState();
}

class _ChatPaneState extends State<ChatPane> {
  final TextEditingController _text = TextEditingController();
  final ScrollController _scroll = ScrollController();

  @override
  void initState() {
    super.initState();
    widget.session.addListener(_scrollDown);
  }

  @override
  void dispose() {
    widget.session.removeListener(_scrollDown);
    _text.dispose();
    _scroll.dispose();
    super.dispose();
  }

  void _scrollDown() {
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (_scroll.hasClients) {
        _scroll.jumpTo(_scroll.position.maxScrollExtent);
      }
    });
  }

  Future<void> _send() async {
    final text = _text.text;
    _text.clear();
    await widget.session.sendChat(text);
  }

  Future<void> _attach() async {
    final picked = await FilePicker.platform.pickFiles();
    if (picked == null || picked.files.isEmpty) return;
    final path = picked.files.single.path;
    if (path == null || path.isEmpty) return;
    await widget.session.sendAttachment(path);
  }

  @override
  Widget build(BuildContext context) {
    final lines = widget.session.messages.toList();
    return Column(
      children: [
        Expanded(
          child: ListView.builder(
            controller: _scroll,
            padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
            itemCount: lines.length,
            itemBuilder: (context, index) {
              final line = lines[index];
              final align = line.mine ? Alignment.centerRight : Alignment.centerLeft;
              final color = line.system
                  ? Theme.of(context).colorScheme.surfaceContainerHighest
                  : line.mine
                      ? Theme.of(context).colorScheme.primaryContainer
                      : Theme.of(context).colorScheme.surfaceContainerHigh;
              final transfer = widget.session.transferById(line.transferId);
              final bubbleWidth = MediaQuery.sizeOf(context).width * 0.82;
              return Align(
                alignment: align,
                child: ConstrainedBox(
                  constraints: BoxConstraints(maxWidth: bubbleWidth),
                  child: Card(
                    color: color,
                    child: Padding(
                      padding: const EdgeInsets.all(12),
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          if (!line.mine && !line.system)
                            Text(line.who, style: Theme.of(context).textTheme.labelSmall),
                          Text(line.fileName ?? line.text, softWrap: true),
                          if (transfer != null) ...[
                            if (transfer.isActive)
                              Padding(
                                padding: const EdgeInsets.only(top: 8),
                                child: LinearProgressIndicator(value: transfer.total > 0 ? transfer.progress : null),
                              ),
                            Padding(
                              padding: const EdgeInsets.only(top: 4),
                              child: Text(transfer.statusText, style: Theme.of(context).textTheme.labelSmall),
                            ),
                            if (transfer.savedPath != null)
                              Text(transfer.savedPath!, style: Theme.of(context).textTheme.labelSmall),
                            Align(
                              alignment: Alignment.centerRight,
                              child: TextButton(
                                onPressed: () => widget.session.dropLine(line),
                                child: Text(transfer.isActive ? 'Cancel' : 'Hide'),
                              ),
                            ),
                          ],
                        ],
                      ),
                    ),
                  ),
                ),
              );
            },
          ),
        ),
        Padding(
          padding: const EdgeInsets.all(12),
          child: Row(
            children: [
              IconButton(onPressed: _attach, icon: const Icon(Icons.attach_file)),
              Expanded(
                child: TextField(
                  controller: _text,
                  textInputAction: TextInputAction.send,
                  onSubmitted: (_) => _send(),
                  decoration: const InputDecoration(hintText: 'Message', border: OutlineInputBorder()),
                ),
              ),
              const SizedBox(width: 8),
              IconButton.filled(onPressed: _send, icon: const Icon(Icons.send)),
            ],
          ),
        ),
      ],
    );
  }
}

class FilesPane extends StatefulWidget {
  const FilesPane({super.key, required this.session});

  final DeskSession session;

  @override
  State<FilesPane> createState() => _FilesPaneState();
}

enum _Place { drives, phone, remote }

class _Spot {
  _Spot(this.place, this.path);
  final _Place place;
  final String path;
}

class _FilesPaneState extends State<FilesPane> {
  DeskSession get session => widget.session;
  String _local = '';
  String _localRoot = '';
  List<LocalEntry> _phone = [];
  List<DriveRoot> _roots = [];
  String? _picked;
  bool _pickedLocal = true;
  String? _lastTap;
  DateTime _lastTapAt = DateTime.fromMillisecondsSinceEpoch(0);
  int _finished = 0;
  _Place _place = _Place.drives;
  final List<_Spot> _history = [];
  final TextEditingController _pathBox = TextEditingController(text: 'This PC');
  final FocusNode _pathFocus = FocusNode();
  bool _clipLocal = false;
  bool _clipMove = false;
  bool _clipFolder = false;
  String? _clipPath;
  String? _clipName;

  @override
  void initState() {
    super.initState();
    session.addListener(_onSession);
    unawaited(_openLocal(''));
  }

  @override
  void dispose() {
    session.removeListener(_onSession);
    _pathBox.dispose();
    _pathFocus.dispose();
    super.dispose();
  }

  void _onSession() {
    final done = session.transfers.where((t) => t.state == TransferState.done).length;
    if (done != _finished) {
      _finished = done;
      unawaited(_openLocal(_local));
    }
    if (mounted) setState(() {});
  }

  Future<void> _openLocal(String path) async {
    final root = await session.ensureLocalRoot();
    final entries = await session.listPhone(path.isEmpty ? root : path);
    final roots = await session.phoneRoots();
    if (!mounted) return;
    setState(() {
      _localRoot = root;
      _roots = roots;
      _local = path.isEmpty ? root : path;
      _phone = entries;
    });
    _syncPath(force: true);
  }

  String get _peerLabel {
    final id = session.peerId;
    if (id.length == 10) return '${id.substring(0, 3)} ${id.substring(3, 6)} ${id.substring(6)}';
    return id.isEmpty ? 'Their PC' : id;
  }

  String get _shownPath {
    switch (_place) {
      case _Place.drives:
        return 'This PC';
      case _Place.phone:
        return _local.isEmpty ? 'This phone' : _local;
      case _Place.remote:
        return session.folder.isEmpty ? _peerLabel : session.folder;
    }
  }

  void _syncPath({bool force = false}) {
    if (!force && _pathFocus.hasFocus) return;
    final text = _shownPath;
    if (_pathBox.text == text) return;
    _pathBox.value = TextEditingValue(text: text, selection: TextSelection.collapsed(offset: text.length));
  }

  void _remember() {
    final path = _place == _Place.phone ? _local : (_place == _Place.remote ? session.folder : '');
    if (_history.isNotEmpty && _history.last.place == _place && _history.last.path == path) return;
    _history.add(_Spot(_place, path));
  }

  void _go(_Place place, String path) {
    _pathFocus.unfocus();
    _remember();
    _picked = null;
    setState(() => _place = place);
    if (place == _Place.phone) {
      unawaited(_openLocal(path.isEmpty ? _localRoot : path));
    } else if (place == _Place.remote) {
      if (!session.filesOpen) {
        unawaited(session.requestFiles());
      } else {
        unawaited(session.browse(path));
      }
    }
    _syncPath(force: true);
  }

  void _back() {
    _pathFocus.unfocus();
    if (_history.isEmpty) {
      setState(() => _place = _Place.drives);
      _syncPath(force: true);
      return;
    }
    final spot = _history.removeLast();
    _picked = null;
    setState(() => _place = spot.place);
    if (spot.place == _Place.phone) unawaited(_openLocal(spot.path.isEmpty ? _localRoot : spot.path));
    if (spot.place == _Place.remote && session.filesOpen) unawaited(session.browse(spot.path));
    _syncPath(force: true);
  }

  bool _isRootPath(String path) => path == _localRoot || _roots.any((r) => r.path == path);

  Future<void> _saveTo() async {
    final folder = await chooseSaveFolder(context, session);
    if (folder != null) _go(_Place.phone, folder);
  }

  void _up() {
    _pathFocus.unfocus();
    if (_place == _Place.drives) return;
    if (_place == _Place.phone) {
      if (_local.isEmpty || _isRootPath(_local)) {
        _go(_Place.drives, '');
      } else {
        _go(_Place.phone, parentFolder(_local));
      }
      return;
    }
    if (session.folder.isEmpty || session.folder.length <= 3) {
      _go(_Place.drives, '');
    } else {
      _go(_Place.remote, parentFolder(session.folder));
    }
  }

  void _submitPath(String raw) {
    final text = raw.trim();
    if (text.isEmpty || text.toLowerCase() == 'this pc') {
      _go(_Place.drives, '');
      return;
    }
    if (_roots.any((r) => text == r.path || text.startsWith('${r.path}/')) || (_localRoot.isNotEmpty && text.startsWith(_localRoot))) {
      _go(_Place.phone, text);
      return;
    }
    _go(_Place.remote, text);
  }

  bool get _canPaste {
    if (_clipPath == null) return false;
    if (_place == _Place.phone && _local.isNotEmpty) return true;
    return _place == _Place.remote && session.folder.isNotEmpty;
  }

  @override
  Widget build(BuildContext context) {
    _syncPath();
    return Column(
      children: [
        if (_fileTransfers.isNotEmpty) _transfers(context),
        _bar(),
        Expanded(child: _place == _Place.drives ? _drives() : _place == _Place.phone ? _phoneList() : _remoteList()),
      ],
    );
  }

  Widget _bar() {
    return Padding(
      padding: const EdgeInsets.fromLTRB(4, 4, 4, 0),
      child: Row(
        children: [
          IconButton(tooltip: 'Back', onPressed: _place == _Place.drives && _history.isEmpty ? null : _back, icon: const Icon(Icons.arrow_back)),
          IconButton(tooltip: 'Up', onPressed: _place == _Place.drives ? null : _up, icon: const Icon(Icons.arrow_upward)),
          Expanded(
            child: TextField(
              controller: _pathBox,
              focusNode: _pathFocus,
              decoration: const InputDecoration(isDense: true, border: OutlineInputBorder(), hintText: 'Path'),
              onSubmitted: _submitPath,
            ),
          ),
          IconButton(tooltip: 'Copy', onPressed: _selectedFile ? _copySelection : null, icon: const Icon(Icons.copy)),
          IconButton(tooltip: 'Move', onPressed: _selectedFile ? () => _holdSelection(move: true) : null, icon: const Icon(Icons.drive_file_move_outline)),
          IconButton(tooltip: 'Paste', onPressed: _canPaste ? _paste : null, icon: const Icon(Icons.paste)),
          if (_place == _Place.phone)
            IconButton(tooltip: 'Save to', onPressed: _saveTo, icon: const Icon(Icons.save_alt)),
          if (_place == _Place.phone)
            IconButton(tooltip: 'New folder', onPressed: _newLocalFolder, icon: const Icon(Icons.create_new_folder_outlined)),
          if (_place == _Place.remote && session.folder.isNotEmpty)
            IconButton(tooltip: 'Add a file from this phone', onPressed: () => _upload(context), icon: const Icon(Icons.upload_file)),
        ],
      ),
    );
  }

  void _pick({required bool local, required String path, required bool folder}) {
    final now = DateTime.now();
    final again = _lastTap == path && now.difference(_lastTapAt).inMilliseconds < 400;
    _lastTap = path;
    _lastTapAt = now;
    setState(() {
      _pickedLocal = local;
      _picked = path;
    });
    if (again && folder) _go(local ? _Place.phone : _Place.remote, path);
  }

  bool get _selectedFile {
    if (_picked == null) return false;
    if (_place == _Place.phone && _pickedLocal) return _phone.any((entry) => entry.path == _picked);
    if (_place == _Place.remote && !_pickedLocal) return session.files.any((entry) => entry.path == _picked);
    return false;
  }

  Widget _drives() {
    return ListView(
      children: [
        ListTile(
          leading: const Icon(Icons.smartphone, size: 36),
          title: const Text('This phone'),
          subtitle: Text(_roots.length > 1 ? 'Lookit folder' : 'Local'),
          onTap: () => _go(_Place.phone, _localRoot),
        ),
        for (final root in _roots.where((r) => r.path != _localRoot))
          ListTile(
            leading: Icon(root.removable ? Icons.sd_card_outlined : Icons.smartphone, size: 36),
            title: Text(root.name),
            subtitle: const Text('Local'),
            onTap: () => _go(_Place.phone, root.path),
          ),
        ListTile(
          leading: const Icon(Icons.save_alt, size: 36),
          title: const Text('Save to'),
          subtitle: const Text('Where copies from the PC go'),
          onTap: _saveTo,
        ),
        ListTile(
          leading: const Icon(Icons.desktop_windows, size: 36),
          title: Text(_peerLabel),
          subtitle: const Text('Remote'),
          onTap: () => _go(_Place.remote, ''),
        ),
      ],
    );
  }

  Widget _phoneList() {
    if (_phone.isEmpty) return const Center(child: Text('This folder is empty.'));
    return ListView.builder(
      itemCount: _phone.length,
      itemBuilder: (context, index) {
        final file = _phone[index];
        final selected = _pickedLocal && _picked == file.path;
        return ListTile(
          selected: selected,
          leading: Icon(file.isFolder ? Icons.folder : Icons.insert_drive_file_outlined),
          title: Text(file.name, maxLines: 1, overflow: TextOverflow.ellipsis),
          subtitle: Text(file.sizeText),
          onTap: () => _pick(local: true, path: file.path, folder: file.isFolder),
          onLongPress: () => _commands(local: true, path: file.path, name: file.name, folder: file.isFolder),
        );
      },
    );
  }

  Widget _remoteList() {
    if (!session.filesOpen) {
      return Center(
        child: FilledButton.icon(
          onPressed: () => _go(_Place.remote, ''),
          icon: const Icon(Icons.folder_open),
          label: const Text('Open their PC'),
        ),
      );
    }
    if (session.files.isEmpty) return const Center(child: Text('This folder is empty.'));
    return ListView.builder(
      itemCount: session.files.length,
      itemBuilder: (context, index) {
        final file = session.files[index];
        final selected = !_pickedLocal && _picked == file.path;
        return ListTile(
          selected: selected,
          leading: Icon(file.isFolder ? Icons.folder : Icons.insert_drive_file_outlined),
          title: Text(_driveLabel(file), maxLines: 1, overflow: TextOverflow.ellipsis),
          subtitle: Text(file.isFolder ? (file.path.length <= 3 ? 'Drive' : 'Folder') : file.sizeText),
          onTap: () => _pick(local: false, path: file.path, folder: file.isFolder),
          onLongPress: () => _commands(local: false, path: file.path, name: file.name, folder: file.isFolder),
        );
      },
    );
  }

  void _copySelection() => _holdSelection(move: false);

  void _holdSelection({required bool move}) {
    if (_place == _Place.phone && _pickedLocal) {
      final file = _phone.cast<LocalEntry?>().firstWhere((entry) => entry!.path == _picked, orElse: () => null);
      if (file == null) return;
      setState(() {
        _clipLocal = true;
        _clipMove = move;
        _clipFolder = file.isFolder;
        _clipPath = file.path;
        _clipName = file.name;
      });
      return;
    }
    final file = session.files.cast<RemoteFile?>().firstWhere((entry) => entry!.path == _picked, orElse: () => null);
    if (file == null) return;
    setState(() {
      _clipLocal = false;
      _clipMove = move;
      _clipFolder = file.isFolder;
      _clipPath = file.path;
      _clipName = file.name;
    });
  }

  RemoteFile _remoteFile(String path, String name) {
    for (final entry in session.files) {
      if (entry.path == path) return entry;
    }
    return RemoteFile(path: path, name: name, isFolder: false, size: -1);
  }

  Future<void> _paste() async {
    final path = _clipPath;
    final name = _clipName;
    if (path == null || name == null) return;
    final move = _clipMove;
    var started = false;
    if (_clipLocal && _place == _Place.phone) {
      await session.transferLocal(path, _local, move);
      await _openLocal(_local);
      started = true;
    } else if (_clipLocal && _place == _Place.remote) {
      if (_clipFolder) {
        _say('Folders cannot be copied to the PC yet.');
        return;
      }
      if (session.folder.isEmpty) return;
      started = await _startUpload(name, path, move: move) != null;
    } else if (!_clipLocal && _place == _Place.remote) {
      if (session.folder.isEmpty) return;
      await session.transferRemote(path, session.folder, move);
      started = true;
    } else if (!_clipLocal && _place == _Place.phone) {
      if (_clipFolder) {
        _say('Folders cannot be copied to the phone yet.');
        return;
      }
      final file = _remoteFile(path, name);
      final t = await session.download(
        file,
        intoFolder: _local,
        afterDone: move ? () => session.deleteRemote(file) : null,
      );
      started = t != null;
      if (t != null) {
        unawaited(t.finished.then((_) {
          if (mounted) unawaited(_openLocal(_local));
        }));
      }
    }
    if (move && started) {
      setState(() {
        _clipPath = null;
        _clipMove = false;
      });
    }
  }
  Future<void> _commands({required bool local, required String path, required String name, required bool folder}) async {
    final action = await showModalBottomSheet<String>(
      context: context,
      builder: (context) => SafeArea(
        child: Column(
          mainAxisSize: MainAxisSize.min,
          children: [
            ListTile(title: Text(name), enabled: false),
            ListTile(leading: const Icon(Icons.copy), title: const Text('Copy'), onTap: () => Navigator.pop(context, 'copy')),
            ListTile(leading: const Icon(Icons.drive_file_move_outline), title: const Text('Move'), onTap: () => Navigator.pop(context, 'move')),
            ListTile(leading: const Icon(Icons.delete_outline), title: const Text('Delete'), onTap: () => Navigator.pop(context, 'delete')),
            ListTile(leading: const Icon(Icons.open_in_new), title: const Text('Open'), onTap: () => Navigator.pop(context, 'open')),
            if (!folder) ListTile(leading: const Icon(Icons.apps), title: const Text('Open with'), onTap: () => Navigator.pop(context, 'openwith')),
          ],
        ),
      ),
    );
    if (!mounted || action == null) return;
    setState(() {
      _pickedLocal = local;
      _picked = path;
    });
    if (action == 'copy') _holdSelection(move: false);
    if (action == 'move') _holdSelection(move: true);
    if (action == 'delete') {
      final yes = await showDialog<bool>(
        context: context,
        builder: (context) => AlertDialog(
          title: const Text('Delete'),
          content: Text('Delete $name?'),
          actions: [
            TextButton(onPressed: () => Navigator.pop(context, false), child: const Text('Cancel')),
            FilledButton(onPressed: () => Navigator.pop(context, true), child: const Text('Delete')),
          ],
        ),
      );
      if (yes != true) return;
      if (local) {
        await session.deleteLocal(path);
        await _openLocal(_local);
      } else {
        try {
          await session.deleteRemote(RemoteFile(path: path, name: name, isFolder: folder, size: 0));
        } catch (_) {
          _say('Not connected to the PC. Nothing was deleted.');
          return;
        }
        await session.browse(session.folder);
      }
    }
    if (action == 'open') {
      if (folder) {
        _go(local ? _Place.phone : _Place.remote, path);
      } else if (local) {
        await session.openLocal(path);
      } else {
        await session.download(_remoteFile(path, name), intoFolder: _localRoot, openAfter: true);
      }
    }
    if (action == 'openwith') {
      if (local) {
        await session.openLocal(path, chooser: true);
      } else {
        await session.download(_remoteFile(path, name), intoFolder: _localRoot, openAfter: true, chooser: true);
      }
    }
  }

  Future<void> _newLocalFolder() async {
    final name = await _askName(context);
    if (name == null) return;
    await session.makeLocalFolder(_local, name);
    await _openLocal(_local);
  }

  String _driveLabel(RemoteFile file) {
    final name = file.name;
    if (file.isFolder && RegExp(r'^[A-Za-z]:$').hasMatch(name)) return '$name\\';
    return name;
  }

  List<Transfer> get _fileTransfers => session.transfers
      .where((t) => t.kind != TransferKind.chatSend && t.kind != TransferKind.chatReceive)
      .toList();

  Widget _transfers(BuildContext context) {
    final items = _fileTransfers;
    return Material(
      color: Theme.of(context).colorScheme.surfaceContainerHigh,
      child: Column(
        children: [
          for (final t in items.reversed.take(3))
            ListTile(
              dense: true,
              leading: t.isActive
                  ? SizedBox(
                      width: 28,
                      height: 28,
                      child: CircularProgressIndicator(
                        value: t.state == TransferState.running && t.total > 0 ? t.progress : null,
                        strokeWidth: 3,
                      ),
                    )
                  : Icon(t.state == TransferState.done ? Icons.check_circle_outline : Icons.error_outline),
              title: Text(t.name, maxLines: 1, overflow: TextOverflow.ellipsis),
              subtitle: Text(
                t.savedPath != null && t.state == TransferState.done ? '${t.statusText} - ${t.savedPath}' : t.statusText,
                maxLines: 2,
                overflow: TextOverflow.ellipsis,
              ),
              trailing: IconButton(
                tooltip: t.isActive ? 'Cancel' : 'Hide',
                onPressed: () => t.isActive ? session.cancelTransfer(t.id) : session.dismissTransfer(t.id),
                icon: const Icon(Icons.close),
              ),
            ),
        ],
      ),
    );
  }

  void _say(String text) {
    if (!mounted) return;
    ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text(text)));
  }

  /// Files in the PC folder we are looking at that already have this name.
  bool _remoteHas(String name) {
    final lower = name.toLowerCase();
    return session.files.any((entry) => !entry.isFolder && entry.name.toLowerCase() == lower);
  }

  Future<bool> _confirmReplace(String name) async {
    final yes = await showDialog<bool>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('Replace file'),
        content: Text('$name is already in this folder on the PC. Replace it?'),
        actions: [
          TextButton(onPressed: () => Navigator.pop(context, false), child: const Text('Cancel')),
          FilledButton(onPressed: () => Navigator.pop(context, true), child: const Text('Replace')),
        ],
      ),
    );
    return yes == true;
  }

  /// Starts an upload; a move deletes the phone original only after the PC confirmed the copy.
  Future<Transfer?> _startUpload(String name, String path, {required bool move}) async {
    if (_remoteHas(name) && !await _confirmReplace(name)) return null;
    final t = await session.uploadPath(
      session.folder,
      name,
      path,
      afterDone: move ? () => session.deleteLocal(path) : null,
    );
    if (t == null) {
      _say('Could not start the copy.');
      return null;
    }
    unawaited(t.finished.then((_) {
      if (mounted) unawaited(_openLocal(_local));
    }));
    return t;
  }

  Future<void> _upload(BuildContext context) async {
    final picked = await FilePicker.platform.pickFiles(allowMultiple: true);
    if (picked == null || picked.files.isEmpty) return;
    for (final file in picked.files) {
      final path = file.path;
      if (path == null || path.isEmpty) continue;
      await _startUpload(file.name, path, move: false);
    }
  }

  Future<String?> _askName(BuildContext context) async {
    final controller = TextEditingController();
    final name = await showDialog<String>(
      context: context,
      builder: (context) => AlertDialog(
        title: const Text('New folder'),
        content: TextField(controller: controller, decoration: const InputDecoration(hintText: 'Name')),
        actions: [
          TextButton(onPressed: () => Navigator.pop(context), child: const Text('Cancel')),
          FilledButton(onPressed: () => Navigator.pop(context, controller.text.trim()), child: const Text('Create')),
        ],
      ),
    );
    controller.dispose();
    return name == null || name.isEmpty ? null : name;
  }
}

class ScreenPane extends StatefulWidget {
  const ScreenPane({
    super.key,
    required this.session,
    required this.fullscreen,
    required this.onEnterFullscreen,
    required this.onExitFullscreen,
  });

  final DeskSession session;
  final bool fullscreen;
  final VoidCallback onEnterFullscreen;
  final VoidCallback onExitFullscreen;

  @override
  State<ScreenPane> createState() => _ScreenPaneState();
}

enum _PointerMode { touch, trackpad }

class _ScreenPaneState extends State<ScreenPane> {
  ui.Image? _image;
  int _revision = -1;
  bool _painting = false;
  bool _tools = false;
  Timer? _holdTimer;
  final TextEditingController _keys = TextEditingController(text: '\u200b');
  final FocusNode _keysFocus = FocusNode();
  _PointerMode _mode = _PointerMode.touch;
  String _typed = '\u200b';
  bool _editingField = false;
  final Map<int, Offset> _points = {};
  Offset _downLocal = Offset.zero;
  Offset? _centroid;
  bool _moved = false;
  bool _held = false;
  bool _leftDown = false;
  double _wheelCarry = 0;
  double? _padX;
  double? _padY;
  double _scale = 1;
  Offset _pan = Offset.zero;
  double _span0 = 0;
  double _scale0 = 1;
  Offset _pan0 = Offset.zero;
  Offset _center0 = Offset.zero;
  bool _pinching = false;

  DeskSession get session => widget.session;

  @override
  void initState() {
    super.initState();
    session.addListener(_onFrame);
    HardwareKeyboard.instance.addHandler(_hardware);
    _keysFocus.addListener(() {
      if (mounted) setState(() {});
    });
  }

  @override
  void dispose() {
    _holdTimer?.cancel();
    session.removeListener(_onFrame);
    HardwareKeyboard.instance.removeHandler(_hardware);
    _image?.dispose();
    _keys.dispose();
    _keysFocus.dispose();
    super.dispose();
  }

  void _onFrame() {
    final buffer = session.screen;
    if (buffer.revision == _revision || buffer.pixels == null || _painting) {
      setState(() {});
      return;
    }
    _painting = true;
    final pixels = Uint8List.fromList(buffer.pixels!);
    final width = buffer.width;
    final height = buffer.height;
    final revision = buffer.revision;
    ui.decodeImageFromPixels(pixels, width, height, ui.PixelFormat.rgba8888, (image) {
      _painting = false;
      if (!mounted) {
        image.dispose();
        return;
      }
      setState(() {
        _image?.dispose();
        _image = image;
        _revision = revision;
        if (_mode == _PointerMode.trackpad && _points.isEmpty && session.screen.cursorVisible) {
          _padX = session.screen.cursorX.toDouble();
          _padY = session.screen.cursorY.toDouble();
        }
      });
      if (session.screen.revision != revision) _onFrame();
    });
  }

  bool _hardware(KeyEvent event) {
    if (!session.viewing || !_keysFocus.hasFocus) return false;
    if (event.logicalKey.keyLabel.length == 1) return false;
    final vk = _vk(event.logicalKey);
    if (vk == null) return false;
    final up = event is KeyUpEvent;
    unawaited(session.steer('K,$vk,${up ? 'up' : 'down'}'));
    return true;
  }

  @override
  Widget build(BuildContext context) {
    if (!session.viewing) {
      return Center(
        child: Wrap(
          alignment: WrapAlignment.center,
          spacing: 12,
          runSpacing: 8,
          children: [
            FilledButton.icon(
              onPressed: () => unawaited(session.requestWatch()),
              icon: const Icon(Icons.monitor),
              label: const Text('Watch only'),
            ),
            OutlinedButton.icon(
              onPressed: () => unawaited(session.requestWatch(control: true)),
              icon: const Icon(Icons.mouse),
              label: const Text('Watch and control'),
            ),
          ],
        ),
      );
    }
    return Stack(
      fit: StackFit.expand,
      children: [
        _picture(),
        Positioned(right: 12, bottom: 12, child: _controlBar()),
        Positioned(left: 12, top: 12, child: _rightsChip()),
        Positioned(
          left: 0,
          bottom: 0,
          width: 1,
          height: 1,
          child: IgnorePointer(
            child: Opacity(
            opacity: 0,
            child: TextField(
              controller: _keys,
              focusNode: _keysFocus,
              showCursor: false,
              enableSuggestions: false,
              autocorrect: false,
              keyboardType: TextInputType.text,
              textInputAction: TextInputAction.send,
              onChanged: _onRemoteText,
              onSubmitted: (_) {
                _tapKey(13);
                _resetField();
                _keysFocus.requestFocus();
              },
            ),
            ),
          ),
        ),
      ],
    );
  }

  Widget _rightsChip() {
    final control = session.hostRights.control;
    return Material(
      color: const Color(0x99111318),
      borderRadius: BorderRadius.circular(20),
      clipBehavior: Clip.antiAlias,
      child: Padding(
        padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 4),
        child: Row(
          mainAxisSize: MainAxisSize.min,
          children: [
            Text(control ? 'You can control' : 'View only', style: const TextStyle(color: Colors.white)),
            if (!control)
              TextButton(
                onPressed: () => unawaited(session.requestControl()),
                child: const Text('Ask for control'),
              ),
          ],
        ),
      ),
    );
  }

  Widget _controlBar() {
    return Material(
      color: const Color(0x66111318),
      elevation: 0,
      borderRadius: BorderRadius.circular(28),
      clipBehavior: Clip.antiAlias,
      child: _tools
          ? Row(
              mainAxisSize: MainAxisSize.min,
              children: [
                IconButton(
                  tooltip: 'Hide controls',
                  onPressed: () => setState(() => _tools = false),
                  icon: const Icon(Icons.close),
                ),
                _modeButton(_PointerMode.touch, Icons.touch_app, 'Touch'),
                _modeButton(_PointerMode.trackpad, Icons.mouse, 'Cursor'),
                IconButton(
                  tooltip: _keysFocus.hasFocus ? 'Hide keyboard' : 'Keyboard',
                  onPressed: _toggleKeyboard,
                  style: IconButton.styleFrom(
                    backgroundColor: _keysFocus.hasFocus ? Theme.of(context).colorScheme.primary : null,
                    foregroundColor: _keysFocus.hasFocus ? Theme.of(context).colorScheme.onPrimary : null,
                  ),
                  icon: const Icon(Icons.keyboard_alt_outlined),
                ),
                IconButton(
                  tooltip: widget.fullscreen ? 'Exit full screen' : 'Full screen',
                  onPressed: widget.fullscreen ? widget.onExitFullscreen : widget.onEnterFullscreen,
                  icon: Icon(widget.fullscreen ? Icons.fullscreen_exit : Icons.fullscreen),
                ),
                PopupMenuButton<int>(
                  tooltip: 'Picture quality',
                  icon: const Icon(Icons.tune),
                  onSelected: session.chooseQuality,
                  itemBuilder: (context) => [
                    for (var i = 0; i < DeskSession.qualities.length; i++)
                      PopupMenuItem(
                        value: i,
                        child: Text(session.qualityIndex == i ? '${DeskSession.qualities[i].title}  \u2713' : DeskSession.qualities[i].title),
                      ),
                  ],
                ),
                IconButton(tooltip: 'Stop', onPressed: session.stopWatching, icon: const Icon(Icons.stop_circle_outlined)),
              ],
            )
          : IconButton(
              tooltip: 'Controls',
              onPressed: () => setState(() => _tools = true),
              icon: const Icon(Icons.tune),
            ),
    );
  }

  Widget _modeButton(_PointerMode mode, IconData icon, String tip) {
    final selected = _mode == mode;
    final scheme = Theme.of(context).colorScheme;
    return IconButton(
      tooltip: tip,
      onPressed: () => setState(() => _mode = mode),
      style: IconButton.styleFrom(
        backgroundColor: selected ? scheme.primary : null,
        foregroundColor: selected ? scheme.onPrimary : null,
      ),
      icon: Icon(icon),
    );
  }

  void _toggleKeyboard() {
    if (_keysFocus.hasFocus) {
      _keysFocus.unfocus();
      return;
    }
    _resetField();
    _keysFocus.requestFocus();
  }

  void _resetField() {
    _editingField = true;
    _typed = '\u200b';
    _keys.value = const TextEditingValue(text: '\u200b', selection: TextSelection.collapsed(offset: 1));
    _editingField = false;
  }

  void _onRemoteText(String next) {
    if (_editingField) return;
    if (next.isEmpty) {
      _tapKey(8);
      _resetField();
      return;
    }
    if (!next.startsWith('\u200b')) next = '\u200b$next';
    final prev = _typed;
    var same = 0;
    while (same < prev.length && same < next.length && prev.codeUnitAt(same) == next.codeUnitAt(same)) {
      same++;
    }
    for (var i = 0; i < prev.length - same; i++) {
      _tapKey(8);
    }
    for (final rune in next.substring(same).runes) {
      _sendChar(String.fromCharCode(rune));
    }
    if (next.length > 48) {
      _resetField();
      return;
    }
    _typed = next;
    if (_keys.text != next) {
      _editingField = true;
      _keys.value = TextEditingValue(text: next, selection: TextSelection.collapsed(offset: next.length));
      _editingField = false;
    }
  }

  Widget _picture() {
    return LayoutBuilder(
      builder: (context, constraints) {
        final box = Size(constraints.maxWidth, constraints.maxHeight);
        final origin = _origin(box);
        final frame = origin == null ? null : Rect.fromLTWH(origin.left, origin.top, origin.width, origin.height);
        return Stack(
          fit: StackFit.expand,
          children: [
            Listener(
              behavior: HitTestBehavior.opaque,
              onPointerDown: (event) => _pointerDown(event, box),
              onPointerMove: (event) => _pointerMove(event, box),
              onPointerUp: (event) => _pointerUp(event, box),
              onPointerCancel: (event) => _pointerUp(event, box),
              child: ClipRect(
                child: Transform(
                  alignment: Alignment.topLeft,
                  transform: _viewMatrix(box),
                  child: ColoredBox(
                    color: Colors.black,
                    child: SizedBox.expand(
                      child: Stack(
                        fit: StackFit.expand,
                        children: [
                          if (_image == null)
                            const Center(child: Text('Waiting for their screen…'))
                          else
                            CustomPaint(size: Size.infinite, painter: _FramePainter(_image!, frame)),
                          if (_mode == _PointerMode.trackpad) _cursor(box),
                        ],
                      ),
                    ),
                  ),
                ),
              ),
            ),
          ],
        );
      },
    );
  }

  void _pointerDown(PointerEvent event, Size box) {
    _points[event.pointer] = event.localPosition;
    if (_points.length == 1) {
      _downLocal = event.localPosition;
      _moved = false;
      _held = false;
      _centroid = null;
      _holdTimer?.cancel();
      _holdTimer = Timer(const Duration(milliseconds: 380), () {
        if (!mounted || _moved || _points.length != 1) return;
        if (_mode == _PointerMode.trackpad) {
          _clickAtPad('rd', box);
          _clickAtPad('ru', box);
          _held = true;
        } else {
          _held = true;
        }
      });
      return;
    }
    _holdTimer?.cancel();
    _releaseLeft(event.localPosition, box);
    _span0 = _span();
    _scale0 = _scale;
    _pan0 = _pan;
    _center0 = _average();
    _centroid = _center0;
    _pinching = false;
    _moved = true;
  }

  void _pointerMove(PointerMoveEvent event, Size box) {
    if (!_points.containsKey(event.pointer)) return;
    final previous = _points[event.pointer]!;
    _points[event.pointer] = event.localPosition;
    if (_points.length >= 2) {
      _twoFingers(box);
      return;
    }
    final travel = event.localPosition - _downLocal;
    if (travel.distance > 12) _moved = true;
    final delta = event.localPosition - previous;
    if (_mode == _PointerMode.trackpad) {
      if (_moved) _nudge(delta.dx, delta.dy, box);
      return;
    }
    if (_held && _moved) {
      if (!_leftDown) {
        _click(event.localPosition, box, 'ld');
        _leftDown = true;
      } else {
        _click(event.localPosition, box, 'mv');
      }
      return;
    }
    if (_moved) _scroll(event.localPosition, delta.dy, box);
  }

  void _pointerUp(PointerEvent event, Size box) {
    final at = _points.remove(event.pointer) ?? event.localPosition;
    _holdTimer?.cancel();
    if (_points.isNotEmpty) {
      _centroid = _points.length >= 2 ? _average() : null;
      _moved = true;
      return;
    }
    if (_leftDown) {
      _click(at, box, 'lu');
      _leftDown = false;
    } else if (!_moved && !_held) {
      if (_mode == _PointerMode.trackpad) {
        _clickAtPad('ld', box);
        _clickAtPad('lu', box);
      } else {
        _click(at, box, 'ld');
        _click(at, box, 'lu');
      }
    } else if (_held && !_moved && _mode == _PointerMode.touch) {
      _click(at, box, 'rd');
      _click(at, box, 'ru');
    }
    _held = false;
    _centroid = null;
  }

  void _releaseLeft(Offset local, Size box) {
    if (!_leftDown) return;
    _click(local, box, 'lu');
    _leftDown = false;
  }

  void _nudge(double dx, double dy, Size box) {
    final origin = _origin(box);
    if (origin == null) return;
    _seedPad(origin);
    final scaleX = origin.screenW / origin.width / _scale;
    final scaleY = origin.screenH / origin.height / _scale;
    _padX = (_padX! + dx * scaleX).clamp(0, origin.screenW - 1).toDouble();
    _padY = (_padY! + dy * scaleY).clamp(0, origin.screenH - 1).toDouble();
    unawaited(session.steer('M,${_padX!.round()},${_padY!.round()},mv'));
    setState(() {});
  }

  void _seedPad(_Fit origin) {
    if (_padX != null && _padY != null) return;
    final buffer = session.screen;
    _padX = (buffer.cursorVisible ? buffer.cursorX : origin.screenW / 2).toDouble().clamp(0, origin.screenW - 1).toDouble();
    _padY = (buffer.cursorVisible ? buffer.cursorY : origin.screenH / 2).toDouble().clamp(0, origin.screenH - 1).toDouble();
  }

  void _scroll(Offset local, double dy, Size box) {
    if (dy.abs() < 0.4) return;
    final (int, int)? point;
    if (_mode == _PointerMode.trackpad) {
      final origin = _origin(box);
      if (origin == null) return;
      _seedPad(origin);
      point = (_padX!.round(), _padY!.round());
    } else {
      point = _map(_fromView(local, box), box);
    }
    if (point == null) return;
    _wheelCarry += dy * 4;
    while (_wheelCarry >= 48) {
      _wheelCarry -= 48;
      unawaited(session.steer('M,${point.$1},${point.$2},wh,120'));
    }
    while (_wheelCarry <= -48) {
      _wheelCarry += 48;
      unawaited(session.steer('M,${point.$1},${point.$2},wh,-120'));
    }
  }

  void _clickAtPad(String action, Size box) {
    final origin = _origin(box);
    if (origin != null) _seedPad(origin);
    if (_padX == null || _padY == null) return;
    unawaited(session.steer('M,${_padX!.round()},${_padY!.round()},$action'));
  }

  Offset _average() {
    var x = 0.0;
    var y = 0.0;
    for (final point in _points.values) {
      x += point.dx;
      y += point.dy;
    }
    return Offset(x / _points.length, y / _points.length);
  }

  void _twoFingers(Size box) {
    final span = _span();
    final center = _average();
    if (!_pinching && _span0 > 1 && (span - _span0).abs() > 22) _pinching = true;
    if (_pinching && _span0 > 1) {
      final c = Offset(box.width / 2, box.height / 2);
      final under = c + (_center0 - _pan0 - c) / _scale0;
      _scale = (_scale0 * span / _span0).clamp(1.0, 4.0);
      _pan = center - c - (under - c) * _scale;
      _clampView(box);
      setState(() {});
      return;
    }
    final last = _centroid ?? center;
    _centroid = center;
    if (_scale > 1.01) {
      _pan += center - last;
      _clampView(box);
      setState(() {});
      return;
    }
    _scroll(center, center.dy - last.dy, box);
  }

  double _span() {
    if (_points.length < 2) return 0;
    final points = _points.values.toList();
    return (points[0] - points[1]).distance;
  }

  void _clampView(Size box) {
    if (_scale <= 1.02) {
      _scale = 1;
      _pan = Offset.zero;
      return;
    }
    final maxX = box.width * (_scale - 1) / 2;
    final maxY = box.height * (_scale - 1) / 2;
    _pan = Offset(_pan.dx.clamp(-maxX, maxX), _pan.dy.clamp(-maxY, maxY));
  }

  Offset _fromView(Offset local, Size box) {
    final c = Offset(box.width / 2, box.height / 2);
    return c + (local - _pan - c) / _scale;
  }

  Matrix4 _viewMatrix(Size box) {
    final c = Offset(box.width / 2, box.height / 2);
    return Matrix4.identity()
      ..translateByDouble(c.dx + _pan.dx, c.dy + _pan.dy, 0, 1)
      ..scaleByDouble(_scale, _scale, 1, 1)
      ..translateByDouble(-c.dx, -c.dy, 0, 1);
  }

  void _click(Offset local, Size box, String action) {
    final point = _map(_fromView(local, box), box);
    if (point == null) return;
    unawaited(session.steer('M,${point.$1},${point.$2},$action'));
  }

  Widget _cursor(Size box) {
    final buffer = session.screen;
    final origin = _origin(box);
    if (origin == null) return const SizedBox.shrink();
    final localPad = _mode == _PointerMode.trackpad && _padX != null && _padY != null;
    if (!localPad && !buffer.cursorVisible) return const SizedBox.shrink();
    final x = localPad ? _padX! : buffer.cursorX.toDouble();
    final y = localPad ? _padY! : buffer.cursorY.toDouble();
    final dx = origin.left + x / origin.screenW * origin.width;
    final dy = origin.top + y / origin.screenH * origin.height;
    return Positioned(
      left: dx,
      top: dy,
      child: IgnorePointer(
        child: CustomPaint(size: const Size(18, 22), painter: _TipCursor()),
      ),
    );
  }

  (int, int)? _map(Offset local, Size box) {
    final origin = _origin(box);
    if (origin == null) return null;
    if (local.dx < origin.left || local.dy < origin.top || local.dx > origin.left + origin.width || local.dy > origin.top + origin.height) {
      return null;
    }
    final x = ((local.dx - origin.left) / origin.width * origin.screenW).round().clamp(0, origin.screenW - 1);
    final y = ((local.dy - origin.top) / origin.height * origin.screenH).round().clamp(0, origin.screenH - 1);
    return (x, y);
  }

  _Fit? _origin(Size box) {
    final buffer = session.screen;
    final frameW = buffer.width;
    final frameH = buffer.height;
    if (frameW < 2 || frameH < 2 || box.width < 2 || box.height < 2) return null;
    final screenW = buffer.screenW > 1 ? buffer.screenW : frameW;
    final screenH = buffer.screenH > 1 ? buffer.screenH : frameH;
    // Letterbox to the real desktop, the same box the pointer is mapped into,
    // so a different resolution or a smaller encoded picture stays aligned.
    final aspect = screenW / screenH;
    var width = box.width;
    var height = width / aspect;
    if (height > box.height) {
      height = box.height;
      width = height * aspect;
    }
    return _Fit((box.width - width) / 2, (box.height - height) / 2, width, height, screenW, screenH);
  }

  void _tapKey(int vk) {
    unawaited(session.steer('K,$vk,down'));
    unawaited(session.steer('K,$vk,up'));
  }

  void _sendChar(String char) {
    if (char == '\u200b') return;
    if (char == '\n' || char == '\r') {
      _tapKey(13);
      return;
    }
    final stroke = _stroke(char);
    if (stroke == null) return;
    if (stroke.$2) unawaited(session.steer('K,16,down'));
    _tapKey(stroke.$1);
    if (stroke.$2) unawaited(session.steer('K,16,up'));
  }
}

class _Fit {
  _Fit(this.left, this.top, this.width, this.height, this.screenW, this.screenH);
  final double left;
  final double top;
  final double width;
  final double height;
  final int screenW;
  final int screenH;
}

class _TipCursor extends CustomPainter {
  @override
  void paint(Canvas canvas, Size size) {
    final path = Path()
      ..moveTo(0, 0)
      ..lineTo(0, 16)
      ..lineTo(4.2, 12.2)
      ..lineTo(7.6, 19)
      ..lineTo(10.4, 17.8)
      ..lineTo(7, 11.2)
      ..lineTo(12.5, 11.2)
      ..close();
    canvas.drawPath(path, Paint()..color = const Color(0xFF111111));
    canvas.drawPath(
      path,
      Paint()
        ..color = const Color(0xFFFFFFFF)
        ..style = PaintingStyle.stroke
        ..strokeWidth = 1.3,
    );
  }

  @override
  bool shouldRepaint(_TipCursor oldDelegate) => false;
}

class _FramePainter extends CustomPainter {
  _FramePainter(this.image, this.dest);
  final ui.Image image;
  final Rect? dest;

  @override
  void paint(Canvas canvas, Size size) {
    final target = dest ?? _fitted(size);
    canvas.drawImageRect(
      image,
      Rect.fromLTWH(0, 0, image.width.toDouble(), image.height.toDouble()),
      target,
      Paint()..filterQuality = FilterQuality.medium,
    );
  }

  Rect _fitted(Size size) {
    final aspect = image.width / image.height;
    var width = size.width;
    var height = width / aspect;
    if (height > size.height) {
      height = size.height;
      width = height * aspect;
    }
    return Rect.fromLTWH((size.width - width) / 2, (size.height - height) / 2, width, height);
  }

  @override
  bool shouldRepaint(_FramePainter oldDelegate) => oldDelegate.image != image || oldDelegate.dest != dest;
}

int? _vk(LogicalKeyboardKey key) {
  if (key == LogicalKeyboardKey.enter) return 13;
  if (key == LogicalKeyboardKey.backspace) return 8;
  if (key == LogicalKeyboardKey.tab) return 9;
  if (key == LogicalKeyboardKey.escape) return 27;
  if (key == LogicalKeyboardKey.space) return 32;
  if (key == LogicalKeyboardKey.arrowLeft) return 37;
  if (key == LogicalKeyboardKey.arrowUp) return 38;
  if (key == LogicalKeyboardKey.arrowRight) return 39;
  if (key == LogicalKeyboardKey.arrowDown) return 40;
  if (key == LogicalKeyboardKey.delete) return 46;
  final label = key.keyLabel;
  if (label.length == 1) return _vkChar(label.toLowerCase());
  return null;
}

int? _vkChar(String letter) {
  return _stroke(letter)?.$1;
}

(int, bool)? _stroke(String char) {
  if (char.length != 1) return null;
  final code = char.codeUnitAt(0);
  if (code >= 97 && code <= 122) return (code - 32, false);
  if (code >= 65 && code <= 90) return (code, true);
  if (code >= 48 && code <= 57) return (code, false);
  const plain = <String, int>{
    ' ': 32,
    '-': 189,
    '=': 187,
    '[': 219,
    ']': 221,
    '\\': 220,
    ';': 186,
    "'": 222,
    ',': 188,
    '.': 190,
    '/': 191,
    '`': 192,
  };
  const shifted = <String, int>{
    '!': 49,
    '@': 50,
    '#': 51,
    '\$': 52,
    '%': 53,
    '^': 54,
    '&': 55,
    '*': 56,
    '(': 57,
    ')': 48,
    '_': 189,
    '+': 187,
    '{': 219,
    '}': 221,
    '|': 220,
    ':': 186,
    '"': 222,
    '<': 188,
    '>': 190,
    '?': 191,
    '~': 192,
  };
  final direct = plain[char];
  if (direct != null) return (direct, false);
  final withShift = shifted[char];
  if (withShift != null) return (withShift, true);
  return null;
}

/// Menu > Connection log: the last link events, newest first, with a Copy button.
class DiagPage extends StatelessWidget {
  const DiagPage({super.key});

  @override
  Widget build(BuildContext context) {
    return ListenableBuilder(
      listenable: Diag.instance,
      builder: (context, _) {
        final lines = Diag.instance.lines.reversed.toList();
        return Scaffold(
          appBar: AppBar(
            title: const Text('Connection log'),
            actions: [
              IconButton(
                tooltip: 'Copy all',
                icon: const Icon(Icons.copy),
                onPressed: lines.isEmpty
                    ? null
                    : () {
                        Clipboard.setData(ClipboardData(text: Diag.instance.lines.join('\n')));
                        ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content: Text('Log copied. Paste it in a chat to share.')));
                      },
              ),
            ],
          ),
          body: lines.isEmpty
              ? const Center(child: Text('Nothing yet. Connect to a device and try again.'))
              : ListView.builder(
                  padding: const EdgeInsets.all(12),
                  itemCount: lines.length,
                  itemBuilder: (_, i) => Padding(
                    padding: const EdgeInsets.symmetric(vertical: 2),
                    child: SelectableText(lines[i], style: const TextStyle(fontFamily: 'monospace', fontSize: 12)),
                  ),
                ),
        );
      },
    );
  }
}
