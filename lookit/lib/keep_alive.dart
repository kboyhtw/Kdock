import 'dart:io';

import 'package:flutter/services.dart';

/// Keeps the Android process in the foreground while a desk link or a copy is
/// open, so switching to another app does not end it. One notification covers
/// every open link; while files are moving it shows the copy and holds the
/// CPU and Wi-Fi awake.
class KeepAlive {
  static const MethodChannel _channel = MethodChannel('lookit/keep');

  static void listen({required void Function(String id) onCancel, void Function()? onTimeout}) {
    _channel.setMethodCallHandler((call) async {
      if (call.method == 'cancelled' && call.arguments is String) {
        onCancel(call.arguments as String);
      } else if (call.method == 'timeout') {
        onTimeout?.call();
      }
    });
  }

  static Future<void> show({
    required String text,
    bool busy = false,
    String? name,
    double? progress,
    String? id,
  }) async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod<void>('show', {
        'title': 'Lookit',
        'text': text,
        'busy': busy,
        'name': name,
        'progress': progress,
        'id': id,
      });
    } catch (_) {}
  }

  static Future<void> stop() async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod<void>('stop');
    } catch (_) {}
  }

  /// Back to the home screen without closing the app (Android).
  static Future<void> moveToBack() async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod<void>('moveToBack');
    } catch (_) {}
  }
}
