import 'dart:io';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/connection_router.dart';
import 'package:linkbridge/services/pairing.dart';

void main() {
  final pin = List.filled(64, 'a').join();
  final key = List.filled(64, 'b').join();
  final pairing = Pairing.parse('linkbridge://192.168.0.8:17443?pin=$pin&key=$key&alt=100.72.8.9,192.168.2.4,203.0.113.1,127.0.0.1,192.168.0.8');
  test('retains private/mesh routes only, preserving the paired identity', () {
    expect(pairing.candidates, ['192.168.0.8','100.72.8.9','192.168.2.4']);
    expect(Pairing.parse(pairing.encoded).candidates, pairing.candidates);
    final mesh = pairing.withHost('100.72.8.9');
    expect(mesh.pin, pin);
    expect(mesh.key, key);
    expect(mesh.uri.toString(), 'https://100.72.8.9:17443');
    expect(mesh.candidates.first, '192.168.0.8');
  });

  test('detects when a remote route is missing and when it is learned', () {
    final local = Pairing.parse('linkbridge://192.168.0.8:17443?pin=$pin&key=$key');
    expect(local.hasOverlayRoute, isFalse);
    expect(local.withAddresses(['100.72.8.9']).hasOverlayRoute, isTrue);
    expect(pairing.hasOverlayRoute, isTrue);
  });

  test('same Wi-Fi wins without a mesh probe', () async {
    final calls = <String>[];
    final result = await ConnectionRouter.firstReachable(pairing, (p) async {
      calls.add(p.uri.host);
      return p.uri.host;
    });
    expect(result, '192.168.0.8');
    expect(calls, ['192.168.0.8']);
  });

  test('away from Wi-Fi automatically tries mesh; no change to key and pin', () async {
    final calls = <String>[];
    final result = await ConnectionRouter.firstReachable(pairing, (p) async {
      calls.add(p.uri.host);
      expect(p.pin, pin);
      expect(p.key, key);
      if (p.uri.host == '192.168.0.8') throw const SocketException('LAN unavailable');
      return p.uri.host;
    });
    expect(result, '100.72.8.9');
    expect(calls, ['192.168.0.8','100.72.8.9']);
  });

  test('offline errors preserve remembered routes for reconnect', () async {
    await expectLater(ConnectionRouter.firstReachable<String>(pairing, (_) async {
      throw const SocketException('offline');
    }), throwsA(isA<SocketException>()));
    final restored = Pairing.parse(pairing.encoded);
    expect(restored.candidates, pairing.candidates);
    final learned = restored.withAddresses(['100.83.7.2','8.8.8.8']);
    expect(learned.alternateHosts, contains('100.83.7.2'));
    expect(learned.alternateHosts, isNot(contains('8.8.8.8')));
    expect(learned.pin, pin);
  });
}
