import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/transfer_actions.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  final messenger = TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
  const channel = MethodChannel('flutter_file_dialog');
  const share = MethodChannel('linkbridge/share');
  tearDown(() {
    messenger.setMockMethodCallHandler(share,null);
    messenger.setMockMethodCallHandler(channel, null);
    messenger.setMockMethodCallHandler(SystemChannels.platform, null);
  });
  test('save delegates the verified file to native folder picker', () async {
    messenger.setMockMethodCallHandler(channel, (call) async {
      expect(call.method, 'saveFile');
      expect(call.arguments['sourceFilePath'], '/tmp/received.bin');
      return 'content://selected/received.bin';
    });
    expect(await TransferActions.saveToFolder('/tmp/received.bin'), isTrue);
  });
  test('native save cancellation is not success', () async {
    messenger.setMockMethodCallHandler(channel, (_) async => null);
    expect(await TransferActions.saveToFolder('/tmp/received.bin'), isFalse);
  });
  test('file forwarding passes local original file to native share sheet', () async {
    messenger.setMockMethodCallHandler(share,(call) async {
      expect(call.method,'shareFile');
      expect(call.arguments,{'path':'/documents/LinkBridge/收到的照片.jpg'});
      return true;
    });
    expect(await TransferActions.shareFile('/documents/LinkBridge/收到的照片.jpg'),isTrue);
  });
  test('text forwarding preserves Unicode and cancellation is not success', () async {
    messenger.setMockMethodCallHandler(share,(call) async {
      expect(call.method,'shareText');
      expect(call.arguments,{'text':'中文 hello\n第二行'});
      return false;
    });
    expect(await TransferActions.shareText('中文 hello\n第二行'),isFalse);
  });
  test('copy preserves Unicode and line breaks', () async {
    const value = '中文 hello\n第二行';
    messenger.setMockMethodCallHandler(SystemChannels.platform, (call) async {
      expect(call.method, 'Clipboard.setData');
      expect(call.arguments['text'], value);
      return null;
    });
    await TransferActions.copyText(value);
  });
}
