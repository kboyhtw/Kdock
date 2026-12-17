import 'dart:io';

import 'package:flutter/services.dart';

/// The alert for "someone wants to connect" while the app is in the background.
class Notify {
  static const MethodChannel _channel = MethodChannel('lookit/notify');

  static Future<void> question(String title) async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod<void>('question', {'title': title});
    } catch (_) {}
  }

  static Future<void> clear() async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod<void>('clear');
    } catch (_) {}
  }

  /// Asks Android for the notification permission (only once, and only on Android 13 and up).
  static Future<void> askPermission() async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod<void>('ask');
    } catch (_) {}
  }
}
