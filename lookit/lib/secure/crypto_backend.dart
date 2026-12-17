import 'dart:typed_data';

/// A fresh P-256 key for one handshake. The private half never leaves the backend.
class EphemeralKey {
  const EphemeralKey(this.handle, this.publicKey);
  final int handle;

  /// 65 bytes: 0x04 || X || Y.
  final Uint8List publicKey;
}

/// An AES-256 key held by the backend.
class CipherKey {
  const CipherKey(this.handle);
  final int handle;
}

/// What the secure layer needs from the platform. Android keeps the identity key in the
/// Keystore and encrypts data in native code; tests use a pure Dart version.
abstract class CryptoBackend {
  /// The device's long-term public key (65 bytes). Created on first use.
  Future<Uint8List> identityPublic();

  /// ECDSA P-256 over SHA-256 of [message], raw 64 bytes r||s.
  Future<Uint8List> sign(Uint8List message);

  Future<bool> verify(Uint8List publicKey, Uint8List message, Uint8List signature);

  /// Random bytes from the system.
  Future<Uint8List> random(int length);

  Future<EphemeralKey> newEphemeral();

  /// ECDH x-coordinate (32 bytes). Throws when [peerPublic] is not a point on the curve.
  Future<Uint8List> agree(EphemeralKey own, Uint8List peerPublic);

  Future<CipherKey> newCipherKey(Uint8List key);

  /// AES-256-GCM, no extra data. The result is [headroom] zero bytes, then ciphertext || tag.
  Future<Uint8List> seal(CipherKey key, Uint8List nonce, Uint8List plain, {int headroom = 0});

  /// Plain bytes, or null when the tag does not match.
  Future<Uint8List?> open(CipherKey key, Uint8List nonce, Uint8List sealed);

  Future<void> releaseKey(CipherKey key);
}
