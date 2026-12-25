import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/pairing.dart';

void main() {
  test('valid pairing preserves HTTPS endpoint and certificate pin', () {
    final pin = List.filled(64, 'a').join();
    final key = List.filled(64, 'b').join();
    final p = Pairing.parse('linkbridge://100.64.0.5:17443?pin=$pin&key=$key');
    expect(p.uri.toString(), 'https://100.64.0.5:17443');
    expect(p.pin, pin);
    expect(p.key, key);
  });
  test('refuses missing/malformed secrets and wrong schemes', () {
    expect(() => Pairing.parse('https://example.com'), throwsFormatException);
    expect(() => Pairing.parse('linkbridge://192.168.1.1:17443?pin=1&key=2'), throwsFormatException);
  });
}
