import 'dart:typed_data';
import 'package:flutter/material.dart';
import '../services/link_service.dart';
import '../services/media_preview.dart';
import '../services/transfer_progress.dart';
import '../services/voice_playback.dart';
import 'transfer_status.dart';

class ChatMessage extends StatelessWidget {
  const ChatMessage({super.key,required this.item,required this.onOpen,required this.onMenu,
    this.preview,this.favorite=false,this.progress,this.voice});
  final TransferItem item;
  final Future<Uint8List?>? preview;
  final VoidCallback onOpen,onMenu;
  final bool favorite;
  final VoicePlayback? voice;
  final FileTransferProgress? progress;

  @override
  Widget build(BuildContext context) {
    final outgoing=item.direction=='phone';
    final text=item.kind!='file';
    final kind=text?ChatMediaKind.file:MediaPreview.kind(item.name);
    final media=kind==ChatMediaKind.image||kind==ChatMediaKind.video;
    final state=progress;
    final overlay=state!=null&&!state.complete;
    final w=MediaQuery.sizeOf(context).width;
    final icon=kind==ChatMediaKind.location?Icons.location_on_outlined:kind==ChatMediaKind.contact?Icons.contact_page_outlined:
      kind==ChatMediaKind.audio?Icons.audiotrack:Icons.insert_drive_file;
    final avatar=Container(width:38,height:38,decoration:BoxDecoration(color:outgoing?const Color(0xFFD6ECD2):const Color(0xFFDCE8F7),borderRadius:BorderRadius.circular(6)),
      child:Icon(outgoing?Icons.smartphone:Icons.computer,size:23,color:outgoing?const Color(0xFF3B7048):const Color(0xFF315A82)));
    Widget content;
    if(text) {
      content=Container(constraints:BoxConstraints(maxWidth:w*.68),padding:const EdgeInsets.symmetric(horizontal:13,vertical:10),
        decoration:BoxDecoration(color:outgoing?const Color(0xFF95EC69):Colors.white,borderRadius:BorderRadius.circular(7)),
        child:SelectableText(item.text,style:const TextStyle(fontSize:16,height:1.35,color:Color(0xFF181818)),
          contextMenuBuilder:(context,state)=>AdaptiveTextSelectionToolbar.buttonItems(
            anchors:state.contextMenuAnchors,buttonItems:[...state.contextMenuButtonItems,
              ContextMenuButtonItem(label:'收藏/更多',onPressed:(){ContextMenuController.removeAny();onMenu();})])));
    } else if(kind==ChatMediaKind.audio) {
      Widget audio() {
        final current=voice?.currentId==item.id;
        final duration=voice?.duration(item.id)??item.durationSeconds;
        final color=outgoing?const Color(0xFF95EC69):Colors.white;
        final width=(110.0+(duration??0).clamp(0,60)*1.6).clamp(94.0,w*.60);
        final active=current&&voice!.playing;
        final loading=current&&voice!.loading;
        return Column(crossAxisAlignment:outgoing?CrossAxisAlignment.end:CrossAxisAlignment.start,mainAxisSize:MainAxisSize.min,children:[
          Semantics(button:true,label:loading?'语音加载中':active?'停止播放语音':'播放语音',child:Container(width:width,padding:const EdgeInsets.symmetric(horizontal:13,vertical:11),
            decoration:BoxDecoration(color:color,borderRadius:BorderRadius.circular(7)),
            child:Row(mainAxisAlignment:outgoing?MainAxisAlignment.end:MainAxisAlignment.start,children:[
              if(outgoing)...[Text(duration==null?'语音':'${duration}″'),const SizedBox(width:9)],
              if(loading)const SizedBox(width:18,height:18,child:CircularProgressIndicator(strokeWidth:2))
              else Icon(active?Icons.graphic_eq_rounded:Icons.volume_up_rounded,size:24,color:const Color(0xFF202020)),
              if(!outgoing)...[const SizedBox(width:9),Text(duration==null?'语音':'${duration}″')],
            ]))),
          if(current&&voice!.playing)SizedBox(width:width,child:LinearProgressIndicator(value:voice!.fraction,minHeight:2,color:const Color(0xFF159B57))),
          if(state!=null&&!state.complete)SizedBox(width:width,child:TransferStatus(progress:state)),
        ]);
      }
      content=voice==null?audio():ListenableBuilder(listenable:voice!,builder:(_,__)=>audio());
    } else if(media) {
      content=ClipRRect(borderRadius:BorderRadius.circular(7),child:ConstrainedBox(
        constraints:BoxConstraints(maxWidth:w*.58,maxHeight:230,minWidth:116,minHeight:86),
        child:FutureBuilder<Uint8List?>(future:preview,builder:(context,snap) {
          final data=snap.data;
          return Stack(alignment:Alignment.center,children:[
            if(data!=null) Image.memory(data,fit:BoxFit.contain,errorBuilder:(_,error,stack)=>_placeholder(kind))
            else _placeholder(kind),
            if(kind==ChatMediaKind.video&&!overlay) ...[
              Container(width:44,height:44,decoration:BoxDecoration(color:Colors.black45,shape:BoxShape.circle,border:Border.all(color:Colors.white)),
                child:const Icon(Icons.play_arrow_rounded,color:Colors.white,size:28)),
              if(item.durationSeconds!=null) Positioned(bottom:6,right:8,child:Text(MediaPreview.durationLabel(item.durationSeconds!),
                style:const TextStyle(color:Colors.white,fontSize:12,shadows:[Shadow(color:Colors.black,blurRadius:4)]))),
            ],
            if(state!=null&&!state.complete)MediaTransferOverlay(progress:state),
          ]);
        })));
    } else {
      final location=kind==ChatMediaKind.location;
      content=Container(width:w*.65,padding:const EdgeInsets.all(12),decoration:BoxDecoration(color:Colors.white,borderRadius:BorderRadius.circular(7)),
        child:Column(crossAxisAlignment:CrossAxisAlignment.stretch,mainAxisSize:MainAxisSize.min,children:[
          Row(children:[
            Expanded(child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
              Text(location?'分享的位置':item.name,maxLines:2,overflow:TextOverflow.ellipsis,style:const TextStyle(fontSize:16,color:Color(0xFF252525))),
              const SizedBox(height:5),Text(location?'点击查看坐标与导航':MediaPreview.sizeLabel(item.size),style:const TextStyle(color:Color(0xFF888888),fontSize:13)),
            ])),const SizedBox(width:10),
            Container(width:48,height:57,decoration:BoxDecoration(color:location?const Color(0xFFE2F3E5):const Color(0xFFE7ECF4),borderRadius:BorderRadius.circular(6)),
              child:Icon(icon,color:location?const Color(0xFF159B57):const Color(0xFF59718C),size:31)),
          ]),
          if(state!=null)...[
            const SizedBox(height:8),
            TransferStatus(progress:state),
          ],
        ]));
    }
    if(text&&state!=null){
      content=Column(crossAxisAlignment:outgoing?CrossAxisAlignment.end:CrossAxisAlignment.start, mainAxisSize:MainAxisSize.min,children:[content,Padding(padding:const EdgeInsets.only(top:4),child:Text(state.displayLabel,style:TextStyle(fontSize:11,color:state.failed?Colors.red.shade700:const Color(0xFF707780))))]);
    }
    if(media&&state!=null){
      // A media thumbnail keeps its natural dimensions even while transferring.
      // The status/ retry hint is a single compact line under the preview.
      content=Column(crossAxisAlignment:outgoing?CrossAxisAlignment.end:CrossAxisAlignment.start,
        mainAxisSize:MainAxisSize.min,children:[content,
        Padding(padding:const EdgeInsets.only(top:4),child:Row(mainAxisSize:MainAxisSize.min,children:[
          if(state.failed||state.complete)...[
            Icon(state.failed?Icons.error_outline:Icons.check_circle_outline,
              size:13,color:state.failed?Colors.red.shade700:const Color(0xFF159B57)),
            const SizedBox(width:4),
          ],
          Flexible(child:Text(state.displayLabel,style:TextStyle(fontSize:11,color:state.failed?Colors.red.shade700:const Color(0xFF707780)),maxLines:2)),
        ])),
      ]);
    }
    final bubble=GestureDetector(onLongPress:onMenu,onTap:text?null:onOpen,child:item.senderName!=null&&!outgoing?Column(crossAxisAlignment:CrossAxisAlignment.start,mainAxisSize:MainAxisSize.min,children:[Text(item.senderName!,style:const TextStyle(fontSize:11,color:Color(0xFF64748B))),const SizedBox(height:3),content]):content);
    return Padding(padding:const EdgeInsets.symmetric(vertical:7),child:Row(
      mainAxisAlignment:outgoing?MainAxisAlignment.end:MainAxisAlignment.start,crossAxisAlignment:CrossAxisAlignment.start,
      children:outgoing?[if(favorite) const Icon(Icons.star,color:Colors.orange,size:16),Flexible(child:bubble),const SizedBox(width:9),avatar]:
        [avatar,const SizedBox(width:9),Flexible(child:bubble),if(favorite) const Icon(Icons.star,color:Colors.orange,size:16)]));
  }
  Widget _placeholder(ChatMediaKind kind)=>Container(width:180,height:116,color:const Color(0xFFDADFE3),alignment:Alignment.center,
    child:kind==ChatMediaKind.video?const SizedBox.shrink():const Icon(Icons.image_outlined,size:40,color:Colors.white));
}
