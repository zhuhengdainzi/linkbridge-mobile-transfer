import 'dart:io';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/connection_router.dart';
import 'package:linkbridge/services/pairing.dart';

void main() {
  final encoded = Platform.environment['LINKBRIDGE_TEST_PAIRING'];
  final phase = Platform.environment['LINKBRIDGE_TEST_PHASE'];
  test('real HTTPS transfer through isolated routed network ($phase)', () async {
    HttpOverrides.global = null; // Use the real HTTPS connection in this integration fixture.
    final pairing = Pairing.parse(encoded!);
    // Actual authenticated TLS probe and data plane, not a mocked probe.
    final peer = await ConnectionRouter.connect(pairing);
    final dir = await Directory.systemTemp.createTemp('lb-cross-');
    try {
      expect(peer.pairing.hasOverlayRoute, isTrue);
      expect(peer.pairing.pin, pairing.pin);
      expect(peer.pairing.key, pairing.key);
      expect(peer.service.pairing.uri.host,
        phase == 'LAN' ? '192.168.55.1' : '100.74.1.1');
      final data = List<int>.generate(8192, (i) => i % 251);
      final upload = await File('${dir.path}/phone.bin').writeAsBytes(data);
      await peer.service.sendText('phone-$phase');
      await peer.service.sendFile(upload, 'phone-$phase.bin', (_, second) {});
      final items = await peer.service.items();
      expect(items.any((i) => i.direction == 'phone' && i.text == 'phone-$phase'), isTrue);
      final outgoing = items.firstWhere((i) => i.direction == 'phone' && i.name == 'phone-$phase.bin');
      expect(outgoing.size, data.length);
      expect(items.any((i) => i.direction == 'pc' && i.text == 'pc-message'), isTrue);
      final incoming = items.firstWhere((i) => i.direction == 'pc' && i.name == 'pc-source.bin');
      final received = await peer.service.receiveFile(incoming, (_, second) {}, baseDirectory: dir);
      expect(await received.readAsBytes(), data);
      // Verify the uploaded bytes via the actual authenticated download path.
      final roundtrip = await peer.service.receiveFile(outgoing, (_, second) {}, baseDirectory: dir);
      expect(await roundtrip.readAsBytes(), data);
    } finally {
      peer.service.close();
      await dir.delete(recursive: true);
    }
  }, skip: encoded == null || phase == null ? 'Requires isolated network CI fixture' : false);
}
