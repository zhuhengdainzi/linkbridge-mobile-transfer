import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/peer_connection_status.dart';
import 'package:linkbridge/widgets/connection_notice.dart';

void main() {
  test('first failure indicates checking; outage and recovery notify once', () {
    final state = PeerConnectionStatus();
    expect(state.label(),'未连接');
    expect(state.transition(PeerConnectionPhase.connecting),isNull);
    expect(state.label(),'正在连接');
    expect(state.transition(PeerConnectionPhase.online),isNull);
    expect(state.online,isTrue);
    expect(state.transition(PeerConnectionPhase.checking),isNull);
    expect(state.online,isFalse);
    expect(state.label(),'正在检测连接（1/2）');
    expect(state.transition(PeerConnectionPhase.online),isNull);
    state.transition(PeerConnectionPhase.checking);
    expect(state.transition(PeerConnectionPhase.offline),'电脑连接已断开，将自动重连');
    expect(state.label(retrying:true),'已离线 · 正在重连');
    expect(state.transition(PeerConnectionPhase.offline),isNull);
    expect(state.transition(PeerConnectionPhase.online),'电脑连接已恢复');
    expect(state.transition(PeerConnectionPhase.online),isNull);
    state.transition(PeerConnectionPhase.paused);
    expect(state.label(),'已断开');
    expect(state.transition(PeerConnectionPhase.offline),isNull);
  });

  testWidgets('centered notice is pointer transparent, replaces and expires in five seconds',(tester)async{
    final notice=ConnectionNotice();
    late BuildContext ctx;
    var pressed=0;
    await tester.pumpWidget(MaterialApp(home:Builder(builder:(context){
      ctx=context;
      return Scaffold(body:Center(child:TextButton(onPressed:()=>pressed++,child:const Text('操作'))));
    })));
    notice.show(ctx,'掉线提示');
    await tester.pump();
    expect(find.text('掉线提示'),findsOneWidget);
    final center=tester.getCenter(find.text('掉线提示'));
    expect(center.dx,closeTo(tester.view.physicalSize.width/tester.view.devicePixelRatio/2,1));
    expect(center.dy,closeTo(tester.view.physicalSize.height/tester.view.devicePixelRatio/2,1));
    await tester.tap(find.text('操作'));
    expect(pressed,1);
    await tester.pump(const Duration(seconds:2));
    notice.show(ctx,'掉线提示');
    await tester.pump(const Duration(seconds:2));
    expect(find.text('掉线提示'),findsOneWidget);
    await tester.pump(const Duration(seconds:1));
    expect(find.text('掉线提示'),findsNothing);
    notice.show(ctx,'掉线提示');
    await tester.pump();
    notice.show(ctx,'恢复提示');
    await tester.pump();
    expect(find.text('掉线提示'),findsNothing);
    expect(find.text('恢复提示'),findsOneWidget);
    await tester.pump(const Duration(milliseconds:4900));
    expect(find.text('恢复提示'),findsOneWidget);
    await tester.pump(const Duration(milliseconds:100));
    expect(find.text('恢复提示'),findsNothing);
    notice.clear();
  });
}
