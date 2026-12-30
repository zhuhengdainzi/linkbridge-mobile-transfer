import 'dart:async';
import 'dart:convert';
import 'dart:io';

class UpdateInfo {
  final String version;
  final Uri download;
  final String sha256;
  final int size;
  const UpdateInfo(this.version, this.download, this.sha256, this.size);
}

class UpdateService {
  static const currentVersion = '0.5.2';
  static const mirrorBase = 'https://hengnuoan.cn/linkbridge/updates';
  static const mirrorFeed = '$mirrorBase/update.json';
  static const repo = 'https://github.com/zhuhengdainzi/linkbridge-mobile-transfer';
  static const rawFeed = 'https://raw.githubusercontent.com/zhuhengdainzi/linkbridge-mobile-transfer/main/update.json';
  static const api = 'https://api.github.com/repos/zhuhengdainzi/linkbridge-mobile-transfer/releases?per_page=20';
  static const maxManifestBytes=4*1024*1024;
  static const maxPackageBytes=512*1024*1024;
  static const names = [
    'LinkBridge-Windows-x64.exe',
    'LinkBridge-Android-arm64.apk',
    'LinkBridge-iOS-unsigned.ipa',
  ];

  static String versionedName(String name,String version) {
    if(name==names[2])return 'LinkBridge-iOS-v$version-unsigned.ipa';
    final dot=name.lastIndexOf('.');
    return '${name.substring(0,dot)}-v$version${name.substring(dot)}';
  }

  static bool validName(String name) => names.contains(name) ||
      RegExp(r'^LinkBridge-(?:Windows-x64-v\d{1,5}\.\d{1,5}\.\d{1,5}\.exe|Android-arm64-v\d{1,5}\.\d{1,5}\.\d{1,5}\.apk|iOS-v\d{1,5}\.\d{1,5}\.\d{1,5}-unsigned\.ipa)$').hasMatch(name);

  static bool validVersion(String version)=>RegExp(r'^\d{1,5}\.\d{1,5}\.\d{1,5}$').hasMatch(version)&&
      version.split('.').map(int.parse).join('.')==version;

  static Uri mirrorAsset(String version,String name)=>Uri.parse('$mirrorBase/v$version-preview/$name');
  static Uri githubAsset(String version,String name,{bool preview=true})=>
    Uri.parse('$repo/releases/download/v$version${preview?'-preview':''}/$name');

  static bool isMirrorAsset(UpdateInfo update,String platformName)=>names.contains(platformName)&&validVersion(update.version)&&
    update.download.toString()==mirrorAsset(update.version,versionedName(platformName,update.version)).toString();

  static bool isGithubAsset(UpdateInfo update,String platformName){
    if(!names.contains(platformName)||!validVersion(update.version)||update.download.pathSegments.isEmpty)return false;
    final name=update.download.pathSegments.last;
    return (name==platformName||name==versionedName(platformName,update.version))&&
      (update.download.toString()==githubAsset(update.version,name).toString()||
       update.download.toString()==githubAsset(update.version,name,preview:false).toString());
  }

  static int compare(String left, String right) {
    final a = left.split('.').map(int.parse).toList();
    final b = right.split('.').map(int.parse).toList();
    for (var i = 0; i < 3; i++) {
      final c = a[i].compareTo(b[i]);
      if (c != 0) return c;
    }
    return 0;
  }

  static UpdateInfo? select(Object? payload, String current, String assetName,{bool mirror=false}) {
    if (payload is! List) throw const FormatException('版本清单格式错误');
    if (!names.contains(assetName)) return null;
    UpdateInfo? best;
    var completeMirror=false;
    for (final release in payload) {
      if (release is! Map || release['draft'] != false || release['assets'] is! List) continue;
      final tag = release['tag_name'];
      if (tag is! String) continue;
      final m = RegExp(r'^v(\d{1,5}\.\d{1,5}\.\d{1,5})(?:-preview)?$').firstMatch(tag);
      if (m == null) continue;
      final version = m.group(1)!;
      if(!validVersion(version)||(mirror&&tag!='v$version-preview'))continue;
      if (!mirror&&(compare(version, current) <= 0 || (best != null && compare(version, best.version) <= 0))) continue;
      final valid = <String, UpdateInfo>{};
      final versioned=names.map((name)=>versionedName(name,version)).toList();
      final accepted=mirror?versioned.toSet():{...names,...versioned};
      final seen=<String>{};
      for (final asset in release['assets'] as List) {
        if (asset is! Map) continue;
        final name = asset['name'];
        if(name is! String||!accepted.contains(name))continue;
        if(mirror&&!seen.add(name))throw const FormatException('重复的镜像安装包');
        final url = asset['browser_download_url'];
        final digest = asset['digest'];
        final size = asset['size'];
        final expected=mirror?mirrorAsset(version,name).toString():'$repo/releases/download/$tag/$name';
        if (url != expected ||
            digest is! String || !RegExp(r'^sha256:[0-9a-fA-F]{64}$').hasMatch(digest) ||
            size is! int || size <= 0 || size>maxPackageBytes) continue;
        valid[name] = UpdateInfo(version, Uri.parse(url as String), digest.substring(7), size);
      }
      if(mirror){
        if(!versioned.every(valid.containsKey))throw const FormatException('镜像版本安装包不完整');
        completeMirror=true;
        if(compare(version,current)<=0||(best!=null&&compare(version,best.version)<=0))continue;
        best=valid[versioned[names.indexOf(assetName)]];
      } else if(versioned.every(valid.containsKey)){best=valid[versioned[names.indexOf(assetName)]];}
      else if (names.every(valid.containsKey)) best = valid[assetName];
    }
    if(mirror&&!completeMirror)throw const FormatException('镜像版本安装包不完整');
    return best;
  }

  Future<UpdateInfo?> check() => checkFeeds(_fetch,currentVersion,Platform.isIOS?names[2]:names[1]);

  /// Testable feed priority. A complete mirror with no newer release is a
  /// successful check; don't punish users with unnecessary GitHub timeouts.
  static Future<UpdateInfo?> checkFeeds(Future<Object?> Function(String) fetch,String current,String platform) async {
    try{return select(await fetch(mirrorFeed),current,platform,mirror:true);}
    on Exception{ /* Unavailable or malformed mirror: use original sources. */ }
    try{return select(await fetch(rawFeed),current,platform);}
    on Exception{ /* GitHub raw unavailable or malformed: use API. */ }
    return select(await fetch(api),current,platform);
  }

  Future<Object?> _fetch(String feed) async {
    final client = HttpClient()..connectionTimeout = const Duration(seconds: 10);
    try {
      Future<Object?> requestFeed()async{
        final request = await client.getUrl(Uri.parse(feed)).timeout(const Duration(seconds: 12));
        request.headers.set(HttpHeaders.userAgentHeader, 'LinkBridge/$currentVersion');
        request.headers.set(HttpHeaders.acceptHeader, 'application/json');
        request.followRedirects = false;
        final response = await request.close().timeout(const Duration(seconds: 12));
        if (response.statusCode != 200) throw HttpException('版本服务器返回 ${response.statusCode}');
        if(response.contentLength>maxManifestBytes)throw const FormatException('版本清单过大');
        final buffer=<int>[];
        await for(final chunk in response.timeout(const Duration(seconds:12))){
          if(buffer.length+chunk.length>maxManifestBytes)throw const FormatException('版本清单过大');
          buffer.addAll(chunk);
        }
        return jsonDecode(utf8.decode(buffer));
      }
      return await requestFeed().timeout(const Duration(seconds:15));
    } finally {
      client.close(force: true);
    }
  }
}
