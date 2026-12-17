import 'package:flutter/foundation.dart';

/// A short in-memory log of link events, shown in Menu > Connection log so a
/// problem on a phone can be read without a cable. Holds no file contents or keys.
class Diag extends ChangeNotifier {
  Diag._();
  static final Diag instance = Diag._();
  static const int _max = 300;
  final List<String> lines = [];

  static void log(String text) {
    final now = DateTime.now();
    String two(int v) => v.toString().padLeft(2, '0');
    final stamp = '${two(now.hour)}:${two(now.minute)}:${two(now.second)}.${now.millisecond.toString().padLeft(3, '0')}';
    final d = instance;
    d.lines.add('$stamp $text');
    if (d.lines.length > _max) d.lines.removeRange(0, d.lines.length - _max);
    if (kDebugMode) debugPrint('DIAG $text');
    d.notifyListeners();
  }

  /// The first few frames of the current stack: who asked for a close.
  static String caller() {
    final frames = StackTrace.current.toString().split('\n').where((l) => l.trim().isNotEmpty).skip(2).take(5);
    return frames.map((l) => l.replaceAll(RegExp(r'\s+'), ' ').trim()).join(' <- ');
  }

  static String short(String instruction) => instruction.length > 70 ? instruction.substring(0, 70) : instruction;
}

/// File data pieces: too many to log one by one.
bool diagIsChunk(String instruction) =>
    instruction.startsWith('File:') || instruction.startsWith('Put:') || instruction.startsWith('ClipFile:');
