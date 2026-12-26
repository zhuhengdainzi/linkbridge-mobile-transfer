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
}
