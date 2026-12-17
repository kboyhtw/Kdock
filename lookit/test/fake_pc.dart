import 'dart:async';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'package:lookit/desk_hub.dart';
import 'package:lookit/desk_session.dart';
import 'package:lookit/pipes.dart';
import 'package:lookit/secure/dart_backend.dart';
import 'package:lookit/secure/handshake.dart';
import 'package:lookit/secure/secure_channel.dart';
import 'package:lookit/wire.dart';

/// A [Pipe] over a socket the test already holds.
class SocketPipe implements Pipe {
  SocketPipe(this.socket) {
    socket.setOption(SocketOption.tcpNoDelay, true);
  }
  final Socket socket;

  @override
  Stream<Uint8List> get incoming => socket;

  @override
  Future<void> send(Uint8List bytes) async {
    socket.add(bytes);
    await socket.flush();
  }

  @override
  Future<void> close() async {
    socket.destroy();
  }
}

/// A pretend Windows PC on 127.0.0.1 that follows the real PC's file rules.
class FakePc {
  FakePc(this.dir, {this.pcId = '1234567890'});

  /// The PC's own identity: the same key on every link, like a real installed PC.
  DartCryptoBackend backend = DartCryptoBackend();

  /// What the PC answers when the phone calls: one packet text, or null to stay silent.
  String? accessReply = 'access:ok:once';

  /// Wait this long (sending access:wait first) before answering.
  Duration accessDelay = Duration.zero;

  /// Close the link after sending the access answer when it is a no.
  final List<String> accessSeen = [];

  final Directory dir;
  String pcId;

  /// What the phone sees as the shared folder. It maps to [dir].
  static const String share = r'X:\Share';

  late ServerSocket _server;
  final List<FakeConn> conns = [];
  int get port => _server.port;
  int connections = 0;

  /// Files access allowed. When false, put/list answer with files:access.
  bool access = true;

  /// Hosting (phone -> PC puts) allowed. When false, puts are ignored.
  bool hosting = true;

  /// Delay before answering files:put with files:resume.
  Duration resumeDelay = Duration.zero;

  /// The PC answers files:put only when this is true (otherwise silent).
  bool answerPut = true;

  /// Cut the link after this many upload bytes, once per entry, in order.
  final List<int> cutAfterUpload = [];

  /// Cut the link after this many download bytes sent, once per entry.
  final List<int> cutAfterDownload = [];

  /// Cut the link the first time a listing is requested while confirming.
  bool cutOnNextList = false;

  /// Skip this many bytes in the next download (a gap), once.
  int gapAt = -1;

  /// Hide uploaded files from listings (the confirm cannot succeed).
  bool hideUploads = false;

  /// Receives (id -> bytes written so far in this link) for tests.
  final Map<String, int> receivedOffsets = {};
  final List<int> resumeAnswers = [];
  final List<String> seen = [];
  /// Full text of the permit answers the phone sent.
  final List<String> received = [];
  /// Listings the phone sent (text of each files:list / files:access).
  final List<String> listReplies = [];

  /// Packets the PC sends right behind its access:ok (no gap).
  final List<WirePacket> afterOk = [];
  final Set<String> stopped = {};

  /// Offsets the phone asked for in files:getfile, in order.
  final List<int> getOffsets = [];

  /// Runs when a download is cut by [cutAfterDownload], before the phone can redial.
  void Function()? onDownloadCut;

  /// Runs just before / right after the last chunk of a download is sent.
  void Function()? beforeLastChunk;
  void Function()? afterLastChunk;

  /// Resume offsets the phone answered to a PC-to-phone put (id -> offsets).
  final Map<String, List<int>> phoneResumes = {};

  final Map<String, _Put> _puts = {};

  Future<void> start() async {
    _server = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
    _server.listen((socket) {
      connections++;
      final conn = FakeConn(this, socket);
      conns.add(conn);
    });
  }

  Future<void> stop() async {
    for (final c in conns.toList()) {
      c.cut();
    }
    await _server.close();
  }

  /// Drops every open link, like a network failure.
  void cutAll() {
    for (final c in conns.toList()) {
      c.cut();
    }
  }

  /// The PC calls the phone: it dials in as the initiator and the phone decides (like a ring).
  Future<FakeConn> ringPhone(DeskHub hub, {String? expectId}) async {
    final listener = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
    final accepted = listener.first;
    final client = await Socket.connect(InternetAddress.loopbackIPv4, listener.port);
    final server = await accepted;
    await listener.close();
    final conn = FakeConn(this, client, initiator: true);
    conns.add(conn);
    unawaited(acceptIncoming(hub, SocketPipe(server), expectId: expectId));
    return conn;
  }

  bool get linked => conns.any((c) => !c.closed);

  File fileFor(String name) => File('${dir.path}${Platform.pathSeparator}$name');

  String _local(String path) {
    var rest = path;
    if (rest.toLowerCase().startsWith(share.toLowerCase())) rest = rest.substring(share.length);
    rest = rest.replaceAll(RegExp(r'^[\\/]+'), '').replaceAll('\\', Platform.pathSeparator);
    return rest.isEmpty ? dir.path : '${dir.path}${Platform.pathSeparator}$rest';
  }

  String _listing(String folder) {
    final d = Directory(_local(folder));
    final folders = StringBuffer();
    final files = StringBuffer();
    if (d.existsSync()) {
      final list = d.listSync().toList()..sort((a, b) => a.path.compareTo(b.path));
      for (final e in list) {
        final name = e.path.substring(e.path.lastIndexOf(Platform.pathSeparator) + 1);
        final remote = '${folder.replaceAll(RegExp(r'[\\/]+$'), '')}\\$name';
        if (e is Directory) {
          folders.write('$remote\\\t0\t0\u00f0');
        } else if (e is File) {
          if (hideUploads && name.endsWith('.hidden')) continue;
          if (name.endsWith('.partial')) continue;
          files.write('$remote\t${e.lengthSync()}\t0\u00f0');
        }
      }
    }
    return '$folders\u00f3\u00f3\u00f3\u00f3$files';
  }
}

class _Put {
  _Put(this.name, this.total, this.file);
  final String name;
  final int total;
  final File file;
  int written = 0;
}

class FakeConn {
  FakeConn(this.pc, this.socket, {this.initiator = false}) {
    channel = SecureChannel(
      pipe: SocketPipe(socket),
      backend: pc.backend,
      initiator: initiator,
      myId: pc.pcId,
      myName: 'Fake PC',
      sendTimeout: const Duration(seconds: 10),
      myKind: kindPc,
      product: '1.0.0',
    );
    channel.onPacket = _onPacket;
    channel.onClosed = (_) => closed = true;
    channel.start();
    unawaited(channel.established.then(_established, onError: (Object _) {
      cut();
    }));
  }

  final bool initiator;
  late final SecureChannel channel;
  PeerIdentity? peer;
  bool open = false;

  Future<void> _established(PeerIdentity who) async {
    peer = who;
    if (initiator) return;
    final reply = pc.accessReply;
    if (reply == null) return;
    if (pc.accessDelay > Duration.zero) {
      await send(WirePacket.text('access:wait'));
      await Future<void>.delayed(pc.accessDelay);
    }
    if (closed) return;
    await send(WirePacket.text(reply));
    if (!initiator && reply.startsWith('access:ok')) {
      for (final p in pc.afterOk) {
        unawaited(send(p));
      }
    }
    if (reply.startsWith('access:no')) {
      cut();
      return;
    }
    open = true;
  }

  void _onPacket(WirePacket packet) {
    if (packet.instruction.startsWith('access:')) {
      pc.accessSeen.add(packet.instruction);
      if (initiator && packet.instruction.startsWith('access:ok')) {
        open = true;
        for (final p in pc.afterOk) {
          unawaited(send(p));
        }
      }
      return;
    }
    _chain = _chain.then((_) => _handle(packet)).catchError((Object _) {});
  }

  final FakePc pc;
  final Socket socket;
  bool closed = false;
  Future<void> _chain = Future<void>.value();
  int uploaded = 0;
  int downloaded = 0;

  void cut() {
    if (closed) return;
    closed = true;
    unawaited(channel.close());
    socket.destroy();
  }

  /// The channel keeps the order of sealed frames itself.
  Future<void> send(WirePacket p) async {
    if (closed) return;
    try {
      await channel.send(p);
    } catch (_) {
      cut();
    }
  }

  Future<void> _handle(WirePacket packet) async {
    if (closed) return;
    final ins = packet.instruction;
    final lower = ins.toLowerCase();
    pc.seen.add(ins.split(':').take(2).join(':'));
    if (lower.startsWith('files:list') || lower.startsWith('files:access')) {
      pc.listReplies.add(packet.text);
      return;
    }
    if (lower.startsWith('permit-answer')) pc.received.add(ins);
    if (lower.startsWith('permit:')) {
      final id = ins.split(':').elementAtOrNull(1) ?? '';
      await send(WirePacket.text('permit-answer:$id:${pc.access ? 'allow' : 'deny'}'));
      return;
    }
    if (lower.startsWith('files:put:')) {
      if (!pc.hosting) return;
      if (!pc.access) {
        await send(WirePacket.text('files:access', '</Denied/>'));
        return;
      }
      final id = ins.split(':').elementAtOrNull(2) ?? '';
      final parts = packet.text.split('\t');
      if (parts.length < 3 || id.trim().isEmpty) return;
      final folder = parts[0];
      final name = parts[1];
      final total = int.tryParse(parts[2]) ?? 0;
      final dirPath = pc._local(folder);
      if (!Directory(dirPath).existsSync()) return;
      var put = pc._puts[id];
      if (put == null || put.name != name || put.total != total || pc.stopped.contains(id)) {
        pc.stopped.remove(id);
        final file = File('$dirPath${Platform.pathSeparator}$name');
        // a new id truncates (and overwrites any file with that name)
        file.writeAsBytesSync(const []);
        put = _Put(name, total, file);
        pc._puts[id] = put;
      }
      final have = put.file.existsSync() ? put.file.lengthSync() : 0;
      pc.resumeAnswers.add(have);
      if (!pc.answerPut) return;
      if (pc.resumeDelay > Duration.zero) await Future<void>.delayed(pc.resumeDelay);
      await send(WirePacket.text('files:resume:$id', '$have'));
      return;
    }
    if (ins.startsWith('Put:')) {
      final parts = ins.split(':');
      final id = parts[1];
      final put = pc._puts[id];
      if (put == null) return;
      if (!pc.hosting || pc.stopped.contains(id)) {
        if (put.file.existsSync()) put.file.deleteSync();
        pc._puts.remove(id);
        return;
      }
      final offset = int.parse(parts.last);
      final raf = put.file.openSync(mode: FileMode.append);
      try {
        raf.setPositionSync(offset);
        raf.writeFromSync(packet.data);
      } finally {
        raf.closeSync();
      }
      put.written = offset + packet.data.length;
      pc.receivedOffsets[id] = put.written;
      uploaded += packet.data.length;
      if (pc.cutAfterUpload.isNotEmpty && uploaded >= pc.cutAfterUpload.first) {
        pc.cutAfterUpload.removeAt(0);
        cut();
        return;
      }
      if (put.written >= put.total) {
        pc._puts.remove(id);
        await send(WirePacket.text('files:list', pc._listing(_parent(put.file))));
      }
      return;
    }
    if (lower.startsWith('files:getdrives')) {
      if (!pc.access) {
        await send(WirePacket.text('files:access', '</Denied/>'));
        return;
      }
      if (pc.cutOnNextList) {
        pc.cutOnNextList = false;
        cut();
        return;
      }
      await send(WirePacket.text('files:list', pc._listing(packet.text)));
      return;
    }
    if (lower.startsWith('files:getfile')) {
      final parts = packet.text.split('\t');
      final path = parts[0];
      final offset = parts.length >= 3 ? int.tryParse(parts[2]) ?? 0 : 0;
      final id = parts.length >= 4 ? parts[3] : '';
      pc.getOffsets.add(offset);
      final file = File(pc._local(path));
      if (!file.existsSync()) return;
      final length = file.lengthSync();
      if (offset >= length && length > 0) return;
      pc.stopped.remove(id);
      final name = path.substring(path.lastIndexOf('\\') + 1);
      if (length == 0) {
        await send(WirePacket.bytes('File:$id:$name:0:0', Uint8List(0)));
        return;
      }
      final raf = file.openSync();
      try {
        var at = offset;
        while (at < length && !closed && !pc.stopped.contains(id)) {
          if (pc.gapAt >= 0 && at >= pc.gapAt) {
            pc.gapAt = -1;
            at = min(length, at + 64 * 1024);
            continue;
          }
          raf.setPositionSync(at);
          final count = min(64 * 1024, length - at);
          final last = at + count >= length;
          if (last) pc.beforeLastChunk?.call();
          final bytes = raf.readSync(count);
          await send(WirePacket.bytes('File:$id:$name:$length:$at', bytes));
          if (last) pc.afterLastChunk?.call();
          at += count;
          downloaded += count;
          if (pc.cutAfterDownload.isNotEmpty && downloaded >= pc.cutAfterDownload.first) {
            pc.cutAfterDownload.removeAt(0);
            pc.onDownloadCut?.call();
            cut();
            return;
          }
          await Future<void>.delayed(Duration.zero);
        }
      } finally {
        raf.closeSync();
      }
      return;
    }
    if (lower.startsWith('files:resume:')) {
      final id = ins.split(':').elementAtOrNull(2) ?? '';
      final have = int.tryParse(packet.text.trim()) ?? 0;
      pc.phoneResumes.putIfAbsent(id, () => []).add(have);
      _resume[id]?.complete(have);
      return;
    }
    if (lower.startsWith('transfer:cancel')) {
      pc.stopped.add(packet.text.trim());
      return;
    }
    if (lower.startsWith('files:delete')) {
      final f = File(pc._local(packet.text));
      if (f.existsSync()) f.deleteSync();
      await send(WirePacket.text('files:list', pc._listing(packet.text.substring(0, max(0, packet.text.lastIndexOf('\\'))))));
      return;
    }
  }

  final Map<String, Completer<int>> _resume = {};

  /// The PC puts [data] into [folder] on the phone, like its Send file command. Sends from the
  /// offset the phone answers. [cutAt] cuts this link after that many bytes were sent.
  Future<int?> putToPhone(String id, String folder, String name, Uint8List data, {int? cutAt}) async {
    final wait = Completer<int>();
    _resume[id] = wait;
    await send(WirePacket.text('files:put:$id', '$folder\t$name\t${data.length}'));
    int from;
    try {
      from = await wait.future.timeout(const Duration(seconds: 3));
    } catch (_) {
      return null;
    }
    var at = from;
    while (at < data.length && !closed) {
      final end = min(data.length, at + 64 * 1024);
      await send(WirePacket.bytes('Put:$id:$name:${data.length}:$at', Uint8List.sublistView(data, at, end)));
      at = end;
      if (cutAt != null && at >= cutAt) {
        cut();
        return from;
      }
      await Future<void>.delayed(Duration.zero);
    }
    return from;
  }

  String _parent(File f) {
    final name = f.path.substring(f.path.lastIndexOf(Platform.pathSeparator) + 1);
    final rel = f.path.substring(pc.dir.path.length).replaceAll(Platform.pathSeparator, '\\');
    final folder = rel.substring(0, rel.length - name.length - 1);
    return '${FakePc.share}$folder';
  }
}
