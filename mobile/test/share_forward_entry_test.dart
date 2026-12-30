import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'package:linkbridge/services/connection_router.dart';
import 'package:linkbridge/services/link_service.dart';
import 'package:crypto/crypto.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:linkbridge/main.dart';
import 'package:linkbridge/services/device_directory.dart';
import 'package:linkbridge/services/pairing.dart';
import 'package:linkbridge/services/share_inbox.dart';

final pc=SavedComputer(Pairing.parse('linkbridge://192.168.1.15:17443?pin=${'a'*64}&key=${'b'*64}'),'办公室电脑');
class SlowDirectory extends DeviceDirectory{
  final ready=Completer<List<SavedComputer>>();
  @override Future<List<SavedComputer>> load()=>ready.future;
}
class SlowPeer extends LinkService{
  SlowPeer():super(pc.pairing);
  final groupsReady=Completer<List<GroupInfo>>();
  final sent=<TransferItem>[];
  final sentBytes=<List<int>>[];
  @override Future<List<GroupInfo>> groups()=>groupsReady.future;
  @override Future<List<TransferItem>> items()async=>List.of(sent);
  @override Future<({String device,List<String> addresses})> healthDetails()async=>(device:pc.name,addresses:<String>[]);
  @override Future<TransferItem> sendFile(File file,String name,Progress progress,{String? itemId})async{
    final bytes=file.readAsBytesSync();sentBytes.add(bytes);
    final item=TransferItem.fromJson({'id':'1'*32,'kind':'file','direction':'phone','text':'','name':name,'sha256':sha256.convert(bytes).toString(),'size':bytes.length,'time':DateTime.now().toIso8601String()});
    sent.add(item);progress(bytes.length,bytes.length);return item;
  }
}
void main(){
  TestWidgetsFlutterBinding.ensureInitialized();
  final messenger=TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
  tearDown(()=>messenger.setMockMethodCallHandler(ShareInbox.channel,null));
  testWidgets('cold-start share delivered before remembered computers load still prompts',(tester)async{
    FlutterSecureStorage.setMockInitialValues({});
    final directory=SlowDirectory();
    bool delivered=false;
    messenger.setMockMethodCallHandler(ShareInbox.channel,(call)async{
      if(call.method=='take'&&!delivered){delivered=true;return [{'path':'/tmp/shared.pdf','name':'shared.pdf'}];}
      return [];
    });
    await tester.pumpWidget(LinkBridgeApp(autoCheckUpdates:false,autoConnect:false,directory:directory));
    await tester.pump();
    await messenger.handlePlatformMessage(ShareInbox.channel.name,const StandardMethodCodec().encodeMethodCall(const MethodCall('ready')),(_){});
    await tester.pump();
    expect(delivered,true);
    directory.ready.complete([pc]);
    await tester.pumpAndSettle();
    expect(find.text('分享 1 个文件到电脑'),findsOneWidget);
    await tester.tap(find.text('稍后发送'));
    await tester.pumpAndSettle();
    await tester.pumpWidget(const SizedBox.shrink());
  });
  testWidgets('select during reconnect and record sync sends identical bytes once to selected computer',(tester)async{
    final data=[1,2,3,4,5];
    final dir=Directory.systemTemp.createTempSync('linkbridge-share-');
    final file=File('${dir.path}/forward.pdf')..writeAsBytesSync(data);
    FlutterSecureStorage.setMockInitialValues({DeviceDirectory.key:jsonEncode([pc.toJson()])});
    final connectionReady=Completer<ConnectedPeer>();
    final service=SlowPeer();
    var delivered=false;var connects=0;
    messenger.setMockMethodCallHandler(ShareInbox.channel,(call)async{
      if(call.method=='take'&&!delivered){delivered=true;return [{'path':file.path,'name':'forward.pdf'}];}
      return [];
    });
    try{
      await tester.pumpWidget(LinkBridgeApp(autoCheckUpdates:false,connector:(pairing,{relayOrigins,phoneCredential}){
        connects++;return connectionReady.future;
      }));
      await tester.pump();await tester.pump(const Duration(milliseconds:500));
      expect(find.text('分享 1 个文件到电脑'),findsOneWidget);
      expect(connects,1);
      await tester.tap(find.text('办公室电脑').last);
      await tester.pump();await tester.pump(const Duration(milliseconds:500));
      expect(service.sent,isEmpty);
      connectionReady.complete(ConnectedPeer(service,pc.name,pc.pairing));
      await tester.pump();await tester.pump(const Duration(milliseconds:500));
      expect(service.sent,isEmpty);
      service.groupsReady.complete([]);
      // Flutter's widget clock drives the retry gate, while real file I/O
      // requires a real asynchronous turn.
      for(var i=0;i<15&&service.sent.isEmpty;i++){
        await tester.pump(const Duration(milliseconds:200));
        await tester.runAsync(()=>Future<void>.delayed(const Duration(milliseconds:20)));
      }
      await tester.pump();
      expect(service.sentBytes,[data]);
      expect(service.sent.single.name,'forward.pdf');
      await tester.pumpWidget(const SizedBox.shrink());
      await tester.pump(const Duration(seconds:1));
    }finally{dir.deleteSync(recursive:true);}
  });
  testWidgets('when imported file cannot start sending, pending share remains visible',(tester)async{
    FlutterSecureStorage.setMockInitialValues({DeviceDirectory.key:jsonEncode([pc.toJson()])});
    bool delivered=false;
    messenger.setMockMethodCallHandler(ShareInbox.channel,(call)async{
      if(call.method=='take'&&!delivered){delivered=true;return [{'path':'/tmp/shared.pdf','name':'shared.pdf'}];}
      return [];
    });
    await tester.pumpWidget(const LinkBridgeApp(autoCheckUpdates:false,autoConnect:false));
    await tester.pumpAndSettle();
    expect(find.text('分享 1 个文件到电脑'),findsOneWidget);
    await tester.tap(find.text('办公室电脑').last);
    await tester.pumpAndSettle();
    expect(find.text('待发送分享文件（1）'),findsOneWidget);
    await tester.pumpWidget(const SizedBox.shrink());
  });
}
