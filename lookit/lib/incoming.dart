import 'dart:async';

import 'access_gate.dart';
import 'contacts.dart';
import 'secure/handshake.dart';

enum QuestionAnswer { allowOnce, always, deny, block }

/// Someone is calling and the user must decide. It expires after [questionTime].
class IncomingQuestion {
  IncomingQuestion({required this.peer, required this.contact, required this.warnKeyChanged, DateTime? at})
      : at = at ?? DateTime.now();

  final PeerIdentity peer;
  final Contact? contact;
  final bool warnKeyChanged;
  final DateTime at;
  final Completer<QuestionAnswer?> answer = Completer<QuestionAnswer?>();

  String get id => peer.id;
  String get title => contact?.title ?? formatId(peer.id);
  String get ownName => peer.ownName;
  String get check => peer.check;
  bool get isPc => peer.kind == kindPc;

  void reply(QuestionAnswer a) {
    if (!answer.isCompleted) answer.complete(a);
  }

  void expire() {
    if (!answer.isCompleted) answer.complete(null);
  }
}

/// What a link may do, kept as one value so it can be restored on a redial.
class Grant {
  Grant({this.rights = Rights.none, this.scope = FileScope.lookit});
  Rights rights;
  FileScope scope;
}
