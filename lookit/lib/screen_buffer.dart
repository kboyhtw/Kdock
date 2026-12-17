import 'dart:isolate';
import 'dart:typed_data';

import 'package:image/image.dart' as im;

/// JPEG keyframes, tile regions, and deltas from the Windows screen share.
/// Coordinates are the encoded picture. [screenW] and [screenH] are the real
/// desktop size used for pointer mapping.
class ScreenBuffer {
  Uint8List? pixels;
  int width = 0;
  int height = 0;
  int screenW = 0;
  int screenH = 0;
  int cursorX = 0;
  int cursorY = 0;
  bool cursorVisible = false;
  Uint8List? cursorPng;
  int revision = 0;

  Future<void> _queue = Future<void>.value();

  void enqueue(Future<void> Function() job) {
    _queue = _queue.then((_) => job()).catchError((Object _) {});
  }

  Future<bool> applyKeyframe(Uint8List wrapped, int remoteW, int remoteH) async {
    final decoded = await _decodeWrapped(wrapped);
    if (decoded == null) return false;
    if (_tooSmall(decoded.width, decoded.height)) return false;
    pixels = decoded.rgba;
    width = decoded.width;
    height = decoded.height;
    if (remoteW > 1) screenW = remoteW;
    if (remoteH > 1) screenH = remoteH;
    revision++;
    return true;
  }

  Future<bool> applyRawJpeg(Uint8List jpeg, int remoteW, int remoteH) async {
    final decoded = await Isolate.run(() => _decodeJpeg(jpeg, 0, 0));
    if (decoded == null || _tooSmall(decoded.width, decoded.height)) return false;
    pixels = decoded.rgba;
    width = decoded.width;
    height = decoded.height;
    if (remoteW > 1) screenW = remoteW;
    if (remoteH > 1) screenH = remoteH;
    revision++;
    return true;
  }

  Future<bool> applyRegion(Uint8List wrapped, int x, int y, int regionW, int regionH) async {
    if (pixels == null || width < 2 || height < 2) return false;
    final decoded = await _decodeWrapped(wrapped);
    if (decoded == null) return false;
    if (x < 0 || y < 0 || x >= width || y >= height) return false;
    _blit(pixels!, width, height, x, y, decoded.rgba, decoded.width, decoded.height, regionW, regionH);
    revision++;
    return true;
  }

  Future<bool> applyDelta(Uint8List delta) async {
    if (pixels == null || delta.length < 10) return false;
    final view = ByteData.sublistView(delta);
    final imageW = view.getInt32(0, Endian.little);
    final imageH = view.getInt32(4, Endian.little);
    final count = view.getUint16(8, Endian.little);
    if (imageW != width || imageH != height || count > 8000) return false;
    var cursor = 10;
    final canvas = pixels!;
    for (var i = 0; i < count; i++) {
      if (cursor + 9 > delta.length) return false;
      final x = view.getUint16(cursor, Endian.little);
      final y = view.getUint16(cursor + 2, Endian.little);
      final tw = view.getUint16(cursor + 4, Endian.little);
      final th = view.getUint16(cursor + 6, Endian.little);
      final kind = delta[cursor + 8];
      cursor += 9;
      if (tw < 1 || th < 1 || x + tw > width || y + th > height) return false;
      if (kind == 0) {
        if (cursor + 3 > delta.length) return false;
        final b = delta[cursor];
        final g = delta[cursor + 1];
        final r = delta[cursor + 2];
        cursor += 3;
        _fill(canvas, width, x, y, tw, th, r, g, b);
      } else {
        if (cursor + 4 > delta.length) return false;
        final length = view.getInt32(cursor, Endian.little);
        cursor += 4;
        if (length < 1 || length > 2000000 || cursor + length > delta.length) return false;
        final jpeg = Uint8List.sublistView(delta, cursor, cursor + length);
        cursor += length;
        final decoded = await _decodeWrapped(jpeg);
        if (decoded == null) return false;
        _blit(canvas, width, height, x, y, decoded.rgba, decoded.width, decoded.height, tw, th);
      }
    }
    revision++;
    return true;
  }

  void setCursor(int x, int y, bool visible, Uint8List? png) {
    cursorX = x;
    cursorY = y;
    cursorVisible = visible;
    if (png != null && png.isNotEmpty) cursorPng = png;
    revision++;
  }

  bool _tooSmall(int nextW, int nextH) => nextW < 64 || nextH < 64;

  void clear() {
    pixels = null;
    width = 0;
    height = 0;
    revision++;
  }
}

class _Decoded {
  _Decoded(this.width, this.height, this.rgba);
  final int width;
  final int height;
  final Uint8List rgba;
}

Future<_Decoded?> _decodeWrapped(Uint8List wrapped) {
  var offset = 0;
  var cropW = 0;
  var cropH = 0;
  if (wrapped.length > 10 && wrapped[8] == 0xFF && wrapped[9] == 0xD8) {
    final view = ByteData.sublistView(wrapped);
    final w = view.getInt32(0, Endian.little);
    final h = view.getInt32(4, Endian.little);
    if (w >= 2 && w <= 7680 && h >= 2 && h <= 4320) {
      offset = 8;
      cropW = w;
      cropH = h;
    }
  }
  final jpeg = Uint8List.sublistView(wrapped, offset);
  return Isolate.run(() => _decodeJpeg(jpeg, cropW, cropH));
}

_Decoded? _decodeJpeg(Uint8List jpeg, int cropW, int cropH) {
  final picture = im.decodeJpg(jpeg);
  if (picture == null || picture.width < 2 || picture.height < 2) return null;
  im.Image frame = picture;
  if (cropW >= 2 &&
      cropH >= 2 &&
      cropW <= picture.width &&
      cropH <= picture.height &&
      (cropW != picture.width || cropH != picture.height)) {
    frame = im.copyCrop(picture, x: 0, y: 0, width: cropW, height: cropH);
  }
  return _Decoded(frame.width, frame.height, frame.getBytes(order: im.ChannelOrder.rgba));
}

void _fill(Uint8List rgba, int width, int x, int y, int tw, int th, int r, int g, int b) {
  for (var row = 0; row < th; row++) {
    var offset = ((y + row) * width + x) * 4;
    for (var col = 0; col < tw; col++) {
      rgba[offset++] = r;
      rgba[offset++] = g;
      rgba[offset++] = b;
      rgba[offset++] = 255;
    }
  }
}

void _blit(
  Uint8List dest,
  int destW,
  int destH,
  int x,
  int y,
  Uint8List src,
  int srcW,
  int srcH,
  int limitW,
  int limitH,
) {
  final copyW = _min(srcW, limitW, destW - x);
  final copyH = _min(srcH, limitH, destH - y);
  if (copyW < 1 || copyH < 1) return;
  for (var row = 0; row < copyH; row++) {
    final from = row * srcW * 4;
    final to = ((y + row) * destW + x) * 4;
    dest.setRange(to, to + copyW * 4, src, from);
  }
}

int _min(int a, int b, int c) {
  var v = a;
  if (b < v) v = b;
  if (c < v) v = c;
  return v;
}
