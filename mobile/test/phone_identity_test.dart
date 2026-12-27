import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/phone_identity.dart';
void main(){
  test('per-PC phone credentials stable and independently derived',(){
    final a=PhoneIdentity.derive('secret','computerA');
    expect(a,PhoneIdentity.derive('secret','computerA'));
    expect(a,isNot(PhoneIdentity.derive('secret','computerB')));
    expect(a,isNot(PhoneIdentity.derive('secret2','computerA')));
    expect(a.length,64);
    expect(PhoneIdentity.shortId(a).length,6);
  });
}
