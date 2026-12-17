import 'dart:math';
import 'dart:typed_data';

import 'package:pointycastle/export.dart';

import 'bytes.dart';
import 'crypto_backend.dart';

final ECDomainParameters _curve = ECDomainParameters('secp256r1');
final BigInt _prime = BigInt.parse('ffffffff00000001000000000000000000000000ffffffffffffffffffffffff', radix: 16);

/// Is [pub] a 65-byte uncompressed point that lies on the curve?
bool isValidPoint(Uint8List pub) {
  if (pub.length != 65 || pub[0] != 4) return false;
  try {
    final x = bigFromBytes(pub.sublist(1, 33));
    final y = bigFromBytes(pub.sublist(33, 65));
    final prime = _prime;
    if (x >= prime || y >= prime) return false;
    final a = _curve.curve.a!.toBigInteger()!;
    final b = _curve.curve.b!.toBigInteger()!;
    final left = (y * y) % prime;
    final right = (x * x * x + a * x + b) % prime;
    return left == right;
  } catch (_) {
    return false;
  }
}

ECPublicKey _publicKey(Uint8List pub) {
  if (!isValidPoint(pub)) throw const FormatException('Not a point on the curve.');
  return ECPublicKey(_curve.curve.decodePoint(pub), _curve);
}

Uint8List _encodePublic(ECPublicKey key) => key.Q!.getEncoded(false);

SecureRandom _random() {
  final random = FortunaRandom();
  final seeds = Random.secure();
  random.seed(KeyParameter(Uint8List.fromList(List.generate(32, (_) => seeds.nextInt(256)))));
  return random;
}

AsymmetricKeyPair<ECPublicKey, ECPrivateKey> _newPair() {
  final generator = ECKeyGenerator()
    ..init(ParametersWithRandom(ECKeyGeneratorParameters(_curve), _random()));
  final pair = generator.generateKeyPair();
  return AsymmetricKeyPair(pair.publicKey, pair.privateKey);
}

Uint8List _rawSignature(ECSignature sig) =>
    concat([bigToBytes(sig.r, 32), bigToBytes(sig.s, 32)]);

/// Signs with a given private scalar. Also used by the tests with the fixed vector key.
Uint8List signWithScalar(BigInt d, Uint8List message) {
  final signer = ECDSASigner(SHA256Digest(), HMac(SHA256Digest(), 64));
  signer.init(true, PrivateKeyParameter(ECPrivateKey(d, _curve)));
  final sig = signer.generateSignature(message) as ECSignature;
  var s = sig.s;
  final half = _curve.n >> 1;
  if (s > half) s = _curve.n - s;
  return _rawSignature(ECSignature(sig.r, s));
}

/// Public key (65 bytes) for a private scalar.
Uint8List publicForScalar(BigInt d) => (_curve.G * d)!.getEncoded(false);

bool verifySignature(Uint8List pub, Uint8List message, Uint8List sig) {
  if (sig.length != 64) return false;
  try {
    final r = bigFromBytes(sig.sublist(0, 32));
    final s = bigFromBytes(sig.sublist(32));
    final verifier = ECDSASigner(SHA256Digest());
    verifier.init(false, PublicKeyParameter(_publicKey(pub)));
    return verifier.verifySignature(message, ECSignature(r, s));
  } catch (_) {
    return false;
  }
}

Uint8List sha256(List<int> data) => SHA256Digest().process(Uint8List.fromList(data));

Uint8List hmacSha256(List<int> key, List<int> data) {
  final mac = HMac(SHA256Digest(), 64)..init(KeyParameter(Uint8List.fromList(key)));
  return mac.process(Uint8List.fromList(data));
}

Uint8List hkdfExtract(Uint8List salt, Uint8List ikm) => hmacSha256(salt, ikm);

Uint8List hkdfExpand(Uint8List prk, Uint8List info, int length) {
  final out = BytesBuilder();
  var previous = Uint8List(0);
  var counter = 1;
  while (out.length < length) {
    previous = hmacSha256(prk, concat([previous, info, Uint8List.fromList([counter])]));
    out.add(previous);
    counter++;
  }
  return Uint8List.fromList(out.toBytes().sublist(0, length));
}

class _Ephemeral {
  _Ephemeral(this.privateKey);
  final ECPrivateKey privateKey;
}

/// Pure Dart crypto. Used by `flutter test`, and as the fallback when native code is missing.
class DartCryptoBackend implements CryptoBackend {
  DartCryptoBackend({BigInt? identityScalar}) : _identity = identityScalar;

  BigInt? _identity;
  final Map<int, _Ephemeral> _ephemerals = {};
  final Map<int, Uint8List> _keys = {};
  int _nextHandle = 1;

  BigInt get _scalar => _identity ??= _newPair().privateKey.d!;

  @override
  Future<Uint8List> identityPublic() async => publicForScalar(_scalar);

  @override
  Future<Uint8List> sign(Uint8List message) async => signWithScalar(_scalar, message);

  @override
  Future<bool> verify(Uint8List publicKey, Uint8List message, Uint8List signature) async =>
      verifySignature(publicKey, message, signature);

  @override
  Future<Uint8List> random(int length) async => _random().nextBytes(length);

  @override
  Future<EphemeralKey> newEphemeral() async {
    final pair = _newPair();
    final handle = _nextHandle++;
    _ephemerals[handle] = _Ephemeral(pair.privateKey);
    return EphemeralKey(handle, _encodePublic(pair.publicKey));
  }

  /// Tests only: an ephemeral key from a fixed private scalar.
  EphemeralKey ephemeralFromScalar(BigInt d) {
    final handle = _nextHandle++;
    _ephemerals[handle] = _Ephemeral(ECPrivateKey(d, _curve));
    return EphemeralKey(handle, publicForScalar(d));
  }

  @override
  Future<Uint8List> agree(EphemeralKey own, Uint8List peerPublic) async {
    final mine = _ephemerals[own.handle];
    if (mine == null) throw StateError('Unknown key.');
    final peer = _publicKey(peerPublic);
    final agreement = ECDHBasicAgreement()..init(mine.privateKey);
    return bigToBytes(agreement.calculateAgreement(peer), 32);
  }

  @override
  Future<CipherKey> newCipherKey(Uint8List key) async {
    final handle = _nextHandle++;
    _keys[handle] = Uint8List.fromList(key);
    return CipherKey(handle);
  }

  GCMBlockCipher _cipher(bool encrypt, CipherKey key, Uint8List nonce) {
    final raw = _keys[key.handle];
    if (raw == null) throw StateError('Unknown key.');
    return GCMBlockCipher(AESEngine())
      ..init(encrypt, AEADParameters(KeyParameter(raw), 128, nonce, Uint8List(0)));
  }

  @override
  Future<Uint8List> seal(CipherKey key, Uint8List nonce, Uint8List plain, {int headroom = 0}) async {
    final sealed = _cipher(true, key, nonce).process(plain);
    if (headroom == 0) return sealed;
    final out = Uint8List(headroom + sealed.length);
    out.setRange(headroom, out.length, sealed);
    return out;
  }

  @override
  Future<Uint8List?> open(CipherKey key, Uint8List nonce, Uint8List sealed) async {
    if (sealed.length < 16) return null;
    try {
      return _cipher(false, key, nonce).process(sealed);
    } catch (_) {
      return null;
    }
  }

  @override
  Future<void> releaseKey(CipherKey key) async {
    _keys.remove(key.handle);
  }
}
