import 'dart:convert';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'relay_tunnel.dart';

enum RelayMode { automatic, free, custom }

/// Only remote routing changes. LAN, certificate pin and all pairing/history
/// identities remain independent of the relay host.
class RelaySettings {
  const RelaySettings({this.mode=RelayMode.automatic,this.customOrigin});
  final RelayMode mode;
  final Uri? customOrigin;
  static const storageKey='linkbridge-relay-settings-v1';
  static Uri parseCustom(String input) {
    final uri=Uri.tryParse(input.trim());
    if(uri==null||uri.scheme!='wss'||uri.host.isEmpty||uri.userInfo.isNotEmpty||
        uri.hasQuery||uri.hasFragment||!['','/','/linkbridge','/linkbridge/'].contains(uri.path)){
      throw const FormatException('请输入 wss://服务器域名 或 wss://服务器域名:端口，仅支持根路径或 /linkbridge，不含密码及参数');
    }
    return uri.replace(path:uri.path.startsWith('/linkbridge')?'/linkbridge':'');
  }
  List<Uri> get origins {
    final free=Uri.parse(RelayTunnel.productionEndpoint);
    return switch(mode) {
      RelayMode.free=>[free],
      RelayMode.custom=>[if(customOrigin!=null)customOrigin!],
      RelayMode.automatic=>[if(customOrigin!=null&&customOrigin!=free)customOrigin!,free]
    };
  }
  String get label=>switch(mode){
    RelayMode.automatic=>'自动选择',
    RelayMode.free=>'免费 Cloudflare',
    RelayMode.custom=>'我的服务器'
  };
  @override bool operator==(Object other)=>other is RelaySettings&&other.mode==mode&&other.customOrigin==customOrigin;
  @override int get hashCode=>Object.hash(mode,customOrigin);
  static Future<RelaySettings> load(FlutterSecureStorage storage) async {
    final value=await storage.read(key:storageKey);
    if(value==null)return const RelaySettings();
    final data=jsonDecode(value) as Map;
    final mode=RelayMode.values.byName(data['mode'] as String);
    final custom=data['custom'] as String?;
    final uri=custom==null?null:parseCustom(custom);
    if(mode==RelayMode.custom&&uri==null)throw const FormatException('缺少自建服务器地址');
    return RelaySettings(mode:mode,customOrigin:uri);
  }
  Future<void> save(FlutterSecureStorage storage)=>storage.write(key:storageKey,
    value:jsonEncode({'mode':mode.name,'custom':customOrigin?.toString()}));
}
