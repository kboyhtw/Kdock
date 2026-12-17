import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:image/image.dart' as im;
import 'package:lookit/screen_buffer.dart';
import 'package:lookit/wire.dart';

void main() {
  test('packet round trip survives a split chunk', () {
    final packet = WirePacket.text('MSG:Android', 'hello there');
    final frame = WireCodec.encode(packet);
    final buffer = FrameBuffer();
    expect(buffer.add(Uint8List.sublistView(frame, 0, 7)), isEmpty);
    final rest = buffer.add(Uint8List.sublistView(frame, 7));
    expect(rest, hasLength(1));
    expect(rest.single.instruction, 'MSG:Android');
    expect(rest.single.text, 'hello there');
    expect(rest.single.type, WirePacket.string);
  });

  test('listing parser keeps folders ahead of files', () {
    const section = 243;
    const sep = 240;
    final raw = 'C:\\${String.fromCharCode(sep)}'
        '${String.fromCharCode(section) * 4}'
        'C:\\notes.txt\t12\t0${String.fromCharCode(sep)}';
    final files = parseListing(raw);
    expect(files, hasLength(2));
    expect(files.first.isFolder, isTrue);
    expect(files.first.name, 'C:');
    expect(files.last.name, 'notes.txt');
    expect(files.last.size, 12);
    expect(parentFolder(r'C:\Windows\System32'), r'C:\Windows');
    expect(parentFolder(r'C:\'), '');
  });

  test('file chunk keeps a name that contains colons', () {
    final chunk = parseFileChunk('File:abc:my:name.txt:40:16');
    expect(chunk, isNotNull);
    expect(chunk!.id, 'abc');
    expect(chunk.name, 'my:name.txt');
    expect(chunk.length, 40);
    expect(chunk.offset, 16);
  });

  test('jpeg keyframe crops padding and a delta fills a tile', () async {
    final picture = im.Image(width: 32, height: 32);
    im.fill(picture, color: im.ColorRgb8(200, 10, 10));
    final jpeg = Uint8List.fromList(im.encodeJpg(picture));
    final wrapped = Uint8List(8 + jpeg.length);
    final view = ByteData.sublistView(wrapped);
    view.setInt32(0, 20, Endian.little);
    view.setInt32(4, 16, Endian.little);
    wrapped.setRange(8, wrapped.length, jpeg);

    final buffer = ScreenBuffer();
    expect(await buffer.applyKeyframe(wrapped, 1920, 1080), isTrue);
    expect(buffer.width, 20);
    expect(buffer.height, 16);
    expect(buffer.screenW, 1920);
    expect(buffer.pixels![0], greaterThan(150));
    expect(buffer.pixels![2], lessThan(80));

    final delta = BytesBuilder();
    void u16(int value) {
      final bytes = Uint8List(2);
      ByteData.sublistView(bytes).setUint16(0, value, Endian.little);
      delta.add(bytes);
    }

    void u32(int value) {
      final bytes = Uint8List(4);
      ByteData.sublistView(bytes).setInt32(0, value, Endian.little);
      delta.add(bytes);
    }

    u32(20);
    u32(16);
    u16(1);
    u16(2);
    u16(3);
    u16(4);
    u16(5);
    delta.addByte(0);
    delta.add([9, 8, 7]);
    expect(await buffer.applyDelta(delta.toBytes()), isTrue);
    final pixel = (3 * 20 + 2) * 4;
    expect(buffer.pixels![pixel], 7);
    expect(buffer.pixels![pixel + 1], 8);
    expect(buffer.pixels![pixel + 2], 9);
  });
}
