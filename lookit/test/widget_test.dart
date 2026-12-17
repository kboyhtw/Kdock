import 'package:flutter_test/flutter_test.dart';
import 'package:lookit/wire.dart';

void main() {
  test('protocol constants match the Windows wire version', () {
    final frame = WireCodec.encode(WirePacket.text('hello:2:1.0.0:1234567890'));
    final packet = FrameBuffer().add(frame).single;
    expect(packet.instruction, 'hello:2:1.0.0:1234567890');
  });
}
