import 'dart:async';
import 'dart:io';
import 'dart:typed_data';

/// Where a link goes: a WebSocket through the server, or a plain TCP address.
class PipeTarget {
  const PipeTarget.ws(Uri this.uri)
      : host = null,
        port = 0;
  const PipeTarget.tcp(String this.host, this.port) : uri = null;

  final Uri? uri;
  final String? host;
  final int port;
}

typedef PipeFactory = Pipe Function(PipeTarget target);

Pipe defaultPipe(PipeTarget target) {
  if (target.uri != null) return WsPipe(target.uri!);
  return TcpPipe(target.host!, target.port);
}

abstract class Pipe {
  /// Single subscription. Bytes that arrive before the first listener wait.
  Stream<Uint8List> get incoming;

  /// Completes when the bytes were handed to the socket. Throws when the link is gone.
  Future<void> send(Uint8List bytes);
  Future<void> close();
}

class WsPipe implements Pipe {
  WsPipe(Uri uri) {
    _socket = WebSocket.connect(uri.toString()).then((socket) {
      socket.pingInterval = const Duration(seconds: 15);
      socket.listen((event) {
        final bytes = event is Uint8List
            ? event
            : event is List<int>
                ? Uint8List.fromList(event)
                : Uint8List(0);
        if (bytes.isEmpty || _incoming.isClosed) return;
        _incoming.add(bytes);
      }, onDone: _end, onError: (Object ex) {
        if (!_incoming.isClosed) _incoming.addError(ex);
        _end();
      }, cancelOnError: true);
      return socket;
    });
    unawaited(_socket.then<void>((_) {}, onError: (Object ex) {
      if (!_incoming.isClosed) _incoming.addError(ex);
      _end();
    }));
  }

  late final Future<WebSocket> _socket;
  final StreamController<Uint8List> _incoming = StreamController<Uint8List>();

  void _end() {
    if (!_incoming.isClosed) unawaited(_incoming.close());
  }

  @override
  Stream<Uint8List> get incoming => _incoming.stream;

  @override
  Future<void> send(Uint8List bytes) async {
    final socket = await _socket;
    // addStream waits until the bytes left, so a slow link slows the sender.
    await socket.addStream(Stream<Uint8List>.value(bytes));
  }

  @override
  Future<void> close() async {
    _end();
    try {
      final socket = await _socket.timeout(const Duration(seconds: 3));
      await socket.close().timeout(const Duration(seconds: 3));
    } catch (_) {}
  }
}

class TcpPipe implements Pipe {
  TcpPipe(this.host, this.port);

  final String host;
  final int port;
  Socket? _socket;
  Future<void>? _connecting;
  bool _closed = false;
  final StreamController<Uint8List> _incoming = StreamController<Uint8List>();

  @override
  Stream<Uint8List> get incoming => _incoming.stream;

  Future<void> _ensure() {
    return _connecting ??= _connect();
  }

  Future<void> _connect() async {
    final socket = await Socket.connect(host, port, timeout: const Duration(seconds: 8));
    if (_closed) {
      socket.destroy();
      throw StateError('Closed.');
    }
    socket.setOption(SocketOption.tcpNoDelay, true);
    _tuneKeepAlive(socket);
    _socket = socket;
    socket.listen((event) {
      if (!_incoming.isClosed) _incoming.add(Uint8List.fromList(event));
    }, onDone: () {
      if (!_incoming.isClosed) unawaited(_incoming.close());
    }, onError: (Object ex) {
      if (!_incoming.isClosed) _incoming.addError(ex);
      if (!_incoming.isClosed) unawaited(_incoming.close());
    }, cancelOnError: true);
  }

  /// Keepalive so a dead Wi-Fi link is noticed in about a minute.
  /// Raw option numbers are Linux/Android values; any failure is ignored.
  void _tuneKeepAlive(Socket socket) {
    if (!Platform.isAndroid) return;
    try {
      // SOL_SOCKET=1, SO_KEEPALIVE=9
      socket.setRawOption(RawSocketOption.fromBool(1, 9, true));
      // IPPROTO_TCP=6, TCP_KEEPIDLE=4, TCP_KEEPINTVL=5, TCP_KEEPCNT=6
      socket.setRawOption(RawSocketOption.fromInt(6, 4, 20));
      socket.setRawOption(RawSocketOption.fromInt(6, 5, 10));
      socket.setRawOption(RawSocketOption.fromInt(6, 6, 3));
      // TCP_USER_TIMEOUT=18, milliseconds
      socket.setRawOption(RawSocketOption.fromInt(6, 18, 45000));
    } catch (_) {}
  }

  @override
  Future<void> send(Uint8List bytes) async {
    await _ensure();
    final socket = _socket;
    if (socket == null || _closed) throw StateError('Not connected.');
    socket.add(bytes);
    await socket.flush();
  }

  @override
  Future<void> close() async {
    _closed = true;
    final socket = _socket;
    if (socket != null) {
      socket.destroy();
    }
    if (!_incoming.isClosed) await _incoming.close();
  }
}
