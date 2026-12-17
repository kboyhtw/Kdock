import 'dart:math';
import 'dart:typed_data';

/// Cuts a byte stream into frames: int32 little-endian length, then the payload.
///
/// Bytes are copied once on arrival. Consumed regions are never overwritten, so the payload
/// views it returns stay valid for as long as the caller holds them.
class FrameSplitter {
  FrameSplitter({this.limit = 20 * 1024 * 1024 + 16});

  /// Largest payload accepted. The secure link lowers it until the handshake is done.
  int limit;

  Uint8List _buf = Uint8List(0);
  int _start = 0;
  int _end = 0;

  int get buffered => _end - _start;

  void add(Uint8List chunk) {
    if (chunk.isEmpty) return;
    _reserve(chunk.length);
    _buf.setRange(_end, _end + chunk.length, chunk);
    _end += chunk.length;
  }

  void _reserve(int extra) {
    if (_buf.length - _end >= extra) return;
    final used = _end - _start;
    var want = used + extra;
    if (used >= 4) {
      final length = ByteData.sublistView(_buf, _start, _start + 4).getInt32(0, Endian.little);
      if (length > 0 && length <= limit) want = max(want, 4 + length);
    }
    // grow with slack: copying the whole backlog for every small read froze the phone on big files.
    // Always a new buffer: payload views already handed out keep pointing at the old one.
    final next = Uint8List(max(want, max(16 * 1024, used * 2 + extra)));
    next.setRange(0, used, _buf, _start);
    _buf = next;
    _start = 0;
    _end = used;
  }

  /// The next whole payload, or null when more bytes are needed. Throws on a bad length.
  Uint8List? take() {
    if (_end - _start < 4) return null;
    final length = ByteData.sublistView(_buf, _start, _start + 4).getInt32(0, Endian.little);
    if (length <= 0 || length > limit) {
      clear();
      throw const FormatException('Invalid Lookit packet length.');
    }
    if (_end - _start < 4 + length) {
      // ask for the room now, so a big frame is assembled in one buffer
      if (_buf.length - _start < 4 + length) _reserve(0);
      if (_buf.length - _start < 4 + length) {
        final next = Uint8List(4 + length);
        next.setRange(0, _end - _start, _buf, _start);
        _end -= _start;
        _start = 0;
        _buf = next;
      }
      return null;
    }
    final payload = Uint8List.sublistView(_buf, _start + 4, _start + 4 + length);
    _start += 4 + length;
    return payload;
  }

  void clear() {
    _buf = Uint8List(0);
    _start = 0;
    _end = 0;
  }
}
