import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:linkbridge/main.dart';
import 'package:linkbridge/services/device_directory.dart';
import 'package:linkbridge/services/pairing.dart';
import 'package:linkbridge/services/relay_settings.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  testWidgets(
    'focused custom server dialog survives reverse route animation after save and cancel',
    (tester) async {
      final existing = SavedComputer(
        Pairing.parse(
          'linkbridge://192.168.1.10:17443?pin=${'a' * 64}&key=${'b' * 64}',
        ),
        '办公电脑',
      );
      FlutterSecureStorage.setMockInitialValues({
        DeviceDirectory.key: jsonEncode([existing.toJson()]),
      });
      await tester.pumpWidget(
        const LinkBridgeApp(autoCheckUpdates: false, autoConnect: false),
      );
      await tester.pumpAndSettle();
      await tester.tap(find.text('异地服务器：自动选择'));
      await tester.pumpAndSettle();
      await tester.tap(find.text('我的服务器'));
      await tester.pumpAndSettle();
      // Keep the editing field focused during the reverse animation, the phone
      // case where dismissing a dialog with a caller-owned controller was risky.
      await tester.enterText(
        find.byType(TextField),
        'wss://hengnuoan.cn/linkbridge',
      );
      await tester.pump();
      final controller = tester
          .widget<TextField>(find.byType(TextField))
          .controller!;
      await tester.tap(find.text('保存'));
      await tester.pump();
      await tester.pump(const Duration(milliseconds: 30));
      expect(
        find.descendant(
          of: find.byType(AlertDialog, skipOffstage: false),
          matching: find.byType(TextField, skipOffstage: false),
        ),
        findsOneWidget,
      );
      void listener() {}
      // The route is still mounted during its reverse animation. Its controller
      // must not already be disposed when the showDialog result resolves.
      expect(() => controller.addListener(listener), returnsNormally);
      controller.removeListener(listener);
      await tester.pumpAndSettle();
      expect(tester.takeException(), isNull);
      final stored = await RelaySettings.load(const FlutterSecureStorage());
      expect(stored.mode, RelayMode.custom);
      expect(stored.customOrigin.toString(), 'wss://hengnuoan.cn/linkbridge');
      expect(
        (await DeviceDirectory().load()).single.toJson(),
        existing.toJson(),
      );

      await tester.tap(find.text('异地服务器：我的服务器'));
      await tester.pumpAndSettle();
      await tester.enterText(find.byType(TextField), 'https://bad.example.com');
      await tester.tap(find.text('保存'));
      await tester.pumpAndSettle();
      expect(find.textContaining('请输入 wss://服务器域名'), findsOneWidget);
      final cancelController = tester
          .widget<TextField>(find.byType(TextField))
          .controller!;
      await tester.tap(find.text('取消'));
      await tester.pump();
      await tester.pump(const Duration(milliseconds: 30));
      expect(
        find.descendant(
          of: find.byType(AlertDialog, skipOffstage: false),
          matching: find.byType(TextField, skipOffstage: false),
        ),
        findsOneWidget,
      );
      expect(() => cancelController.addListener(listener), returnsNormally);
      cancelController.removeListener(listener);
      await tester.pumpAndSettle();
      expect(tester.takeException(), isNull);
      expect(await RelaySettings.load(const FlutterSecureStorage()), stored);
      await tester.pumpWidget(const SizedBox.shrink());
    },
  );
}
