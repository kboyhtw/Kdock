import 'dart:io';

import 'package:flutter/services.dart';

/// Asks Android to use the whole display, and hides the status bar during a full-screen picture.
class WindowChrome {
  static const MethodChannel _channel = MethodChannel('lookit/window');

  static Future<void> fill() async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod<void>('fill');
    } catch (_) {}
  }

  static Future<void> immersive(bool on) async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod<void>('immersive', on);
    } catch (_) {}
  }
}
