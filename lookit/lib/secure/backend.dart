import 'dart:io';

import 'android_backend.dart';
import 'crypto_backend.dart';
import 'dart_backend.dart';

/// Native crypto on a phone, pure Dart elsewhere (tests, desktop).
CryptoBackend defaultBackend() => Platform.isAndroid ? AndroidCryptoBackend() : DartCryptoBackend();
