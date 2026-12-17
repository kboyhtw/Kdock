/// What the other device may do on a live link. The gate decides every incoming command
/// before any handler sees it. It is pure: no files, no sockets.
library;

class Rights {
  const Rights({this.view = false, this.control = false, this.clipboard = false, this.files = false});

  /// Chat, chat files, files sent to the Inbox are always allowed ("basic").
  final bool view;
  final bool control;
  final bool clipboard;
  final bool files;

  static const Rights none = Rights();

  Rights copyWith({bool? view, bool? control, bool? clipboard, bool? files}) => Rights(
        view: view ?? this.view,
        control: control ?? this.control,
        clipboard: clipboard ?? this.clipboard,
        files: files ?? this.files,
      );

  bool get isNone => !view && !control && !clipboard && !files;

  String toList() => [
        if (view) 'view',
        if (control) 'control',
        if (clipboard) 'clipboard',
        if (files) 'files',
      ].join(',');

  static Rights parse(String text) {
    final names = text.split(',').map((e) => e.trim().toLowerCase()).toSet();
    return Rights(
      view: names.contains('view'),
      control: names.contains('control'),
      clipboard: names.contains('clipboard'),
      files: names.contains('files'),
    );
  }

  @override
  bool operator ==(Object other) =>
      other is Rights &&
      other.view == view &&
      other.control == control &&
      other.clipboard == clipboard &&
      other.files == files;

  @override
  int get hashCode => Object.hash(view, control, clipboard, files);
}

/// What the gate needs to know about the link.
class GateContext {
  GateContext({
    this.rights = Rights.none,
    this.weAreViewer = false,
    this.weAreBrowser = false,
    this.known = _noKnown,
  });

  /// What the other device may do to us.
  final Rights rights;

  /// We asked to watch and it was allowed.
  final bool weAreViewer;

  /// We asked to browse and it was allowed.
  final bool weAreBrowser;

  /// Is [id] a transfer we know? [kind] is one of: chat, inbox, put, file, any.
  final bool Function(String kind, String id) known;

  static bool _noKnown(String kind, String id) => false;
}

class GateDecision {
  const GateDecision.allow() : allowed = true, need = '';
  const GateDecision.refuse(this.need) : allowed = false;
  final bool allowed;

  /// What was missing, for the log (never shown to the other device).
  final String need;
}

const GateDecision _yes = GateDecision.allow();

const Set<String> _filesCommands = {
  'files:getdrives',
  'files:getfile',
  'files:put',
  'files:mkdir',
  'files:copyfile',
  'files:movefile',
  'files:delete',
};

const Set<String> _viewCommands = {
  'remote:ack',
  'remote:ready',
  'remote:resume',
  'remote:accept',
};

const Set<String> _clipCommands = {
  'remote:cliptext',
  'remote:clipon',
  'remote:clipoff',
  'remote:clipget',
  'remote:clipflush',
  'remote:clipempty',
  'remote:clipboard',
};

const Set<String> _viewerCommands = {
  'remote:frame',
  'remote:delta',
  'remote:region',
  'remote:cursor',
  'remote:stop',
  'remote:mark',
};

/// The command name: the instruction up to its first colon, lower case.
String commandOf(String instruction) {
  final lower = instruction.toLowerCase();
  final colon = lower.indexOf(':');
  return colon < 0 ? lower : lower.substring(0, colon);
}

/// "files:getdrives:Name" and "remote:frame:800,600" have a verb after the first colon.
String verbOf(String instruction) {
  final parts = instruction.toLowerCase().split(':');
  if (parts.length >= 2) return '${parts[0]}:${parts[1]}';
  return parts.first;
}

String _idOf(String instruction, int index) {
  final parts = instruction.split(':');
  return index < parts.length ? parts[index] : '';
}

class AccessGate {
  /// Decides one incoming packet by its instruction. Unknown commands are refused.
  static GateDecision decide(String instruction, GateContext ctx) {
    final lower = instruction.toLowerCase();
    final command = commandOf(instruction);
    final verb = verbOf(instruction);

    // Chat is basic.
    if (command == 'msg') return _yes;
    if (command == 'chatfile') return _yes;
    if (command == 'permit') return _yes;
    if (command == 'permit-answer') {
      return ctx.known('permit', _idOf(instruction, 1)) ? _yes : const GateDecision.refuse('permit id');
    }
    if (command == 'transfer') {
      if (verb == 'transfer:cancel') {
        final id = _idOf(instruction, 2);
        // the id may also be in the data; the session checks it. Without an id there is nothing to cancel.
        return id.isEmpty || ctx.known('any', id) ? _yes : const GateDecision.refuse('transfer id');
      }
      return const GateDecision.refuse('unknown');
    }
    if (verb == 'files:inbox') return _yes;
    if (verb == 'files:resume') {
      return ctx.known('any', _idOf(instruction, 2)) ? _yes : const GateDecision.refuse('transfer id');
    }

    // File chunks: only for ids we know.
    if (command == 'file') {
      final id = _idOf(instruction, 1);
      if (ctx.known('chat', id)) return _yes;
      if (ctx.weAreBrowser && ctx.known('file', id)) return _yes;
      return const GateDecision.refuse('file id');
    }
    if (command == 'put') {
      final id = _idOf(instruction, 1);
      if (ctx.known('inbox', id)) return _yes;
      if (ctx.rights.files && ctx.known('put', id)) return _yes;
      return const GateDecision.refuse('put id');
    }

    // Files on this device.
    if (_filesCommands.contains(verb)) {
      return ctx.rights.files ? _yes : const GateDecision.refuse('files');
    }

    // We browse the other device.
    if (verb == 'files:list' || verb == 'files:closed' || verb == 'files:access') {
      return ctx.weAreBrowser ? _yes : const GateDecision.refuse('browser');
    }

    // Screen: the other device watches us.
    if (_viewCommands.contains(verb)) {
      return ctx.rights.view ? _yes : const GateDecision.refuse('view');
    }
    if (verb == 'remote:input') {
      return ctx.rights.control ? _yes : const GateDecision.refuse('control');
    }
    if (_clipCommands.contains(verb) || command == 'clipfile') {
      if (ctx.rights.clipboard || ctx.weAreViewer) return _yes;
      return const GateDecision.refuse('clipboard');
    }

    // Screen: we watch the other device.
    if (_viewerCommands.contains(verb) || lower.startsWith('remote:h264')) {
      if (ctx.weAreViewer) return _yes;
      if (verb == 'remote:mark' && ctx.rights.view) return _yes;
      return const GateDecision.refuse('viewer');
    }

    // The host tells the viewer what it may do.
    // Only tells us what the other side lets US do: it gives the other side nothing.
    if (verb == 'access:rights') return _yes;

    return const GateDecision.refuse('unknown');
  }
}
