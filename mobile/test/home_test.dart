import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/main.dart';

void main() {
  testWidgets('home exposes scan and manual pairing', (tester) async {
    await tester.pumpWidget(const LinkBridgeApp(autoCheckUpdates: false));
    await tester.pump();
    expect(find.text('扫码连接'), findsOneWidget);
    expect(find.text('手动配对'), findsOneWidget);
    expect(find.text('连接后开始互传'), findsOneWidget);
    expect(find.byTooltip('检查更新'), findsOneWidget);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  testWidgets('tap outside message input hides keyboard, plus panel has eight useful actions', (tester) async {
    await tester.pumpWidget(const LinkBridgeApp(autoCheckUpdates: false));
    await tester.pump();
    final field = find.byType(TextField);
    await tester.tap(field);
    await tester.pump();
    expect(tester.widget<TextField>(field).focusNode!.hasFocus, isTrue);
    await tester.tap(find.text('连接后开始互传'));
    await tester.pump();
    expect(tester.widget<TextField>(field).focusNode!.hasFocus, isFalse);
    await tester.enterText(field,'测试文字'); await tester.pump();
    expect(find.byTooltip('发送文本'), findsOneWidget);
    await tester.enterText(field,''); await tester.pump();
    await tester.tap(find.byTooltip('添加附件'));
    await tester.pumpAndSettle();
    for(final label in ['照片','拍摄','位置','收藏','个人名片','文件','音乐','语音']) {
      expect(find.text(label),findsOneWidget);
    }
    await tester.pumpWidget(const SizedBox.shrink());
  });
}
