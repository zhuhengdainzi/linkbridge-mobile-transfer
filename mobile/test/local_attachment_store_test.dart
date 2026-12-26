import 'dart:io';
import 'package:crypto/crypto.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/local_attachment_store.dart';
import 'package:linkbridge/services/link_service.dart';

TransferItem item(String name,List<int> bytes,{String id='aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa',String direction='phone'}) =>
    TransferItem.fromJson({'id':id,'kind':'file','direction':direction,'text':'','name':name,
     'size':bytes.length,'sha256':sha256.convert(bytes).toString(),'time':DateTime.now().toIso8601String()});

void main(){
  late Directory root;
  setUp(()async{root=await Directory.systemTemp.createTemp('lb-local');});
  tearDown(()async{await root.delete(recursive:true);});
  test('sent image, video and generic file opens locally after picker source disappears and app restarts',()async{
    const bytes=[1,2,3,4];
    for(final name in ['photo.jpg','clip.mp4','report.pdf']){
      final source=await File('${root.path}/picker-$name').writeAsBytes(bytes);
      final record=item(name,bytes);
      final store=LocalAttachmentStore('a'*64,baseDirectory:root);
      final cached=await store.rememberSent(record,source);
      await source.delete();
      final restarted=LocalAttachmentStore('a'*64,baseDirectory:root);
      final opened=await restarted.resolve(record,()async=>throw StateError('No network should be used'));
      expect(opened.path,cached.path);
      expect(await opened.readAsBytes(),bytes);
    }
  });
  test('existing receive cache works offline; missing/corrupted cache downloads once; peer isolated',()async{
    const bytes=[1,2,3,4];
    final record=item('incoming.bin',bytes,direction:'pc');
    final a=LocalAttachmentStore('a'*64,baseDirectory:root),b=LocalAttachmentStore('b'*64,baseDirectory:root);
    int calls=0;
    Future<File> download()async{
      calls++;
      final f=await a.target(record);await f.parent.create(recursive:true);
      return f.writeAsBytes(bytes);
    }
    final f=await a.resolve(record,download);expect(calls,1);
    expect((await a.resolve(record,download)).path,f.path);expect(calls,1);
    expect(await b.findVerified(record),isNull);
    await f.writeAsBytes([0,0,0,0]);
    await a.resolve(record,download);expect(calls,2);
    await f.delete();await a.resolve(record,download);expect(calls,3);
  });
  test('wrong original cannot replace a verified cache and invalid traversal rejected',()async{
    final store=LocalAttachmentStore('c'*64,baseDirectory:root);
    final source=await File('${root.path}/src').writeAsBytes([1,2,3]);
    final record=item('test.bin',[1,2,3]);
    final cached=await store.rememberSent(record,source);
    await source.writeAsBytes([3,2,1]);
    expect((await store.rememberSent(record,source)).path,cached.path);
    final changed=item('new.bin',[1,2,3],id:'b'*32);
    await expectLater(store.rememberSent(changed,source),throwsFormatException);
    expect(await store.findVerified(changed),isNull);
    await expectLater(store.target(item('bad',[1],id:'../escape')),throwsFormatException);
  });
}
