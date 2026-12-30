import 'dart:async';
import 'dart:io';
import 'package:flutter/foundation.dart';
import 'package:video_player/video_player.dart';

/// One inline player per visible conversation; no player is created for each
/// message. A generation token prevents stale initialization from playing.
class VoicePlayback extends ChangeNotifier {
  VideoPlayerController? _controller;
  String? _id;
  int _generation=0;
  bool _closed=false;
  bool _loading=false;
  final Map<String,int> _durations={};
  String? get currentId=>_id;
  bool get loading=>_loading;
  bool get playing=>_controller?.value.isPlaying==true;
  double get fraction {
    final value=_controller?.value;
    if(value==null||value.duration.inMilliseconds<=0)return 0;
    return (value.position.inMilliseconds/value.duration.inMilliseconds).clamp(0.0,1.0);
  }
  int? duration(String id)=>_durations[id];
  void _notify(){if(!_closed)notifyListeners();}
  void _tick(){
    final v=_controller?.value;
    if(v!=null&&v.isInitialized&&_id!=null){
      _durations[_id!]=v.duration.inSeconds;
      if(v.isCompleted){ unawaited(stop()); return; }
    }
    _notify();
  }
  Future<bool> toggleIfCurrent(String id) async {
    if(_id!=id)return false;
    if(_loading){await stop();return true;}
    final c=_controller;
    if(c==null)return false;
    if(c.value.isPlaying)await stop();
    else {await c.play();_notify();}
    return true;
  }
  Future<void> play(String id,File file) async {
    if(_closed)return;
    final generation=++_generation;
    final previous=_controller;
    _controller=null;
    previous?.removeListener(_tick);
    _id=id;_loading=true;_notify();
    if(previous!=null){await previous.dispose();}
    if(_closed||generation!=_generation)return;
    final c=VideoPlayerController.file(file);
    _controller=c;
    try{
      await c.initialize();
      if(_closed||generation!=_generation)return;
      _durations[id]=c.value.duration.inSeconds;
      _loading=false;
      c.addListener(_tick);
      await c.play();
      _notify();
    }catch(_){
      if(generation!=_generation||_closed)return;
      await stop();
      rethrow;
    }
  }
  Future<void> stop() async {
    ++_generation;
    final c=_controller;
    _controller=null;_id=null;_loading=false;
    c?.removeListener(_tick);_notify();
    if(c!=null)await c.dispose();
  }
  @override void dispose(){
    _closed=true;
    unawaited(stop());
    super.dispose();
  }
}
