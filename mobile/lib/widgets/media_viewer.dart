import 'dart:async';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:video_player/video_player.dart';

import '../services/media_preview.dart';
import '../services/transfer_actions.dart';

class MediaViewer extends StatefulWidget {
  const MediaViewer({
    super.key,
    required this.file,
    required this.name,
    required this.kind,
  });
  final File file;
  final String name;
  final ChatMediaKind kind;
  @override
  State<MediaViewer> createState() => _MediaViewerState();
}

class _MediaViewerState extends State<MediaViewer> with WidgetsBindingObserver {
  VideoPlayerController? _player;
  String? _error;
  bool _fullscreen = false;
  bool _chrome = true;
  final _zoom = TransformationController();
  TapDownDetails? _doubleTap;
  void _zoomImage(){
    final point=_doubleTap?.localPosition;
    if(point==null)return;
    if(_zoom.value.getMaxScaleOnAxis()>1.01){_zoom.value=Matrix4.identity();}
    else {_zoom.value=Matrix4.identity()..translateByDouble(-point.dx*1.5,-point.dy*1.5,0,1)..scaleByDouble(2.5,2.5,1,1);}
  }
  void _back(){
    if(_fullscreen){_toggleFullscreen();return;}
    Navigator.of(context).maybePop();
  }
  Future<void> _more() async{
    await _player?.pause();
    if(!mounted)return;
    final action=await showModalBottomSheet<String>(context:context,builder:(context)=>SafeArea(child:Column(mainAxisSize:MainAxisSize.min,children:[
      ListTile(leading:const Icon(Icons.ios_share),title:const Text('转发到其他应用'),onTap:()=>Navigator.pop(context,'share')),
      ListTile(leading:const Icon(Icons.download),title:const Text('保存原文件'),onTap:()=>Navigator.pop(context,'save')),
      ListTile(title:const Center(child:Text('取消')),onTap:()=>Navigator.pop(context)),
    ])));
    if(!mounted)return;
    if(action=='share')await _share();if(action=='save')await _save();
  }
  // Serialize orientation changes. Even if the user exits during an async
  // landscape request, the last command restores the original app policy.
  static Future<void> _orientationChanges = Future<void>.value();

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    if (widget.kind == ChatMediaKind.video ||
        widget.kind == ChatMediaKind.audio) {
      unawaited(_load());
    }
  }

  Future<void> _load() async {
    final p = VideoPlayerController.file(widget.file);
    _player = p;
    try {
      await p.initialize();
      if (!mounted) return;
      p.addListener(_tick);
      setState(() {});
      await p.play();
    } catch (_) {
      if (mounted) setState(() => _error = '此设备不支持该媒体格式，可保存后使用其他播放器。');
    }
  }

  void _tick() {
    if (mounted) setState(() {});
  }

  void _requestOrientation(bool fullscreen) {
    _orientationChanges = _orientationChanges.then((_) async {
      try {
        // The main application does not lock orientation; restore [] on exit.
        await SystemChrome.setPreferredOrientations(
          fullscreen
              ? const [
                  DeviceOrientation.landscapeLeft,
                  DeviceOrientation.landscapeRight,
                ]
              : const <DeviceOrientation>[],
        );
      } catch (_) {
        // Some big screens disallow app-specific rotation. The expanded player
        // still uses the current screen and supports natural device rotation.
      }
    });
  }

  void _toggleFullscreen() {
    if (!mounted ||
        widget.kind != ChatMediaKind.video ||
        _player?.value.isInitialized != true)
      return;
    setState(() => _fullscreen = !_fullscreen);
    _requestOrientation(_fullscreen);
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if(state!=AppLifecycleState.resumed)unawaited(_player?.pause()??Future<void>.value());
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    if (_fullscreen) _requestOrientation(false);
    _zoom.dispose();
    _player?.removeListener(_tick);
    unawaited(_player?.dispose() ?? Future<void>.value());
    super.dispose();
  }

  Future<void> _save() async {
    try {
      final saved = await TransferActions.saveToFolder(widget.file.path);
      if (mounted && saved)
        ScaffoldMessenger.of(context)
            .showSnackBar(const SnackBar(content: Text('文件已保存')));
    } catch (_) {
      if (mounted)
        ScaffoldMessenger.of(context)
            .showSnackBar(const SnackBar(content: Text('保存失败')));
    }
  }

  Future<void> _share() async {
    try {
      await _player?.pause();
      if (!mounted) return;
      final opened = await TransferActions.shareFile(widget.file.path);
      if (!opened && mounted)
        ScaffoldMessenger.of(context)
            .showSnackBar(const SnackBar(content: Text('无法打开分享菜单')));
    } catch (_) {
      if (mounted)
        ScaffoldMessenger.of(context)
            .showSnackBar(const SnackBar(content: Text('分享失败，请保存原文件后重试')));
    }
  }

  Widget _controls(VideoPlayerController p) => Row(
    children:[
      IconButton(onPressed:()=>_playPause(p),icon:Icon(p.value.isPlaying?Icons.pause_rounded:Icons.play_arrow_rounded,color:Colors.white),tooltip:p.value.isPlaying?'暂停':'播放'),
      Text(MediaPreview.durationLabel(p.value.position.inSeconds),style:const TextStyle(color:Colors.white,fontSize:12)),
      Expanded(child:VideoProgressIndicator(p,allowScrubbing:true,padding:const EdgeInsets.symmetric(horizontal:10,vertical:14),
        colors:const VideoProgressColors(playedColor:Colors.white,bufferedColor:Colors.white38,backgroundColor:Colors.white24))),
      Text(MediaPreview.durationLabel(p.value.duration.inSeconds),style:const TextStyle(color:Colors.white,fontSize:12)),
      if(widget.kind==ChatMediaKind.video)IconButton(onPressed:_toggleFullscreen,
        icon:Icon(_fullscreen?Icons.fullscreen_exit:Icons.fullscreen,color:Colors.white),tooltip:_fullscreen?'退出横屏':'横屏全屏播放'),
    ],
  );
  Future<void> _playPause(VideoPlayerController p) async {
    if(p.value.isPlaying){await p.pause();return;}
    if(p.value.isCompleted)await p.seekTo(Duration.zero);
    await p.play();
  }
  @override
  Widget build(BuildContext context) {
    final p=_player;
    final ready=p?.value.isInitialized??false;
    final image=widget.kind==ChatMediaKind.image;
    return PopScope(
      canPop:!_fullscreen,
      onPopInvokedWithResult:(didPop,_){if(!didPop&&_fullscreen)_toggleFullscreen();},
      child:Scaffold(backgroundColor:Colors.black,
        body:SafeArea(child:Stack(fit:StackFit.expand,children:[
          if(image)
            GestureDetector(
              behavior:HitTestBehavior.opaque,
              onTap:()=>setState(()=>_chrome=!_chrome),
              onLongPress:_more,
              onDoubleTapDown:(details)=>_doubleTap=details,
              onDoubleTap:_zoomImage,
              child:InteractiveViewer(transformationController:_zoom,minScale:1,maxScale:5,child:Center(child:Image.file(widget.file,fit:BoxFit.contain,
                errorBuilder:(_,__,___)=>const Text('无法预览该图片格式，可保存原文件',style:TextStyle(color:Colors.white)))))),
          if(!image)
            GestureDetector(behavior:HitTestBehavior.opaque,onTap:()=>setState(()=>_chrome=!_chrome),child:Center(
              child:_error!=null?Padding(padding:const EdgeInsets.all(24),child:Text(_error!,textAlign:TextAlign.center,style:const TextStyle(color:Colors.white))):
                !ready?const CircularProgressIndicator(color:Colors.white):
                widget.kind==ChatMediaKind.video?AspectRatio(aspectRatio:p!.value.aspectRatio>0?p.value.aspectRatio:16/9,child:VideoPlayer(p)):
                const Icon(Icons.music_note_rounded,color:Colors.white,size:90))),
          if(!image&&ready&&!p!.value.isPlaying)
            Center(child:IconButton(onPressed:()=>_playPause(p),tooltip:'继续播放视频',
              icon:const Icon(Icons.play_circle_outline,size:66,color:Colors.white))),
          if(_chrome||_error!=null||!ready&&!image)
            Positioned(top:0,left:0,right:0,child:DecoratedBox(decoration:const BoxDecoration(gradient:LinearGradient(begin:Alignment.topCenter,end:Alignment.bottomCenter,colors:[Colors.black87,Colors.transparent])),
              child:Row(children:[
                IconButton(onPressed:_back,tooltip:'返回',icon:const Icon(Icons.arrow_back_ios_new,color:Colors.white,size:22)),
                const Spacer(),
                IconButton(onPressed:_more,tooltip:'更多操作',icon:const Icon(Icons.more_horiz_rounded,color:Colors.white,size:28)),
              ]))),
          if(_chrome)
            Positioned(bottom:0,left:0,right:0,child:DecoratedBox(decoration:const BoxDecoration(gradient:LinearGradient(begin:Alignment.bottomCenter,end:Alignment.topCenter,colors:[Colors.black87,Colors.transparent])),
              child:Padding(padding:const EdgeInsets.fromLTRB(12,12,12,8),child:image?Row(mainAxisAlignment:MainAxisAlignment.end,children:[
                IconButton(onPressed:_share,icon:const Icon(Icons.ios_share,color:Colors.white),tooltip:'转发到其他应用'),
                IconButton(onPressed:_save,icon:const Icon(Icons.download,color:Colors.white),tooltip:'保存原文件'),
              ]):ready?_controls(p!):const SizedBox.shrink()))),
        ]))),
    );
  }
}
