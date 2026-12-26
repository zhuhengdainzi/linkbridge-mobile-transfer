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
  static const currentVersion = '0.3.9';
  static const repo = 'https://github.com/zhuhengdainzi/linkbridge-mobile-transfer';
  static const api = 'https://api.github.com/repos/zhuhengdainzi/linkbridge-mobile-transfer/releases?per_page=20';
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

  static int compare(String left, String right) {
    final a = left.split('.').map(int.parse).toList();
    final b = right.split('.').map(int.parse).toList();
    for (var i = 0; i < 3; i++) {
      final c = a[i].compareTo(b[i]);
      if (c != 0) return c;
    }
    return 0;
  }

  static UpdateInfo? select(Object? payload, String current, String assetName) {
    if (payload is! List) throw const FormatException('版本清单格式错误');
    if (!names.contains(assetName)) return null;
    UpdateInfo? best;
    for (final release in payload) {
      if (release is! Map || release['draft'] != false || release['assets'] is! List) continue;
      final tag = release['tag_name'];
      if (tag is! String) continue;
      final m = RegExp(r'^v(\d{1,5}\.\d{1,5}\.\d{1,5})(?:-preview)?$').firstMatch(tag);
      if (m == null) continue;
      final version = m.group(1)!;
      if (compare(version, current) <= 0 || (best != null && compare(version, best.version) <= 0)) continue;
      final valid = <String, UpdateInfo>{};
      final versioned=names.map((name)=>versionedName(name,version)).toList();
      final accepted={...names,...versioned};
      for (final asset in release['assets'] as List) {
        if (asset is! Map) continue;
        final name = asset['name'];
        final url = asset['browser_download_url'];
        final digest = asset['digest'];
        final size = asset['size'];
        if (name is! String || !accepted.contains(name) ||
            url != '$repo/releases/download/$tag/$name' ||
            digest is! String || !RegExp(r'^sha256:[0-9a-fA-F]{64}$').hasMatch(digest) ||
            size is! int || size <= 0) continue;
        valid[name] = UpdateInfo(version, Uri.parse(url as String), digest.substring(7), size);
      }
      if(versioned.every(valid.containsKey)){best=valid[versioned[names.indexOf(assetName)]];}
      else if (names.every(valid.containsKey)) best = valid[assetName];
    }
    return best;
  }

  Future<UpdateInfo?> check() async {
    try { return await _fetch("https://raw.githubusercontent.com/zhuhengdainzi/linkbridge-mobile-transfer/main/update.json"); }
    catch (_) { return await _fetch(api); }
  }

  Future<UpdateInfo?> _fetch(String feed) async {
    final client = HttpClient()..connectionTimeout = const Duration(seconds: 10);
    try {
      final request = await client.getUrl(Uri.parse(feed)).timeout(const Duration(seconds: 12));
      request.headers.set(HttpHeaders.userAgentHeader, 'LinkBridge/$currentVersion');
      request.headers.set(HttpHeaders.acceptHeader, 'application/vnd.github+json');
      request.followRedirects = false;
      final response = await request.close().timeout(const Duration(seconds: 12));
      if (response.statusCode != 200) throw HttpException('版本服务器返回 ${response.statusCode}');
      final body = await utf8.decoder.bind(response).join().timeout(const Duration(seconds: 12));
      return select(jsonDecode(body), currentVersion, Platform.isIOS ? names[2] : names[1]);
    } finally {
      client.close(force: true);
    }
  }
}
