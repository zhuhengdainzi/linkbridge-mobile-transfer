import 'package:flutter/material.dart';
import '../services/transfer_progress.dart';

const _green=Color(0xFF159B57);
const _muted=Color(0xFF707780);

/// Compact file-row footer. Completed messages stay compact; only active
/// transfers reserve space for the determinate bar.
class TransferStatus extends StatelessWidget {
  const TransferStatus({super.key,required this.progress});
  final FileTransferProgress progress;

  @override Widget build(BuildContext context) {
    final p=progress;
    final color=p.failed?Colors.red.shade700:p.complete?_green:_muted;
    return Semantics(label:p.displayLabel,liveRegion:p.failed||p.complete,
      child:Column(crossAxisAlignment:CrossAxisAlignment.start,mainAxisSize:MainAxisSize.min,children:[
        if(p.inFlight)...[
          ClipRRect(borderRadius:BorderRadius.circular(3),child:LinearProgressIndicator(
            key:const ValueKey('file-transfer-bar'),value:p.fraction,minHeight:3,
            backgroundColor:const Color(0xFFE5E7EB),color:_green)),
          const SizedBox(height:5),
        ],
        Row(children:[
          if(p.failed||p.complete||p.waiting)...[
            Icon(p.failed?Icons.error_outline:p.complete?Icons.check_circle_outline:Icons.schedule,size:13,color:color),
            const SizedBox(width:4),
          ],
          Flexible(child:Text(p.displayLabel,style:TextStyle(color:color,fontSize:11,height:1.3),maxLines:2)),
        ]),
      ]));
  }
}

/// Image/video transfer status is placed over the preview itself rather than
/// expanding the media into a full-width file card.
class MediaTransferOverlay extends StatelessWidget {
  const MediaTransferOverlay({super.key,required this.progress});
  final FileTransferProgress progress;

  @override Widget build(BuildContext context) {
    final p=progress;
    return Positioned.fill(child:IgnorePointer(child:Semantics(label:p.displayLabel,liveRegion:p.failed,
      child:ColoredBox(color:Colors.black38,child:Center(child:
        p.failed?const Icon(Icons.error_outline,color:Colors.white,size:34):
        p.waiting?const Icon(Icons.schedule_rounded,color:Colors.white,size:30):
        SizedBox(width:48,height:48,child:Stack(alignment:Alignment.center,children:[
          SizedBox.expand(child:CircularProgressIndicator(key:const ValueKey('media-transfer-ring'),
            value:p.fraction,color:Colors.white,backgroundColor:Colors.white30,strokeWidth:2.5)),
          if(p.fraction!=null)Text(p.percent.trim(),style:const TextStyle(color:Colors.white,fontSize:12,fontWeight:FontWeight.w600)),
        ])),
      )))));
  }
}
