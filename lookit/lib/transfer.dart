import 'dart:async';
import 'dart:io';
import 'dart:typed_data';

enum TransferKind { upload, download, incoming, chatSend, chatReceive }

enum TransferState { waiting, running, paused, confirming, done, failed, cancelled }

/// One file on its way. It lives until the user dismisses it, and its
/// [finished] future completes only when it reached a final state.
class Transfer {
  Transfer({
    required this.id,
    required this.kind,
    required this.name,
    required this.total,
    required this.peerLabel,
    this.remotePath = '',
    this.remoteFolder = '',
    this.localPath = '',
    this.bytes,
  });

  final String id;
  final TransferKind kind;
  String name;
  int total;
  final String peerLabel;

  /// Download: the file on the PC. Upload: unused.
  final String remotePath;

  /// Upload: the folder on the PC.
  final String remoteFolder;

  /// Upload / chat send: the source on the phone. Download: the target folder.
  String localPath;
  final Uint8List? bytes;

  TransferState state = TransferState.waiting;
  String? note;

  /// Bytes the other side is known to have (upload) or we have written (download).
  int done = 0;
  bool unconfirmed = false;
  String? savedPath;
  String? partPath;
  String? publishedAt;
  bool openAfter = false;
  bool chooser = false;
  bool announced = false;
  bool sentAll = false;
  bool reconnectedWhileConfirming = false;
  int putRounds = 0;
  bool rerequested = false;
  bool driving = false;
  bool again = false;
  int lastRx = DateTime.now().millisecondsSinceEpoch;
  bool stallRetried = false;
  bool restartedFromZero = false;
  bool waitingForAccess = false;

  /// A file sent to the Inbox: saved in Lookit/Inbox, needs no files right.
  bool inbox = false;

  /// Runs once, after the transfer really finished (a move deletes its source here).
  Future<void> Function()? afterDone;
  RandomAccessFile? handle;

  final Completer<Transfer> _finished = Completer<Transfer>();
  Future<Transfer> get finished => _finished.future;

  bool get isFinal =>
      state == TransferState.done || state == TransferState.failed || state == TransferState.cancelled;

  bool get isActive => !isFinal;

  bool get isUpload => kind == TransferKind.upload || kind == TransferKind.chatSend;

  double get progress {
    if (state == TransferState.done) return 1;
    if (total <= 0) return 0;
    final value = done / total;
    return value < 0 ? 0 : (value > 1 ? 1 : value);
  }

  String get statusText {
    switch (state) {
      case TransferState.waiting:
        return 'Waiting';
      case TransferState.running:
        return '${(progress * 100).floor()}%';
      case TransferState.paused:
        return note ?? 'Paused - reconnecting';
      case TransferState.confirming:
        return 'Checking';
      case TransferState.done:
        return note ?? (kind == TransferKind.upload ? 'Copied to $peerLabel' : 'Saved');
      case TransferState.failed:
        return unconfirmed ? 'Sent, but not confirmed' : 'Failed: ${note ?? 'unknown'}';
      case TransferState.cancelled:
        return 'Cancelled';
    }
  }

  void finish(TransferState end, {String? why}) {
    if (isFinal) return;
    state = end;
    if (why != null) note = why;
    if (!_finished.isCompleted) _finished.complete(this);
  }
}
