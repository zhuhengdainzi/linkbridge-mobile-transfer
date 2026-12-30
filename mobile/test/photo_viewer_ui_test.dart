import 'dart:io';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/media_preview.dart';
import 'package:linkbridge/widgets/media_viewer.dart';

void main(){
  testWidgets('photo preview toggles chrome, double-tap zooms and exposes original-file actions',(tester)async{
    await tester.pumpWidget(MaterialApp(home:MediaViewer(file:File('assets/linkbridge.png'),name:'photo.png',kind:ChatMediaKind.image)));
    await tester.pump();
    expect(tester.widget<Scaffold>(find.byType(Scaffold)).backgroundColor,Colors.black);
    expect(find.byTooltip('更多操作'),findsOneWidget);
    final viewer=find.byType(InteractiveViewer);
    final center=tester.getCenter(viewer);
    await tester.tapAt(center);
    await tester.pump(const Duration(milliseconds:400));
    expect(find.byTooltip('更多操作'),findsNothing);
    await tester.tapAt(center);
    await tester.pump(const Duration(milliseconds:70));
    await tester.tapAt(center);
    await tester.pump(const Duration(milliseconds:400));
    final transform=tester.widget<InteractiveViewer>(viewer).transformationController!;
    expect(transform.value.getMaxScaleOnAxis(),closeTo(2.5,.01));
    await tester.tapAt(center);
    await tester.pump(const Duration(milliseconds:70));
    await tester.tapAt(center);
    await tester.pump(const Duration(milliseconds:400));
    expect(transform.value.getMaxScaleOnAxis(),closeTo(1,.01));
    await tester.longPressAt(center);
    await tester.pumpAndSettle();
    expect(find.text('转发到其他应用'),findsOneWidget);
    expect(find.text('保存原文件'),findsOneWidget);
    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();
    await tester.pumpWidget(const SizedBox.shrink());
  });
}
