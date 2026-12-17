import 'dart:convert';
import 'dart:typed_data';

import 'secure/frames.dart';

/// Same framing as Kdock.Wire.WireFrameCodec: little-endian length, then
/// type, instruction length, data length, instruction bytes, data bytes.
class WirePacket {
  WirePacket(this.type, this.instruction, this.data);

  final int type;
  final String instruction;
  final Uint8List data;

  static const int binary = 0;
  static const int string = 1;
  static const int image = 2;

  factory WirePacket.text(String instruction, [String data = '']) {
    return WirePacket(string, instruction, Uint8List.fromList(utf8.encode(data)));
  }

  factory WirePacket.bytes(String instruction, Uint8List data) {
    return WirePacket(binary, instruction, data);
  }

  String get text => utf8.decode(data, allowMalformed: true);
}

class WireCodec {
  static const int maximumPayload = 20 * 1024 * 1024;

  static Uint8List encode(WirePacket packet) {
    final instruction = Uint8List.fromList(utf8.encode(packet.instruction));
    final data = packet.data;
    final payloadLength = 1 + 4 + 4 + instruction.length + data.length;
    final frame = Uint8List(4 + payloadLength);
    final view = ByteData.sublistView(frame);
    view.setInt32(0, payloadLength, Endian.little);
    frame[4] = packet.type & 0xff;
    view.setInt32(5, instruction.length, Endian.little);
    view.setInt32(9, data.length, Endian.little);
    frame.setRange(13, 13 + instruction.length, instruction);
    frame.setRange(13 + instruction.length, frame.length, data);
    return frame;
  }
}

extension WirePayload on WireCodec {
  /// The packet without its length prefix: what a sealed frame carries.
  static Uint8List encodePayload(WirePacket packet, {int headroom = 0}) {
    final instruction = Uint8List.fromList(utf8.encode(packet.instruction));
    final data = packet.data;
    final payloadLength = 1 + 4 + 4 + instruction.length + data.length;
    final out = Uint8List(headroom + payloadLength);
    final view = ByteData.sublistView(out);
    out[headroom] = packet.type & 0xff;
    view.setInt32(headroom + 1, instruction.length, Endian.little);
    view.setInt32(headroom + 5, data.length, Endian.little);
    out.setRange(headroom + 9, headroom + 9 + instruction.length, instruction);
    out.setRange(headroom + 9 + instruction.length, out.length, data);
    return out;
  }

  /// Reads one packet from a payload. Throws [FormatException] when it is malformed.
  static WirePacket decodePayload(Uint8List payload) {
    final length = payload.length;
    if (length < 9) throw const FormatException('Invalid Lookit packet.');
    final view = ByteData.sublistView(payload);
    final type = payload[0];
    final instructionLength = view.getInt32(1, Endian.little);
    final dataLength = view.getInt32(5, Endian.little);
    if (instructionLength < 0 ||
        dataLength < 0 ||
        instructionLength > length - 9 ||
        dataLength != length - 9 - instructionLength) {
      throw const FormatException('Invalid Lookit packet.');
    }
    final instruction = utf8.decode(
      Uint8List.sublistView(payload, 9, 9 + instructionLength),
      allowMalformed: true,
    );
    final data = Uint8List.fromList(Uint8List.sublistView(payload, 9 + instructionLength));
    return WirePacket(type, instruction, data);
  }
}

/// Reassembles TCP or WebSocket chunks into packets (plain, unsealed frames).
class FrameBuffer {
  final FrameSplitter _splitter = FrameSplitter();

  List<WirePacket> add(Uint8List chunk) {
    _splitter.add(chunk);
    final packets = <WirePacket>[];
    Uint8List? payload;
    while ((payload = _splitter.take()) != null) {
      packets.add(WirePayload.decodePayload(payload!));
    }
    return packets;
  }

  void clear() => _splitter.clear();
}

class RemoteFile {
  RemoteFile({
    required this.path,
    required this.name,
    required this.isFolder,
    required this.size,
    this.modified,
  });

  final String path;
  final String name;
  final bool isFolder;
  final int size;
  final DateTime? modified;

  String get sizeText {
    if (isFolder || size < 0) return '';
    if (size < 1024) return '$size B';
    if (size < 1024 * 1024) return '${(size / 1024).toStringAsFixed(1)} KB';
    if (size < 1024 * 1024 * 1024) return '${(size / 1024 / 1024).toStringAsFixed(1)} MB';
    return '${(size / 1024 / 1024 / 1024).toStringAsFixed(1)} GB';
  }
}

/// Windows listing: folders, four section separators (U+00F3), then files.
/// Entries are separated by U+00F0 and look like `path\tsize\tticks`.
List<RemoteFile> parseListing(String raw) {
  const section = 243;
  const entrySep = 240;
  final sections = raw.split(String.fromCharCode(section));
  final result = <RemoteFile>[];
  for (var s = 0; s < sections.length; s++) {
    final entries = sections[s].split(String.fromCharCode(entrySep));
    final folder = s < 4;
    for (var i = 0; i < entries.length - 1; i++) {
      final value = entries[i];
      if (value.trim().isEmpty) continue;
      result.add(_parseEntry(value, folder));
    }
  }
  result.sort((a, b) {
    if (a.isFolder != b.isFolder) return a.isFolder ? -1 : 1;
    return a.name.toLowerCase().compareTo(b.name.toLowerCase());
  });
  return result;
}

RemoteFile _parseEntry(String value, bool folder) {
  var path = value;
  var size = folder ? 0 : -1;
  DateTime? modified;
  final tab = path.indexOf('\t');
  if (tab >= 0) {
    final meta = path.substring(tab + 1).split('\t');
    path = path.substring(0, tab);
    if (meta.isNotEmpty) size = int.tryParse(meta[0]) ?? size;
    if (meta.length > 1) {
      final ticks = int.tryParse(meta[1]) ?? 0;
      if (ticks > 0) {
        // .NET DateTime ticks: 100ns since year 1.
        final unixUs = (ticks - 621355968000000000) ~/ 10;
        modified = DateTime.fromMicrosecondsSinceEpoch(unixUs, isUtc: true).toLocal();
      }
    }
  }
  final trimmed = path.replaceAll(RegExp(r'[\\/]+$'), '');
  final slash = trimmed.lastIndexOf(RegExp(r'[\\/]'));
  final name = slash >= 0 ? trimmed.substring(slash + 1) : trimmed;
  return RemoteFile(path: path, name: name.isEmpty ? path : name, isFolder: folder, size: size, modified: modified);
}

String parentFolder(String path) {
  if (path.trim().isEmpty) return '';
  final trimmed = path.replaceAll(RegExp(r'[\\/]+$'), '');
  final slash = trimmed.lastIndexOf(RegExp(r'[\\/]'));
  if (slash < 0) return '';
  var parent = trimmed.substring(0, slash);
  if (parent.endsWith(':')) parent = '$parent\\';
  return parent;
}

/// `File:id:name:length:offset` — the name may contain colons.
class FileChunk {
  FileChunk(this.kind, this.id, this.name, this.length, this.offset);

  final String kind;
  final String id;
  final String name;
  final int length;
  final int offset;
}

/// The PC sends chat attachments as `File:id:name:length` with no offset.
/// Such a chunk has offset -1 and means "the next bytes in order".
FileChunk? parseFileChunk(String instruction) {
  final parts = instruction.split(':');
  if (parts.length < 4) return null;
  final length = int.tryParse(parts[parts.length - 2]);
  final offset = int.tryParse(parts[parts.length - 1]);
  if (parts.length >= 5 && length != null && offset != null) {
    return FileChunk(
      parts[0],
      parts[1],
      parts.sublist(2, parts.length - 2).join(':'),
      length,
      offset,
    );
  }
  final only = int.tryParse(parts.last);
  if (only == null) return null;
  return FileChunk(parts[0], parts[1], parts.sublist(2, parts.length - 1).join(':'), only, -1);
}
