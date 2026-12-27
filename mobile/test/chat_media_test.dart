import 'dart:convert';
import 'dart:typed_data';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/chat_extras.dart';
import 'package:linkbridge/services/link_service.dart';
import 'package:linkbridge/services/media_preview.dart';
import 'package:linkbridge/widgets/chat_message.dart';
import 'package:linkbridge/widgets/attachment_panel.dart';

TransferItem item(String name,{String direction='pc',String kind='file',String text='',int? duration})=>TransferItem.fromJson({
  'id':'0'*32,'kind':kind,'direction':direction,'text':text,'name':name,
  'sha256':'0'*64,'size':43*1024*1024,'time':'2026-12-26T00:00:00Z','durationSeconds':duration
});
void main(){
  test('media kinds, human file sizes, duration and vCard escaping',(){
    expect(MediaPreview.kind('photo.JPG'),ChatMediaKind.image);
    expect(MediaPreview.kind('clip.MOV'),ChatMediaKind.video);
    expect(MediaPreview.kind('record.m4a'),ChatMediaKind.audio);
    expect(MediaPreview.kind('x.apk'),ChatMediaKind.file);
    expect(MediaPreview.kind('位置.geojson'),ChatMediaKind.location);
    expect(MediaPreview.kind('名片.vcf'),ChatMediaKind.contact);
    expect(MediaPreview.sizeLabel(43*1048576),'43.0 MB');
    expect(MediaPreview.durationLabel(126),'2:06');
    expect(ChatExtras.vcardEscape('姓,名\n;'),r'姓\,名\n\;');
    expect(()=>ChatExtras.location(91,0),throwsFormatException);
  });
  testWidgets('white file card includes filename and size, tap opens; video shows play and duration',(t)async{
    bool opened=false;
    await t.pumpWidget(MaterialApp(home:Scaffold(body:ChatMessage(item:item('test-app.apk',direction:'phone'),onOpen:()=>opened=true,onMenu:(){}))));
    expect(find.text('test-app.apk'),findsOneWidget);expect(find.text('43.0 MB'),findsOneWidget);
    await t.tap(find.text('test-app.apk'));expect(opened,isTrue);
    final bytes=base64Decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/lU8AAAAASUVORK5CYII=');
    await t.pumpWidget(MaterialApp(home:Scaffold(body:ChatMessage(item:item('clip.mp4',duration:126),preview:Future<Uint8List?>.value(bytes),onOpen:(){},onMenu:(){}))));
    await t.pump();
    expect(find.byIcon(Icons.play_arrow_rounded),findsOneWidget);expect(find.text('2:06'),findsOneWidget);
    expect(t.takeException(),isNull);
  });
  test('group history and attachment scopes are distinct from private and other groups',(){
    final pin='a'*64;
    final a=LinkService.conversationKey(pin,'1'*32),b=LinkService.conversationKey(pin,'2'*32);
    expect(LinkService.conversationKey(pin,null),pin);
    expect(a.length,64);expect(a,isNot(b));expect(a,isNot(pin));
    expect(a,LinkService.conversationKey(pin,'1'*32));
  });
  testWidgets('incoming group message displays the original sender',(t)async{
    final data=item('',kind:'text',text:'共享消息').toJson();
    data['senderName']='手机甲';data['senderId']='a'*64;
    await t.pumpWidget(MaterialApp(home:Scaffold(body:ChatMessage(item:TransferItem.fromJson(data),onOpen:(){},onMenu:(){}))));
    expect(find.text('手机甲'),findsOneWidget);
    expect(find.text('共享消息'),findsOneWidget);
  });
  testWidgets('all attachment panel actions dispatch correct function',(t)async{
    ChatAction? selected;
    await t.pumpWidget(MaterialApp(home:Scaffold(body:AttachmentPanel(onAction:(a)=>selected=a))));
    for(final c in AttachmentPanel.choices){
      await t.tap(find.byKey(ValueKey('attachment-${c.$1.name}')));
      expect(selected,c.$1);
    }
  });
}
