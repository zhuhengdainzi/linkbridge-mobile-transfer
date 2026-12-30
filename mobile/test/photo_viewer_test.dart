import 'dart:convert';
import 'dart:io';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/media_preview.dart';
import 'package:linkbridge/widgets/media_viewer.dart';

void main(){
 testWidgets('photo preview has hideable controls, double-tap zoom and original actions',(t)async{
  final dir=Directory.systemTemp.createTempSync('linkbridge-photo-');
  final file=File('${dir.path}/image.png')..writeAsBytesSync(base64Decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/lU8AAAAASUVORK5CYII='));
  try{
    await t.pumpWidget(MaterialApp(home:MediaViewer(file:file,name:'image.png',kind:ChatMediaKind.image)));
    await t.pump();
    final viewer=find.byType(InteractiveViewer);
    expect(viewer,findsOneWidget);
    expect(find.byTooltip('保存原文件'),findsOneWidget);
    expect(find.byTooltip('转发到其他应用'),findsOneWidget);
    await t.tapAt(t.getCenter(viewer));await t.pump(const Duration(milliseconds:350));
    expect(find.byTooltip('保存原文件'),findsNothing);
    final at=t.getCenter(viewer);
    await t.tapAt(at);await t.pump(const Duration(milliseconds:50));await t.tapAt(at);await t.pump();
    final transform=t.widget<InteractiveViewer>(viewer).transformationController!;
    expect(transform.value.getMaxScaleOnAxis(),greaterThan(1.0));
    await t.tapAt(at);await t.pump(const Duration(milliseconds:50));await t.tapAt(at);await t.pump();
    expect(transform.value.getMaxScaleOnAxis(),1.0);
    await t.pump(const Duration(milliseconds:400));await t.pumpWidget(const SizedBox.shrink());await t.pump(const Duration(milliseconds:400));
  }finally{dir.deleteSync(recursive:true);}
 });
}
