import 'dart:async';
import 'dart:io';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/voice_playback.dart';
import 'package:linkbridge/services/transfer_item.dart';
import 'package:linkbridge/widgets/chat_message.dart';
// ignore: depend_on_referenced_packages
import 'package:video_player_platform_interface/video_player_platform_interface.dart';

class VoicePlatform extends VideoPlayerPlatform{
 int created=0,plays=0;
 final disposed=<int>[];
 final events=<int,StreamController<VideoEvent>>{};
 @override Future<void> init() async{}
 @override Future<int?> createWithOptions(VideoCreationOptions options)async=>++created;
 @override Stream<VideoEvent> videoEventsFor(int id){
 final c=StreamController<VideoEvent>.broadcast();
 c.onListen=()=>c.add(VideoEvent(eventType:VideoEventType.initialized,duration:const Duration(seconds:22),size:Size.zero));
 events[id]=c;return c.stream;
 }
 @override Future<void> dispose(int id) async{disposed.add(id);unawaited(events.remove(id)?.close());}
 @override Future<void> play(int id) async{plays++;}
 @override Future<void> pause(int id) async{}
 @override Future<void> setVolume(int id,double volume)async{}
 @override Future<void> setLooping(int id,bool looping)async{}
 @override Future<void> seekTo(int id,Duration position)async{}
 @override Future<void> setPlaybackSpeed(int id,double speed)async{}
 @override Future<void> setMixWithOthers(bool mix)async{}
 @override Future<Duration> getPosition(int id) async=>const Duration(seconds:5);
 @override Future<void> setAllowBackgroundPlayback(bool allow)async{}
}
TransferItem message(String id,String direction)=>TransferItem.fromJson({'id':id,'kind':'file','direction':direction,'text':'','name':'voice.m4a','sha256':'','size':100,'time':'2026-12-26T00:00:00Z'});
void main(){
 testWidgets('inline voice plays once, switches to second, then stops; remembers actual duration',(t)async{
  final original=VideoPlayerPlatform.instance;
  final platform=VoicePlatform();
  VideoPlayerPlatform.instance=platform;
  final voice=VoicePlayback();
  addTearDown(()=>VideoPlayerPlatform.instance=original);
  Future<void> tap(String id)async{if(!await voice.toggleIfCurrent(id))await voice.play(id,File('/voice.m4a'));}
  await t.pumpWidget(MaterialApp(home:Scaffold(body:Column(children:[
   ChatMessage(item:message('a','pc'),voice:voice,onOpen:()=>unawaited(tap('a')),onMenu:(){}),
   ChatMessage(item:message('b','phone'),voice:voice,onOpen:()=>unawaited(tap('b')),onMenu:(){}),
  ]))));
  expect(find.text('语音'),findsNWidgets(2));expect(find.text('voice.m4a'),findsNothing);
  await t.tap(find.text('语音').first);for(var i=0;i<8;i++){await t.pump(const Duration(milliseconds:150));await t.runAsync(()=>Future<void>.delayed(const Duration(milliseconds:20)));}
  expect(voice.currentId,'a');expect(platform.plays,1);expect(find.text('22″'),findsOneWidget);
  expect(find.byIcon(Icons.graphic_eq_rounded),findsOneWidget);
  await t.tap(find.text('语音'));for(var i=0;i<8;i++){await t.pump(const Duration(milliseconds:150));await t.runAsync(()=>Future<void>.delayed(const Duration(milliseconds:20)));}
  expect(voice.currentId,'b');expect(platform.plays,2);
  expect(platform.disposed,[1]);expect(find.text('22″'),findsNWidgets(2));
  await t.tap(find.text('22″').last);for(var i=0;i<8;i++){await t.pump(const Duration(milliseconds:150));await t.runAsync(()=>Future<void>.delayed(const Duration(milliseconds:20)));}
  expect(voice.currentId,isNull);expect(platform.disposed,[1,2]);
  await t.pumpWidget(const SizedBox.shrink());
  voice.dispose();
 });
}
