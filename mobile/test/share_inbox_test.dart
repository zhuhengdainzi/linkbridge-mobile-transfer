import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/share_inbox.dart';
import 'package:linkbridge/services/transfer_actions.dart';

void main(){
  TestWidgetsFlutterBinding.ensureInitialized();
  final messenger=TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
  tearDown(()=>messenger.setMockMethodCallHandler(ShareInbox.channel,null));
  test('native import drains staged files without sending; local document open passes only path',() async{
    messenger.setMockMethodCallHandler(ShareInbox.channel,(call)async{
      if(call.method=='take')return [{'path':'/tmp/share.pdf','name':'share.pdf'},{'path':3,'name':'bad'}];
      expect(call.method,'open');
      expect(call.arguments['path'],'/tmp/share.pdf');
      return true;
    });
    final files=await ShareInbox().take();
    expect(files.single.name,'share.pdf');
    expect(await TransferActions.openLocalFile(files.single.file.path),isTrue);
  });
}
