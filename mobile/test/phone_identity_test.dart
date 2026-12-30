import 'package:flutter_test/flutter_test.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:linkbridge/services/phone_identity.dart';
import 'package:linkbridge/services/relay_settings.dart';
import 'package:linkbridge/services/pairing.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  test('per-PC phone credentials stable and independently derived', () {
    final a = PhoneIdentity.derive('secret', 'computerA');
    expect(a, PhoneIdentity.derive('secret', 'computerA'));
    expect(a, isNot(PhoneIdentity.derive('secret', 'computerB')));
    expect(a, isNot(PhoneIdentity.derive('secret2', 'computerA')));
    expect(a.length, 64);
    expect(PhoneIdentity.shortId(a).length, 6);
  });
  test('malformed existing install secret is not silently overwritten',
      () async {
    const storage = FlutterSecureStorage();
    FlutterSecureStorage.setMockInitialValues(
        {PhoneIdentity.storageKey: 'damaged'});
    await expectLater(
        PhoneIdentity.credential('b' * 64), throwsFormatException);
    expect(await storage.read(key: PhoneIdentity.storageKey), 'damaged');
  });
  test(
      'pre-existing secure install secret preserves device credential across upgrade and new route',
      () async {
    const storage = FlutterSecureStorage();
    final installSecret = 'a' * 64;
    final pair = Pairing.parse(
      'linkbridge://192.168.1.10:17443?pin=${'b' * 64}&key=${'c' * 64}',
    );
    FlutterSecureStorage.setMockInitialValues({
      PhoneIdentity.storageKey: installSecret,
    });
    final original = PhoneIdentity.derive(installSecret, pair.pin);
    expect(await PhoneIdentity.credential(pair.pin), original);
    await RelaySettings(
      mode: RelayMode.custom,
      customOrigin: RelaySettings.parseCustom('wss://hengnuoan.cn/linkbridge'),
    ).save(storage);
    final newRoute = pair.withHost('10.0.0.11');
    expect(await PhoneIdentity.credential(newRoute.pin), original);
    expect(await storage.read(key: PhoneIdentity.storageKey), installSecret);
    expect(await PhoneIdentity.credential('d' * 64), isNot(original));
    expect(
      PhoneIdentity.shortId(await PhoneIdentity.credential(pair.pin)),
      PhoneIdentity.shortId(original),
    );
  });
}
