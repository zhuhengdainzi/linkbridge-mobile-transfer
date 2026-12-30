import 'dart:convert';
import 'dart:math';
import 'package:crypto/crypto.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';

/// Install identity is generated once and stored privately. Per-computer
/// credentials are derived independently so different PCs cannot use them to
/// correlate a phone. Never send the install secret or a bare device ID.
class PhoneIdentity {
  static const storageKey='linkbridge-phone-secret-v1';
  static Future<String>? _loading;
  static Future<String> _load() async {
    const storage=FlutterSecureStorage();
    final existing=await storage.read(key:storageKey);
    if(existing!=null){
      // A normal update retains this secret. Do not silently rotate an
      // existing but invalid identity and create another device on the PC.
      if(!RegExp(r'^[0-9a-f]{64}$').hasMatch(existing)){
        throw const FormatException('手机设备身份数据异常，请保留原应用数据，勿卸载重装。');
      }
      return existing;
    }
    final random=Random.secure();
    final secret=List.generate(32,(_)=>random.nextInt(256).toRadixString(16).padLeft(2,'0')).join();
    await storage.write(key:storageKey,value:secret);
    return secret;
  }
  static String derive(String secret,String pin)=>Hmac(sha256,utf8.encode(secret)).convert(utf8.encode('LinkBridge phone v1:$pin')).toString();
  static String shortId(String credential)=>sha256.convert(utf8.encode(credential)).toString().substring(0,6).toUpperCase();
  static Future<String> credential(String pin) async {
    try{return derive(await (_loading??=_load()),pin);}
    catch(_){_loading=null;rethrow;}
  }
}
