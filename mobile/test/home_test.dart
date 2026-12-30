import 'dart:convert';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:linkbridge/main.dart';
import 'package:linkbridge/services/device_directory.dart';
import 'package:linkbridge/services/pairing.dart';
import 'package:linkbridge/services/link_service.dart';
import 'package:linkbridge/services/transfer_progress.dart';
import 'package:linkbridge/widgets/chat_message.dart';
import 'package:linkbridge/services/share_inbox.dart';
import 'package:linkbridge/services/relay_settings.dart';

String link(String a,String b,String host)=>'linkbridge://$host:17443?pin=${a*64}&key=${b*64}';
final a=SavedComputer(Pairing.parse(link('a','b','192.168.1.10')),'办公室电脑');
final b=SavedComputer(Pairing.parse(link('c','d','192.168.1.11')),'家里电脑');

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  test('legacy pairing migrates; duplicate computer uses pinned identity; next restart restores both',()async{
    FlutterSecureStorage.setMockInitialValues({'pairing':a.pairing.encoded});
    final directory=DeviceDirectory();
    final migrated=await directory.load();
    expect(migrated.single.id,a.id);
    await directory.save([a,b]);
    final restored=await directory.load();
    expect(restored.map((p)=>p.id),[a.id,b.id]);
    expect(restored.map((p)=>p.displayName),['办公室电脑','家里电脑']);
    expect(a.id,a.updated(a.pairing.withHost('192.168.2.9'),a.name).id);
  });

  testWidgets('directory exposes scan and manual pairing', (tester) async {
    FlutterSecureStorage.setMockInitialValues({});
    await tester.pumpWidget(const LinkBridgeApp(autoCheckUpdates:false,autoConnect:false));
    await tester.pumpAndSettle();
    expect(find.text('扫码添加电脑'),findsOneWidget);
    expect(find.text('手动配对'),findsOneWidget);
    expect(find.text('还没有配对电脑'),findsOneWidget);
    expect(find.byTooltip('检查更新'),findsOneWidget);
    await tester.tap(find.byTooltip('关于 LinkBridge'));
    await tester.pumpAndSettle();
    expect(find.text('版本 0.5.1'),findsOneWidget);
    expect(find.text('zhuhengdianzi@gmail.com'),findsOneWidget);
    expect(find.text('主要功能'),findsOneWidget);
    await tester.tap(find.text('关闭'));await tester.pumpAndSettle();
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('switch remote server persists without altering remembered devices',(tester)async{
    FlutterSecureStorage.setMockInitialValues({DeviceDirectory.key:jsonEncode([a.toJson(),b.toJson()])});
    await tester.pumpWidget(const LinkBridgeApp(autoCheckUpdates:false,autoConnect:false));
    await tester.pumpAndSettle();
    await tester.tap(find.text('异地服务器：自动选择'));await tester.pumpAndSettle();
    await tester.tap(find.text('我的服务器'));await tester.pumpAndSettle();
    await tester.enterText(find.byType(TextField),'wss://relay.example.com/linkbridge');
    await tester.tap(find.text('保存'));await tester.pumpAndSettle();
    expect(find.text('异地服务器：我的服务器'),findsOneWidget);
    final restored=await RelaySettings.load(const FlutterSecureStorage());
    expect(restored.origins.single.toString(),'wss://relay.example.com/linkbridge');
    expect((await DeviceDirectory().load()).map((p)=>p.id),[a.id,b.id]);
    await tester.tap(find.text('异地服务器：我的服务器'));await tester.pumpAndSettle();
    await tester.tap(find.text('免费 Cloudflare'));await tester.pumpAndSettle();
    await tester.tap(find.text('保存'));await tester.pumpAndSettle();
    expect(find.text('异地服务器：免费 Cloudflare'),findsOneWidget);
    final free=await RelaySettings.load(const FlutterSecureStorage());
    expect(free.origins.single.host,'linkbridge-relay.zhuhengdianzi.workers.dev');
    expect(free.customOrigin,restored.customOrigin);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('select two computers, independent drafts and preserved chat controls', (tester) async {
    FlutterSecureStorage.setMockInitialValues({DeviceDirectory.key:jsonEncode([a.toJson(),b.toJson()])});
    await tester.pumpWidget(const LinkBridgeApp(autoCheckUpdates:false,autoConnect:false));
    await tester.pumpAndSettle();
    expect(find.text('办公室电脑'),findsOneWidget);
    expect(find.text('家里电脑'),findsOneWidget);
    expect(find.text('未连接'),findsNWidgets(2));
    await tester.tap(find.text('办公室电脑'));await tester.pumpAndSettle();
    expect(find.byTooltip('返回电脑列表'),findsOneWidget);
    expect(find.text('未连接'),findsOneWidget);
    await tester.tap(find.byTooltip('清空记录'));await tester.pumpAndSettle();
    expect(find.text('清空当前会话记录？'),findsOneWidget);
    await tester.tap(find.text('取消'));await tester.pumpAndSettle();
    final field=find.byType(TextField);
    await tester.tap(field);await tester.pump();
    expect(tester.widget<TextField>(field).focusNode!.hasFocus,isTrue);
    await tester.tap(find.text('连接后开始互传'));await tester.pump();
    expect(tester.widget<TextField>(field).focusNode!.hasFocus,isFalse);
    await tester.enterText(field,'给办公室');await tester.pump();
    expect(find.byTooltip('发送文本'),findsOneWidget);
    await tester.tap(find.byTooltip('返回电脑列表'));await tester.pumpAndSettle();
    await tester.tap(find.text('家里电脑'));await tester.pumpAndSettle();
    expect(tester.widget<TextField>(field).controller!.text,isEmpty);
    await tester.tap(find.byTooltip('添加附件'));await tester.pumpAndSettle();
    for(final label in ['照片','拍摄','位置','收藏','个人名片','文件','音乐','语音']){
      expect(find.text(label),findsOneWidget);
    }
    await tester.tap(find.byTooltip('返回电脑列表'));await tester.pumpAndSettle();
    await tester.tap(find.text('办公室电脑'));await tester.pumpAndSettle();
    expect(tester.widget<TextField>(field).controller!.text,'给办公室');
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('system share requires a computer selection, cancel retains pending file',(tester)async{
    FlutterSecureStorage.setMockInitialValues({DeviceDirectory.key:jsonEncode([a.toJson(),b.toJson()])});
    final messenger=TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
    bool delivered=false;
    messenger.setMockMethodCallHandler(ShareInbox.channel,(call)async{
      if(call.method=='take'&&!delivered){delivered=true;return [{'path':'/tmp/shared.pdf','name':'shared.pdf'}];}
      return [];
    });
    try{
      await tester.pumpWidget(const LinkBridgeApp(autoCheckUpdates:false,autoConnect:false));
      await tester.pumpAndSettle();
      expect(find.text('分享 1 个文件到电脑'),findsOneWidget);
      expect(find.text('办公室电脑'),findsWidgets);
      expect(find.text('家里电脑'),findsWidgets);
      await tester.tap(find.text('稍后发送'));await tester.pumpAndSettle();
      expect(find.text('待发送分享文件（1）'),findsOneWidget);
      await tester.tap(find.byTooltip('取消分享'));await tester.pumpAndSettle();
      expect(find.text('待发送分享文件（1）'),findsNothing);
      await tester.pumpWidget(const SizedBox.shrink());
    }finally{messenger.setMockMethodCallHandler(ShareInbox.channel,null);}
  });

  testWidgets('file card has its own determinate transfer progress and failure state',(tester)async{
    final item=TransferItem.pending('local-test','data.bin',1000);
    Widget build(FileTransferProgress p)=>MaterialApp(home:Scaffold(body:ChatMessage(item:item,onOpen:(){},onMenu:(){},progress:p)));
    await tester.pumpWidget(build(const FileTransferProgress('发送中',400,1000)));
    expect(find.text('data.bin'),findsOneWidget);
    expect(find.text('发送中 40%'),findsOneWidget);
    expect(tester.widget<LinearProgressIndicator>(find.byType(LinearProgressIndicator)).value,.4);
    await tester.pumpWidget(build(const FileTransferProgress('发送失败 · 点击重试',0,1000,failed:true)));
    expect(find.textContaining('发送失败'),findsOneWidget);
    expect(find.byType(LinearProgressIndicator),findsNothing);
  });
}
