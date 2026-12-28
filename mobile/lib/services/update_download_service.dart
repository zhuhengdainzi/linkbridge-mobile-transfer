import 'dart:async';
import 'dart:io';
import 'package:crypto/crypto.dart';
import 'package:path_provider/path_provider.dart';
import 'update_service.dart';

/// Download only from a validated release URL; verify the exact file before use.
/// A partially downloaded or invalid file never replaces a verified installer.
class UpdateDownloadService {
  static const maxPackageBytes = UpdateService.maxPackageBytes;
  static bool isTrusted(Uri uri) => uri.scheme == 'https' &&
      (!uri.hasPort || uri.port == 443) && uri.userInfo.isEmpty && !uri.hasFragment &&
      (uri.host == 'github.com' || uri.host=='release-assets.githubusercontent.com'||uri.host=='objects.githubusercontent.com');

  Future<File> download(UpdateInfo update, void Function(double) progress) async {
    final legacy = Platform.isIOS ? UpdateService.names[2] : UpdateService.names[1];
    if ((!UpdateService.isMirrorAsset(update,legacy)&&!UpdateService.isGithubAsset(update,legacy)) ||
        !RegExp(r'^[a-fA-F0-9]{64}$').hasMatch(update.sha256)||
        update.size <= 0 || update.size > maxPackageBytes) {
      throw const FormatException('安装包信息无效');
    }
    final name = update.download.pathSegments.last;
    final base = await getApplicationSupportDirectory();
    final dir = Directory('${base.path}/updates/${update.version}');
    final existing = File('${dir.path}/$name');
    if (await existing.exists() && await existing.length() == update.size &&
        (await sha256.bind(existing.openRead()).first).toString() == update.sha256.toLowerCase()) {
      progress(1);
      return existing;
    }
    final client = HttpClient()..connectionTimeout = const Duration(seconds: 15);
    try {
      return await downloadWithFallback(update,legacy,(uri)async{
        final mirror=uri.host=='hengnuoan.cn';
        for(var redirect=0;redirect<6;redirect++){
          final request=await client.getUrl(uri).timeout(const Duration(seconds:30));
          request.followRedirects=false;
          request.headers.set(HttpHeaders.userAgentHeader,'LinkBridge/${UpdateService.currentVersion}');
          final response=await request.close().timeout(const Duration(seconds:30));
          if([301,302,303,307,308].contains(response.statusCode)){
            if(mirror)throw const FormatException('镜像安装包不允许重定向');
            final location=response.headers.value(HttpHeaders.locationHeader);
            if(location==null)throw const FormatException('下载重定向无效');
            uri=uri.resolve(location);
            if(!isTrusted(uri)||uri.host=='github.com')throw const FormatException('不可信的下载重定向地址');
            await response.drain<void>().timeout(const Duration(seconds:15));
            continue;
          }
          if(response.statusCode!=200)throw HttpException('下载服务器返回 ${response.statusCode}');
          if(response.contentLength!=-1&&response.contentLength!=update.size)throw const FormatException('安装包大小不正确');
          return await writeVerified(response.timeout(const Duration(seconds:30)),dir,name,update.size,update.sha256,progress);
        }
        throw const FormatException('下载重定向次数过多');
      });
    } finally { client.close(force: true); }
  }

  /// The mirror must use its pinned path. Network failures can retry only the
  /// original GitHub release URL and retain the SAME digest/size. An integrity
  /// or invalid redirect failure is never silently retried.
  static Future<T> downloadWithFallback<T>(UpdateInfo update,String platform,Future<T> Function(Uri) attempt)async{
    if(!UpdateService.isMirrorAsset(update,platform)&&!UpdateService.isGithubAsset(update,platform)){
      throw const FormatException('安装包地址无效');
    }
    try{return await attempt(update.download);}
    catch(e){
      if(!UpdateService.isMirrorAsset(update,platform)||
          !(e is SocketException||e is HttpException||e is TimeoutException||e is HandshakeException))rethrow;
      return await attempt(UpdateService.githubAsset(update.version,UpdateService.versionedName(platform,update.version)));
    }
  }

  static Future<File> writeVerified(Stream<List<int>> stream, Directory dir, String name,
      int expectedBytes, String expectedHash, void Function(double) progress) async {
    if (expectedBytes <= 0 || expectedBytes > maxPackageBytes ||
        !RegExp(r'^[a-fA-F0-9]{64}$').hasMatch(expectedHash) ||
        !UpdateService.validName(name)) throw const FormatException('安装包信息无效');
    await dir.create(recursive: true);
    final target = File('${dir.path}/$name');
    final part = File('${target.path}.${DateTime.now().microsecondsSinceEpoch}.part');
    final sink = part.openWrite();
    var count = 0;
    try {
      try {
        await for (final chunk in stream) {
          count += chunk.length;
          if (count > expectedBytes) throw const FormatException('安装包超过声明大小');
          sink.add(chunk);
          progress(count / expectedBytes);
        }
        await sink.flush();
      } finally { await sink.close(); }
      if (count != expectedBytes || (await sha256.bind(part.openRead()).first).toString() != expectedHash.toLowerCase()) {
        throw const FormatException('安装包完整性校验失败');
      }
      // A same-filesystem rename promotes only a fully verified package.
      return await part.rename(target.path);
    } finally { if (await part.exists()) await part.delete(); }
  }
}
