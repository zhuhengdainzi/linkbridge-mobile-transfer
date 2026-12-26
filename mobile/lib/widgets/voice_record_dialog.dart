import 'dart:io';
import 'package:flutter/material.dart';
import 'package:path_provider/path_provider.dart';
import 'package:record/record.dart';
import '../services/attachment_picker.dart';

class VoiceRecordDialog extends StatefulWidget {
  const VoiceRecordDialog({super.key});
  @override State<VoiceRecordDialog> createState()=>_VoiceRecordDialogState();
}
class _VoiceRecordDialogState extends State<VoiceRecordDialog> {
  AudioRecorder? _recorder;
  bool _recording=false,_busy=false,_keep=false;
  String? _path,_error;
  Future<void> _start() async {
    if(_busy)return; setState(()=>_busy=true);
    try {
      final r=AudioRecorder();_recorder=r;
      if(!await r.hasPermission()) throw const FormatException('请允许麦克风');
      final dir=await (await getTemporaryDirectory()).createTemp('linkbridge-voice-');
      _path='${dir.path}/语音-${DateTime.now().millisecondsSinceEpoch}.m4a';
      await r.start(const RecordConfig(encoder:AudioEncoder.aacLc),path:_path!);
      if(mounted)setState(()=>_recording=true);
    }catch(_){if(mounted)setState(()=>_error='无法录音，请检查麦克风权限');}
    finally{if(mounted)setState(()=>_busy=false);}
  }
  Future<void> _stop() async {
    if(_busy)return;setState(()=>_busy=true);
    try {
      final path=await _recorder?.stop();
      if(path==null||!await File(path).exists()) throw const FormatException('没有录音');
      if(mounted){_keep=true;Navigator.pop(context,OutgoingAttachment(File(path),File(path).uri.pathSegments.last));}
    }catch(_){if(mounted)setState(()=>_error='录音未保存');}
    finally{if(mounted)setState(()=>_busy=false);}
  }
  @override void dispose(){
    final r=_recorder;final path=_path;final keep=_keep;
    if(r!=null) () async {try{if(!keep)await r.cancel();}catch(_){}finally{await r.dispose();if(!keep&&path!=null){try{await File(path).delete();}catch(_){}}}}();
    super.dispose();
  }
  @override Widget build(BuildContext context)=>AlertDialog(title:const Text('语音消息'),
    content:Column(mainAxisSize:MainAxisSize.min,children:[
      Icon(_recording?Icons.mic:Icons.mic_none,size:48,color:_recording?Colors.red:Colors.green),
      Text(_error??(_recording?'正在录音…':'点击开始录音。录完确认发送。')),
    ]),actions:[TextButton(onPressed:_busy?null:()=>Navigator.pop(context),child:const Text('取消')),
      FilledButton(onPressed:_busy?null:_recording?_stop:_start,child:Text(_recording?'停止并发送':'开始录音'))]);
}
