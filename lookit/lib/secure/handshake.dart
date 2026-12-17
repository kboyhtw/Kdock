import 'dart:convert' show Utf8Decoder;
import 'dart:typed_data';

import '../wire.dart';
import 'bytes.dart';
import 'crypto_backend.dart';
import 'dart_backend.dart' show hkdfExpand, hkdfExtract, isValidPoint, sha256;

const int secureVersion = 3;

/// Frames longer than this close the link until the handshake is done.
const int handshakeFrameLimit = 4096;

/// 20 MiB of payload plus the 16 byte tag.
const int sealedFrameLimit = WireCodec.maximumPayload + 16;

const int kindPc = 1;
const int kindPhone = 2;

/// Who is at the other end, proven by the handshake.
class PeerIdentity {
  PeerIdentity({
    required this.id,
    required this.key,
    required this.kind,
    required this.ownName,
    required this.check,
  });

  /// The 10 digit ID the other device signed. Never taken from a hello.
  final String id;

  /// 65 byte public key.
  final Uint8List key;
  final int kind;
  final String ownName;

  /// Six digits, shown as "123 456". Both screens show the same number.
  final String check;

  String get fingerprint => hex(sha256(key));
  String get keyHex => hex(key);
}

class HandshakeFailed implements Exception {
  HandshakeFailed(this.reason, {this.versionMismatch = false});
  final String reason;
  final bool versionMismatch;
  @override
  String toString() => versionMismatch ? 'Update Lookit on both sides.' : reason;
}

enum _Step { start, helloSent, wantHs1, wantHs2, wantHs3, wantHs4, done }

/// One handshake as initiator (the side that dialled) or responder. Feed it the plain packets
/// that arrive; it answers with the plain packets to send. After [done] the keys are ready.
class HandshakeMachine {
  HandshakeMachine({
    required this.backend,
    required this.initiator,
    required this.myId,
    required this.myName,
    this.myKind = kindPhone,
    this.product = '1.0.0',
    this.fixedEphemeral,
    this.fixedNonce,
    this.keepDebug = false,
  });

  final CryptoBackend backend;
  final bool initiator;
  final String myId;
  final String myName;
  final int myKind;
  final String product;

  /// Tests only: fixed ephemeral key and nonce so the output matches the known answers.
  final EphemeralKey? fixedEphemeral;
  final Uint8List? fixedNonce;

  /// Tests only: keep Z, T, PRK and the raw keys in [debug].
  final bool keepDebug;
  final Map<String, Uint8List> debug = {};

  _Step _step = _Step.start;
  bool _gotHello = false;
  EphemeralKey? _mine;
  Uint8List? _myNonce;
  Uint8List? _hs1;
  Uint8List? _hs2;
  Uint8List? _peerCommit;
  Uint8List? _eI;
  Uint8List? _nI;
  Uint8List? _eR;
  Uint8List? _transcript;
  _Keys? _keys;
  Uint8List? _myBox;

  PeerIdentity? peer;
  CipherKey? sendKey;
  CipherKey? receiveKey;
  Uint8List? check;

  bool get done => _step == _Step.done;

  /// The first thing to send: the hello, with no ID.
  List<WirePacket> start() {
    if (_step != _Step.start) throw HandshakeFailed('Started twice.');
    _step = _Step.helloSent;
    return [WirePacket.text('hello:$secureVersion:$product')];
  }

  Future<List<WirePacket>> receive(WirePacket packet) async {
    if (_step == _Step.done || _step == _Step.start) throw HandshakeFailed('Unexpected message.');
    final name = packet.instruction;
    if (!_gotHello) {
      if (!name.toLowerCase().startsWith('hello:')) throw HandshakeFailed('Expected hello.');
      _checkHello(name);
      _gotHello = true;
      if (initiator) {
        _step = _Step.wantHs2;
        return [await _makeHs1()];
      }
      _step = _Step.wantHs1;
      return const [];
    }
    if (packet.type != WirePacket.binary) throw HandshakeFailed('Wrong message type.');
    switch (_step) {
      case _Step.wantHs1:
        if (name != 'hs1') throw HandshakeFailed('Expected hs1.');
        return [await _onHs1(packet.data)];
      case _Step.wantHs2:
        if (name != 'hs2') throw HandshakeFailed('Expected hs2.');
        return [await _onHs2(packet.data)];
      case _Step.wantHs3:
        if (name != 'hs3') throw HandshakeFailed('Expected hs3.');
        return [await _onHs3(packet.data)];
      case _Step.wantHs4:
        if (name != 'hs4') throw HandshakeFailed('Expected hs4.');
        await _onHs4(packet.data);
        return const [];
      default:
        throw HandshakeFailed('Unexpected message.');
    }
  }

  void _checkHello(String text) {
    final parts = text.split(':');
    final version = parts.length >= 2 ? int.tryParse(parts[1]) : null;
    if (version != secureVersion) throw HandshakeFailed('Other version.', versionMismatch: true);
    if (parts.length != 3) throw HandshakeFailed('Bad hello.');
  }

  Future<Uint8List> _nonce() async {
    final fixed = fixedNonce;
    if (fixed != null) return fixed;
    return backend.random(32);
  }

  Future<WirePacket> _makeHs1() async {
    _mine = fixedEphemeral ?? await backend.newEphemeral();
    _myNonce = await _nonce();
    _eI = _mine!.publicKey;
    _nI = _myNonce;
    final commit = sha256(concat([ascii('lookit-commit-v3'), _eI!, _nI!]));
    _hs1 = concat([
      Uint8List.fromList([secureVersion]),
      commit,
    ]);
    return WirePacket.bytes('hs1', _hs1!);
  }

  Future<WirePacket> _onHs1(Uint8List data) async {
    if (data.length != 33 || data[0] != secureVersion) throw HandshakeFailed('Bad hs1.');
    _hs1 = data;
    _peerCommit = data.sublist(1);
    _mine = fixedEphemeral ?? await backend.newEphemeral();
    _myNonce = await _nonce();
    _eR = _mine!.publicKey;
    _hs2 = concat([
      Uint8List.fromList([secureVersion]),
      _eR!,
      _myNonce!,
    ]);
    _step = _Step.wantHs3;
    return WirePacket.bytes('hs2', _hs2!);
  }

  Future<WirePacket> _onHs2(Uint8List data) async {
    if (data.length != 98 || data[0] != secureVersion) throw HandshakeFailed('Bad hs2.');
    final eR = data.sublist(1, 66);
    if (!isValidPoint(eR)) throw HandshakeFailed('Bad key.');
    _hs2 = data;
    _eR = eR;
    await _derive(eR);
    _myBox = await _box('I');
    _step = _Step.wantHs4;
    final box = await backend.seal(_keys!.hsSend, Uint8List(12), _myBox!);
    return WirePacket.bytes('hs3', concat([_eI!, _nI!, box]));
  }

  Future<WirePacket> _onHs3(Uint8List data) async {
    if (data.length < 97 + 16 || data.length > 97 + 205 + 16) throw HandshakeFailed('Bad hs3.');
    final eI = data.sublist(0, 65);
    final nI = data.sublist(65, 97);
    if (!isValidPoint(eI)) throw HandshakeFailed('Bad key.');
    final commit = sha256(concat([ascii('lookit-commit-v3'), eI, nI]));
    if (!constantTimeEquals(commit, _peerCommit!)) throw HandshakeFailed('Commit does not match.');
    _eI = eI;
    _nI = nI;
    await _derive(eI);
    final plain = await backend.open(_keys!.hsReceive, Uint8List(12), data.sublist(97));
    if (plain == null) throw HandshakeFailed('Could not open the identity.');
    peer = await _readBox(plain, 'I');
    _myBox = await _box('R');
    final box = await backend.seal(_keys!.hsSend, Uint8List(12), _myBox!);
    await _finish();
    return WirePacket.bytes('hs4', box);
  }

  Future<void> _onHs4(Uint8List data) async {
    if (data.length < 16 || data.length > 205 + 16) throw HandshakeFailed('Bad hs4.');
    final plain = await backend.open(_keys!.hsReceive, Uint8List(12), data);
    if (plain == null) throw HandshakeFailed('Could not open the identity.');
    peer = await _readBox(plain, 'R');
    await _finish();
  }

  /// Both sides: Z, T, PRK and the keys.
  Future<void> _derive(Uint8List peerEphemeral) async {
    final z = await backend.agree(_mine!, peerEphemeral);
    _transcript = sha256(concat([ascii('lookit-hs-v3'), _hs1!, _hs2!, _eI!, _nI!]));
    final prk = hkdfExtract(_transcript!, z);
    Uint8List expand(String info, int length) => hkdfExpand(prk, ascii(info), length);
    final i2r = expand('lookit hs i2r', 32);
    final r2i = expand('lookit hs r2i', 32);
    final dataI2r = expand('lookit data i2r', 32);
    final dataR2i = expand('lookit data r2i', 32);
    check = expand('lookit check', 8);
    final hsSend = await backend.newCipherKey(initiator ? i2r : r2i);
    final hsReceive = await backend.newCipherKey(initiator ? r2i : i2r);
    sendKey = await backend.newCipherKey(initiator ? dataI2r : dataR2i);
    receiveKey = await backend.newCipherKey(initiator ? dataR2i : dataI2r);
    _keys = _Keys(hsSend, hsReceive);
    if (keepDebug) {
      debug..['Z'] = z..['T'] = _transcript!..['PRK'] = prk..['hsI2R'] = i2r..['hsR2I'] = r2i
        ..['dataI2R'] = dataI2r..['dataR2I'] = dataR2i..['check8'] = check!;
    }
  }

  Future<Uint8List> _box(String role) async {
    final name = utf8Bytes(myName).length > 64 ? _cut(myName) : utf8Bytes(myName);
    final pub = await backend.identityPublic();
    final body = concat([
      ascii(myId),
      pub,
      Uint8List.fromList([myKind, name.length]),
      name,
    ]);
    final sig = await backend.sign(_signedBytes(role, body));
    return concat([body, sig]);
  }

  Uint8List _cut(String name) {
    var bytes = utf8Bytes(name);
    var text = name;
    while (bytes.length > 64) {
      text = text.substring(0, text.length - 1);
      bytes = utf8Bytes(text);
    }
    return bytes;
  }

  Uint8List _signedBytes(String role, Uint8List body) => concat([
        ascii('lookit-sig-v3'),
        Uint8List.fromList([role.codeUnitAt(0)]),
        _transcript!,
        sha256(body),
      ]);

  Future<PeerIdentity> _readBox(Uint8List plain, String role) async {
    // id(10) pub(65) kind(1) nameLen(1) name sig(64)
    if (plain.length < 10 + 65 + 2 + 64) throw HandshakeFailed('Short identity.');
    final nameLength = plain[76];
    if (nameLength > 64 || plain.length != 77 + nameLength + 64) throw HandshakeFailed('Bad identity size.');
    final idBytes = plain.sublist(0, 10);
    for (final b in idBytes) {
      if (b < 0x30 || b > 0x39) throw HandshakeFailed('Bad ID.');
    }
    final key = plain.sublist(10, 75);
    if (!isValidPoint(key)) throw HandshakeFailed('Bad key.');
    final kind = plain[75];
    if (kind != kindPc && kind != kindPhone) throw HandshakeFailed('Bad kind.');
    final body = plain.sublist(0, 77 + nameLength);
    final sig = plain.sublist(77 + nameLength);
    if (!await backend.verify(key, _signedBytes(role, body), sig)) {
      throw HandshakeFailed('Signature does not match.');
    }
    String name;
    try {
      name = _decodeUtf8(plain.sublist(77, 77 + nameLength));
    } catch (_) {
      throw HandshakeFailed('Bad name.');
    }
    return PeerIdentity(
      id: String.fromCharCodes(idBytes),
      key: Uint8List.fromList(key),
      kind: kind,
      ownName: name,
      check: _checkNumber(check!),
    );
  }

  Future<void> _finish() async {
    _step = _Step.done;
  }
}

String _decodeUtf8(List<int> bytes) => const Utf8Decoder(allowMalformed: false).convert(bytes);

String _checkNumber(Uint8List eight) {
  final value = bigFromBytes(eight) % BigInt.from(1000000);
  final text = value.toString().padLeft(6, '0');
  return '${text.substring(0, 3)} ${text.substring(3)}';
}

/// The check number for 8 bytes of "lookit check" output (tests use it).
String checkNumberOf(Uint8List eight) => _checkNumber(eight);

class _Keys {
  _Keys(this.hsSend, this.hsReceive);
  final CipherKey hsSend;
  final CipherKey hsReceive;
}
