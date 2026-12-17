import 'dart:io';

import 'package:flutter/services.dart';

/// Windows sends motion as a private H.264 packet when the picture is 1280px
/// wide or less. Android MediaCodec turns one packet into a JPEG.
class H264Frames {
  static const MethodChannel _channel = MethodChannel('lookit/h264');

  static Future<Uint8List?> decode(Uint8List packet) async {
    if (!Platform.isAndroid) return null;
    try {
      final result = await _channel.invokeMethod<Uint8List>('decode', packet);
      if (result == null || result.isEmpty) return null;
      return result;
    } catch (_) {
      return null;
    }
  }
}
