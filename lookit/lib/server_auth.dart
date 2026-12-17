import 'dart:convert';
import 'dart:typed_data';

import 'secure/bytes.dart';
import 'secure/crypto_backend.dart';
import 'secure/dart_backend.dart' show sha256;

const int serverAuthVersion = 3;
const String serverSignatureLabel = 'lookit-server-v3';

/// Lower case, no port. "[::1]:80" becomes "[::1]".
String normalizeHost(String host) {
  final h = host.trim().toLowerCase();
  if (h.startsWith('[')) {
    final close = h.indexOf(']');
    return close > 0 ? h.substring(0, close + 1) : h;
  }
  final colon = h.indexOf(':');
  return colon >= 0 ? h.substring(0, colon) : h;
}

/// The host of a server setting such as "kdockserver.runasp.net", "127.0.0.1:5000" or a URL.
String hostOfServer(String server) {
  var s = server.trim();
  final scheme = s.indexOf('://');
  if (scheme >= 0) s = s.substring(scheme + 3);
  final slash = s.indexOf('/');
  if (slash >= 0) s = s.substring(0, slash);
  return normalizeHost(s);
}

Uint8List signedBytes(Uint8List nonce, String id, String host) => concat([
      ascii(serverSignatureLabel),
      nonce,
      ascii(id),
      sha256(utf8Bytes(normalizeHost(host))),
    ]);

/// Reads the server's challenge; null when it is not a version 3 challenge.
Uint8List? parseChallenge(String text) {
  try {
    final json = jsonDecode(text);
    if (json is! Map || json['type'] != 'challenge' || json['v'] != serverAuthVersion) return null;
    final nonce = base64Decode(json['nonce'] as String);
    return nonce.length == 32 ? Uint8List.fromList(nonce) : null;
  } catch (_) {
    return null;
  }
}

/// The auth message for [nonce]. The signature is bound to the nonce, the ID and the host.
Future<String> createAuth(CryptoBackend backend, Uint8List nonce, String id, String host) async {
  final normalized = normalizeHost(host);
  final key = await backend.identityPublic();
  final sig = await backend.sign(signedBytes(nonce, id, normalized));
  return jsonEncode({
    'type': 'auth',
    'v': serverAuthVersion,
    'id': id,
    'key': base64Encode(key),
    'host': normalized,
    'sig': base64Encode(sig),
  });
}
