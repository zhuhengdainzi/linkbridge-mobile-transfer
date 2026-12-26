import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/main.dart';

void main() {
  testWidgets('home exposes scan and manual pairing', (tester) async {
    await tester.pumpWidget(const LinkBridgeApp(autoCheckUpdates: false));
    await tester.pump();
    expect(find.text('扫码连接'), findsOneWidget);
    expect(find.text('手动配对'), findsOneWidget);
    expect(find.text('传输记录'), findsOneWidget);
    expect(find.byTooltip('检查更新'), findsOneWidget);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('tap outside message input hides keyboard, attachment sheet has three sources', (tester) async {
    await tester.pumpWidget(const LinkBridgeApp(autoCheckUpdates: false));
    await tester.pump();
    final field = find.byType(TextField);
    await tester.tap(field);
    await tester.pump();
    expect(tester.widget<TextField>(field).focusNode!.hasFocus, isTrue);
    await tester.tap(find.text('传输记录'));
    await tester.pump();
    expect(tester.widget<TextField>(field).focusNode!.hasFocus, isFalse);
    expect(find.byTooltip('发送文本'), findsOneWidget);
    await tester.tap(find.byTooltip('添加附件'));
    await tester.pumpAndSettle();
    expect(find.text('拍照'), findsOneWidget);
    expect(find.text('相册照片'), findsOneWidget);
    expect(find.text('文件'), findsOneWidget);
    await tester.pumpWidget(const SizedBox.shrink());
  });
}
