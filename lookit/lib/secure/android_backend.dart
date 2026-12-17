
import 'package:flutter/services.dart';

import 'crypto_backend.dart';

/// Crypto on the phone. The identity key stays in the Android Keystore and the data
/// encryption runs in native code (javax.crypto, hardware AES). The calls are handled in
/// order on a background thread, never on the main thread.
class AndroidCryptoBackend implements CryptoBackend {
  AndroidCryptoBackend([MethodChannel? channel]) : _channel = channel ?? const MethodChannel('lookit/crypto');

  final MethodChannel _channel;
  Uint8List? _identity;

  Future<T> _call<T>(String method, Map<String, Object?> args) async {
    final value = await _channel.invokeMethod<T>(method, args);
    if (value == null) throw StateError('No answer from native crypto.');
    return value;
  }

  @override
  Future<Uint8List> identityPublic() async =>
      _identity ??= await _call<Uint8List>('identity', const {});

  @override
  Future<Uint8List> sign(Uint8List message) => _call<Uint8List>('sign', {'m': message});

  @override
  Future<bool> verify(Uint8List publicKey, Uint8List message, Uint8List signature) =>
      _call<bool>('verify', {'pub': publicKey, 'm': message, 'sig': signature});

  @override
  Future<Uint8List> random(int length) => _call<Uint8List>('random', {'n': length});

  @override
  Future<EphemeralKey> newEphemeral() async {
    final map = await _call<Map<Object?, Object?>>('ephemeral', const {});
    return EphemeralKey(map['h']! as int, map['pub']! as Uint8List);
  }

  @override
  Future<Uint8List> agree(EphemeralKey own, Uint8List peerPublic) =>
      _call<Uint8List>('agree', {'h': own.handle, 'pub': peerPublic});

  @override
  Future<CipherKey> newCipherKey(Uint8List key) async => CipherKey(await _call<int>('key', {'k': key}));

  @override
  Future<Uint8List> seal(CipherKey key, Uint8List nonce, Uint8List plain, {int headroom = 0}) =>
      _call<Uint8List>('seal', {'h': key.handle, 'n': nonce, 'd': plain, 'head': headroom});

  @override
  Future<Uint8List?> open(CipherKey key, Uint8List nonce, Uint8List sealed) async {
    try {
      return await _channel.invokeMethod<Uint8List>('open', {'h': key.handle, 'n': nonce, 'd': sealed});
    } on PlatformException {
      return null;
    }
  }

  @override
  Future<void> releaseKey(CipherKey key) async {
    try {
      await _channel.invokeMethod<void>('release', {'h': key.handle});
    } on PlatformException {
      // already gone
    }
  }
}
