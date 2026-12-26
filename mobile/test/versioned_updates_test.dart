import 'dart:convert';
import 'dart:io';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/update_service.dart';
import 'package:linkbridge/services/update_download_service.dart';
import 'fixtures/update_service_v038.dart' as legacy;

void main(){
  final fixture=jsonDecode(File('../tests/versioned-update-fixture.json').readAsStringSync());
  test('0.3.8 updater retains working old aliases; new updater selects versioned packages',()async{
    final dir=await Directory.systemTemp.createTemp('lb-upgrade');
    try{
      for(int i=0;i<UpdateService.names.length;i++){
        final name=UpdateService.names[i];
        final old=legacy.UpdateService.select(fixture,'0.3.8',name)!;
        final newFile=UpdateService.select(fixture,'0.3.8',name)!;
        expect(old.download.pathSegments.last,name);
        expect(newFile.download.pathSegments.last,UpdateService.versionedName(name,'0.3.9'));
        expect(old.sha256,newFile.sha256);expect(old.size,newFile.size);
        final bytes=utf8.encode('package$i');
        final saved=await UpdateDownloadService.writeVerified(Stream.value(bytes),dir,newFile.download.pathSegments.last,newFile.size,newFile.sha256,(_){});
        expect(await saved.readAsBytes(),bytes);
      }
    }finally{await dir.delete(recursive:true);}
  });
}
