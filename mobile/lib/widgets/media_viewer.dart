import 'dart:io';
import 'package:flutter/material.dart';
import 'package:video_player/video_player.dart';
import '../services/media_preview.dart';
import '../services/transfer_actions.dart';

class MediaViewer extends StatefulWidget {
  const MediaViewer({super.key,required this.file,required this.name,required this.kind});
  final File file;
  final String name;
  final ChatMediaKind kind;
  @override State<MediaViewer> createState()=>_MediaViewerState();
}
class _MediaViewerState extends State<MediaViewer> {
  VideoPlayerController? _player;
  String? _error;
  @override void initState() {
    super.initState();
    if(widget.kind==ChatMediaKind.video||widget.kind==ChatMediaKind.audio) _load();
  }
  Future<void> _load() async {
    final p=VideoPlayerController.file(widget.file);
    _player=p;
    try {await p.initialize();if(!mounted)return;p.addListener(_tick);setState((){});await p.play();}
    catch(_){if(mounted)setState(()=>_error='此设备不支持该媒体格式，可保存后使用其他播放器。');}
  }
  void _tick(){if(mounted)setState((){});}
  @override void dispose(){_player?.removeListener(_tick);_player?.dispose();super.dispose();}
  Future<void> _save() async {
    try{final saved=await TransferActions.saveToFolder(widget.file.path);if(mounted&&saved)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('文件已保存')));}
    catch(_){if(mounted)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('保存失败')));}
  }
  Future<void> _share() async {
    try {
      await _player?.pause();
      final opened=await TransferActions.shareFile(widget.file.path);
      if(!opened&&mounted)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('无法打开分享菜单')));
    } catch (_) {
      if(mounted)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('分享失败，请保存原文件后重试')));
    }
  }
  @override Widget build(BuildContext context){
    final p=_player;final ready=p?.value.isInitialized??false;
    return Scaffold(backgroundColor:Colors.black,appBar:AppBar(backgroundColor:Colors.black,foregroundColor:Colors.white,title:Text(widget.name,maxLines:1,overflow:TextOverflow.ellipsis),
      actions:[IconButton(onPressed:_share,icon:const Icon(Icons.ios_share),tooltip:'转发到其他应用'),IconButton(onPressed:_save,icon:const Icon(Icons.download),tooltip:'保存原文件')]),
      body:SafeArea(child:widget.kind==ChatMediaKind.image?Center(child:InteractiveViewer(minScale:.5,maxScale:5,child:Image.file(widget.file,fit:BoxFit.contain,errorBuilder:(_,error,stack)=>const Text('无法预览该图片格式，可保存原文件',style:TextStyle(color:Colors.white))))):
        _error!=null?Center(child:Text(_error!,style:const TextStyle(color:Colors.white))):
        !ready?const Center(child:CircularProgressIndicator()):
        Column(children:[
          Expanded(child:Center(child:widget.kind==ChatMediaKind.video?AspectRatio(aspectRatio:p!.value.aspectRatio>0?p.value.aspectRatio:16/9,child:VideoPlayer(p)):
            const Icon(Icons.music_note_rounded,color:Colors.white,size:90))),
          VideoProgressIndicator(p!,allowScrubbing:true,padding:const EdgeInsets.all(16)),
          Row(mainAxisAlignment:MainAxisAlignment.center,children:[
            Text(MediaPreview.durationLabel(p.value.position.inSeconds),style:const TextStyle(color:Colors.white)),
            IconButton(onPressed:()=>p.value.isPlaying?p.pause():p.play(),icon:Icon(p.value.isPlaying?Icons.pause_circle_filled:Icons.play_circle_filled,size:44,color:Colors.white)),
            Text(MediaPreview.durationLabel(p.value.duration.inSeconds),style:const TextStyle(color:Colors.white)),
          ]),const SizedBox(height:16)
        ])));
  }
}
