import 'dart:convert';
import 'dart:io';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/location_card.dart';
import 'package:linkbridge/services/transfer_item.dart';
import 'package:linkbridge/services/transfer_progress.dart';
import 'package:linkbridge/widgets/chat_message.dart';
import 'package:linkbridge/widgets/location_viewer.dart';

String geo(num lon,num lat,{String name='青岛测试点',String type='Point'})=>jsonEncode({
  'type':'Feature','geometry':{'type':type,'coordinates':[lon,lat]},'properties':{'name':name},
});

Widget card(String name,FileTransferProgress p,{VoidCallback? onTap})=>MaterialApp(home:Scaffold(body:ChatMessage(
  item:TransferItem.pending('local-test',name,1000),progress:p,onOpen:onTap??(){},onMenu:(){},
)));

void main(){
  test('GeoJSON coordinates, names and route links are validated and encoded',(){
    final location=SharedLocation.parse(geo(120.12345678,36.1256789,name:'青岛 & / 测试'));
    expect(location.coordinates,'36.125679, 120.123457');
    expect(location.name,'青岛 & / 测试');
    expect(location.appleMaps().host,'maps.apple.com');
    expect(location.appleMaps().queryParameters['q'],location.name);
    expect(location.appleMaps(directions:true).queryParameters['daddr'],'36.1256789,120.12345678');
    expect(location.androidMap().scheme,'geo');
    expect(location.androidMap().queryParameters['q'],'36.1256789,120.12345678(青岛 & / 测试)');
    expect(location.googleMaps(directions:true).queryParameters['destination'],'36.1256789,120.12345678');
    expect(SharedLocation.parse(geo(120,36,name:'  \n  ')).name,'分享的位置');
    for(final invalid in ['{}','[1,2]',geo(181,36),geo(120,91),geo(120,36,type:'Polygon'),
      '{"type":"Feature","geometry":{"type":"Point","coordinates":["120",36]}}',
      geo(120,36,name:'x'*4096)]){
      expect(()=>SharedLocation.parse(invalid),throwsFormatException);
    }
  });
  test('read validated location from a local file without a network request',()async{
    final dir=await Directory.systemTemp.createTemp('location-card-test');
    addTearDown(()=>dir.delete(recursive:true));
    final file=await File('${dir.path}/point.geojson').writeAsString(geo(120,36));
    expect((await SharedLocation.read(file)).name,'青岛测试点');
    await file.writeAsString('a'*4097);
    await expectLater(SharedLocation.read(file),throwsFormatException);
  });
  testWidgets('media progress over preview, verification not completed; failure tap retries',(tester)async{
    var tapped=0;
    await tester.pumpWidget(card('photo.jpg',const FileTransferProgress('发送中',350,1000),onTap:()=>tapped++));
    expect(find.byKey(const ValueKey('media-transfer-ring')),findsOneWidget);
    expect(tester.widget<CircularProgressIndicator>(find.byType(CircularProgressIndicator)).value,.35);
    expect(find.text('35%'),findsOneWidget);
    expect(find.text('发送中 35%'),findsOneWidget);
    expect(find.byType(LinearProgressIndicator),findsNothing);
    await tester.pumpWidget(card('photo.jpg',const FileTransferProgress('等待校验',1000,1000,waiting:true)));
    expect(find.text('等待校验'),findsOneWidget);
    expect(find.text('100%'),findsNothing);
    expect(find.byType(CircularProgressIndicator),findsNothing);
    await tester.pumpWidget(card('photo.jpg',const FileTransferProgress('发送失败 · 点击重试',0,1000,failed:true),onTap:()=>tapped++));
    await tester.tap(find.text('发送失败 · 点击重试'));
    expect(tapped,1);
    await tester.pumpWidget(card('photo.jpg',const FileTransferProgress('已发送',1000,1000,complete:true)));
    expect(find.byKey(const ValueKey('media-transfer-ring')),findsNothing);
    expect(find.text('已发送'),findsOneWidget);
    expect(tester.takeException(),isNull);
  });
  testWidgets('file card distinguishes queued and verified receipt',(tester)async{
    await tester.pumpWidget(card('report.pdf',const FileTransferProgress('等待接收',0,1000,waiting:true)));
    expect(find.text('等待接收'),findsOneWidget);
    expect(find.byType(LinearProgressIndicator),findsNothing);
    await tester.pumpWidget(card('report.pdf',const FileTransferProgress('接收中',500,1000)));
    expect(find.text('接收中 50%'),findsOneWidget);
    expect(tester.widget<LinearProgressIndicator>(find.byType(LinearProgressIndicator)).value,.5);
    await tester.pumpWidget(card('report.pdf',const FileTransferProgress('已接收',1000,1000,complete:true)));
    expect(find.text('已接收'),findsOneWidget);
    expect(find.byType(LinearProgressIndicator),findsNothing);
  });
  testWidgets('location card opens an in-app detail page with offline readable coordinates',(tester)async{
    final location=SharedLocation.parse(geo(120,36));
    await tester.pumpWidget(MaterialApp(home:Scaffold(body:Builder(builder:(context)=>ChatMessage(
      item:TransferItem.pending('test-location','位置.geojson',200),onOpen:()=>Navigator.of(context).push(MaterialPageRoute(
        builder:(_)=>LocationViewer(location:location,file:File('/test/location.geojson')))),onMenu:(){},
    )))));
    expect(find.text('分享的位置'),findsOneWidget);
    await tester.tap(find.text('分享的位置'));
    await tester.pumpAndSettle();
    expect(find.text('位置详情'),findsOneWidget);
    expect(find.text('青岛测试点'),findsOneWidget);
    expect(find.text('36.000000, 120.000000'),findsOneWidget);
    expect(find.text('路线导航'),findsOneWidget);
    expect(find.text('在地图中打开'),findsOneWidget);
    expect(tester.takeException(),isNull);
  });
}
