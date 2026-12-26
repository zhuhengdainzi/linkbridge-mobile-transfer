import 'dart:io';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/connection_router.dart';
import 'package:linkbridge/services/pairing.dart';
import 'package:linkbridge/services/local_attachment_store.dart';

void main(){
  final pa=Platform.environment['LINKBRIDGE_PEER_A'];
  final pb=Platform.environment['LINKBRIDGE_PEER_B'];
  test('two real HTTPS computers transfer independently and reconnect the correct identity',() async {
    HttpOverrides.global=null;
    final a=Pairing.parse(pa!),b=Pairing.parse(pb!);
    expect(a.pin,isNot(b.pin));
    final peers=await Future.wait([ConnectionRouter.connect(a,allowRelay:false),ConnectionRouter.connect(b,allowRelay:false)]);
    final dir=await Directory.systemTemp.createTemp('linkbridge-multi-test');
    try{
      final first=peers[0].service,second=peers[1].service;
      await Future.wait([first.sendText('only-A'),second.sendText('only-B')]);
      expect((await first.items()).any((x)=>x.text=='only-B'),isFalse);
      expect((await second.items()).any((x)=>x.text=='only-A'),isFalse);
      final one=await File('${dir.path}/a.bin').writeAsBytes(List.generate(1048576,(i)=>i%251));
      final two=await File('${dir.path}/b.bin').writeAsBytes(List.generate(1048576,(i)=>(i+75)%251));
      final progress=[<int>[],<int>[]];
      final sent=await Future.wait([first.sendFile(one,'a.bin',(n,t)=>progress[0].add(n)),second.sendFile(two,'b.bin',(n,t)=>progress[1].add(n))]);
      expect(progress[0].last,1048576);expect(progress[1].last,1048576);
      expect((await first.items()).any((x)=>x.id==sent[1].id),isFalse);
      expect((await second.items()).any((x)=>x.id==sent[0].id),isFalse);
      final incoming=await Future.wait([first.items(),second.items()]);
      final left=incoming[0].firstWhere((x)=>x.name=='pc-a.bin');
      final right=incoming[1].firstWhere((x)=>x.name=='pc-b.bin');
      final read=[<int>[],<int>[]];
      final received=await Future.wait([first.receiveFile(left,(n,t)=>read[0].add(n),baseDirectory:dir),second.receiveFile(right,(n,t)=>read[1].add(n),baseDirectory:dir)]);
      expect(received[0].path,contains(a.pin));expect(received[1].path,contains(b.pin));
      expect(await received[0].readAsBytes(),List.filled(262144,17));
      expect(await received[1].readAsBytes(),List.filled(262144,29));
      expect(read[0].last,262144);expect(read[1].last,262144);
      final store=LocalAttachmentStore(a.pin,baseDirectory:dir);
      await store.rememberSent(sent[0],one);
      await one.delete();
      expect((await store.resolve(sent[0],()async=>throw StateError('offline path must not connect'))).path,contains(a.pin));
      await first.deleteRecord(sent[0].id);
      expect((await first.items()).any((x)=>x.id==sent[0].id),isFalse);
      expect((await second.items()).any((x)=>x.id==sent[1].id),isTrue);
      await first.clearRecords();
      expect(await first.items(),isEmpty);
      expect((await second.items()).any((x)=>x.text=='only-B'),isTrue);
      await first.sendText('only-A');
      first.close();
      final reconnect=await ConnectionRouter.connect(a,allowRelay:false);
      try{expect((await reconnect.service.items()).any((x)=>x.text=='only-A'),isTrue);expect((await second.items()).any((x)=>x.text=='only-B'),isTrue);}finally{reconnect.service.close();}
    }finally{for(final peer in peers){peer.service.close();}await dir.delete(recursive:true);}
  },skip:pa==null||pb==null?'Requires two real hosts':false,timeout:const Timeout(Duration(minutes:2)));
}
