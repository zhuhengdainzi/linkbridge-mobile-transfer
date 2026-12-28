import 'dart:convert';
import 'dart:io';
import 'package:crypto/crypto.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/update_service.dart';
import 'package:linkbridge/services/update_download_service.dart';

const version='0.4.50',older='0.4.49';
const bytes=[1,2,3,4,5];
final digest=sha256.convert(bytes).toString();
List<Map<String,dynamic>> assets(bool mirror)=>UpdateService.names.map((platform){
  final name=UpdateService.versionedName(platform,version);
  return <String,dynamic>{'name':name,'browser_download_url':
    (mirror?UpdateService.mirrorAsset(version,name):UpdateService.githubAsset(version,name)).toString(),
    'digest':'sha256:$digest','size':bytes.length};
}).toList();
List<Map<String,dynamic>> feed(List<Map<String,dynamic>> a)=>[{'draft':false,'tag_name':'v$version-preview','assets':a}];

void main(){
  final mirror=feed(assets(true)),github=feed(assets(false));
  final platform=UpdateService.names[1];
  test('mirror accepts exactly pinned, bounded three-platform versioned releases',(){
    for(final p in UpdateService.names){
      final update=UpdateService.select(mirror,older,p,mirror:true)!;
      expect(update.version,version);
      expect(update.sha256,digest);
      expect(update.size,bytes.length);
      expect(UpdateService.isMirrorAsset(update,p),isTrue);
    }
    expect(UpdateService.select(mirror,version,platform,mirror:true),isNull);
    expect(()=>UpdateService.select([],older,platform,mirror:true),throwsFormatException);
    expect(()=>UpdateService.select(feed(assets(true).take(2).toList()),older,platform,mirror:true),throwsFormatException);
    final a=assets(true);
    expect(()=>UpdateService.select(feed([...a,a.first]),older,platform,mirror:true),throwsFormatException);
    for(final url in [
      'http://hengnuoan.cn/linkbridge/updates/v$version-preview/${a.first['name']}',
      a.first['browser_download_url'].toString().replaceFirst('hengnuoan.cn','evil.hengnuoan.cn'),
      a.first['browser_download_url'].toString().replaceFirst('hengnuoan.cn','user@hengnuoan.cn'),
      '${a.first['browser_download_url']}?query=bad',
      '${a.first['browser_download_url']}#fragment',
      a.first['browser_download_url'].toString().replaceFirst('/updates/','/other/'),
      a.first['browser_download_url'].toString().replaceFirst('v$version-preview','v0.4.51-preview'),
    ]){
      final bad=assets(true);bad.first['browser_download_url']=url;
      expect(()=>UpdateService.select(feed(bad),older,platform,mirror:true),throwsFormatException);
    }
    final big=assets(true);big.first['size']=UpdateService.maxPackageBytes+1;
    expect(()=>UpdateService.select(feed(big),older,platform,mirror:true),throwsFormatException);
    final hash=assets(true);hash.first['digest']='sha256:bad';
    expect(()=>UpdateService.select(feed(hash),older,platform,mirror:true),throwsFormatException);
  });

  test('complete mirror wins; unavailable or invalid mirror falls back raw then API',()async{
    final seen=<String>[];
    var result=await UpdateService.checkFeeds((url)async{seen.add(url);return mirror;},version,platform);
    expect(result,isNull);
    expect(seen,[UpdateService.mirrorFeed]);seen.clear();
    result=await UpdateService.checkFeeds((url)async{
      seen.add(url);return url==UpdateService.mirrorFeed?feed(assets(true).take(2).toList()):github;
    },older,platform);
    expect(UpdateService.isGithubAsset(result!,platform),isTrue);
    expect(seen,[UpdateService.mirrorFeed,UpdateService.rawFeed]);seen.clear();
    result=await UpdateService.checkFeeds((url)async{
      seen.add(url);if(url!=UpdateService.api)throw const SocketException('offline');return github;
    },older,platform);
    expect(UpdateService.isGithubAsset(result!,platform),isTrue);
    expect(seen,[UpdateService.mirrorFeed,UpdateService.rawFeed,UpdateService.api]);
  });

  test('mirror download failure uses original pinned GitHub URL and same verified digest; integrity failure never retries',()async{
    final update=UpdateService.select(mirror,older,platform,mirror:true)!;
    final dir=await Directory.systemTemp.createTemp('mirror-download-');
    addTearDown(()=>dir.delete(recursive:true));
    final seen=<Uri>[];
    final result=await UpdateDownloadService.downloadWithFallback(update,platform,(uri)async{
      seen.add(uri);
      if(uri.host=='hengnuoan.cn')throw const SocketException('offline');
      return UpdateDownloadService.writeVerified(Stream.value(bytes),dir,update.download.pathSegments.last,update.size,update.sha256,(_){});
    });
    expect(await result.readAsBytes(),bytes);
    expect(seen,[update.download,UpdateService.githubAsset(version,update.download.pathSegments.last)]);
    seen.clear();
    await expectLater(UpdateDownloadService.downloadWithFallback(update,platform,(uri)async{
      seen.add(uri);
      return UpdateDownloadService.writeVerified(Stream.value(List.filled(bytes.length,0)),dir,update.download.pathSegments.last,update.size,update.sha256,(_){});
    }),throwsFormatException);
    expect(seen,[update.download]);expect(await result.readAsBytes(),bytes);
    expect(UpdateDownloadService.isTrusted(Uri.parse('https://evil.githubusercontent.com/file')),isFalse);
    expect(UpdateDownloadService.isTrusted(Uri.parse('https://release-assets.githubusercontent.com/file#frag')),isFalse);
    expect(UpdateDownloadService.isTrusted(Uri.parse('https://release-assets.githubusercontent.com/file?token=abc')),isTrue);
  });

  test('wire-format compatibility with original GitHub manifest',(){
    expect(UpdateService.select(jsonDecode(jsonEncode(github)),older,platform)?.version,version);
  });
}
