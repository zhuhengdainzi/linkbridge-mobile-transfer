import 'package:flutter/material.dart';

enum ChatAction { photos, camera, location, favorites, contact, files, music, voice }

class AttachmentPanel extends StatelessWidget {
  const AttachmentPanel({super.key,required this.onAction});
  final ValueChanged<ChatAction> onAction;
  static const choices = <(ChatAction,IconData,String)>[
    (ChatAction.photos,Icons.photo_outlined,'照片'),
    (ChatAction.camera,Icons.camera_alt_outlined,'拍摄'),
    (ChatAction.location,Icons.location_on_outlined,'位置'),
    (ChatAction.favorites,Icons.star_border_rounded,'收藏'),
    (ChatAction.contact,Icons.person_outline,'个人名片'),
    (ChatAction.files,Icons.folder_outlined,'文件'),
    (ChatAction.music,Icons.music_note_outlined,'音乐'),
    (ChatAction.voice,Icons.mic_none,'语音'),
  ];
  @override
  Widget build(BuildContext context) => Container(
    color: const Color(0xFFF4F4F4),
    padding: const EdgeInsets.fromLTRB(12,16,12,20),
    child: GridView( gridDelegate:const SliverGridDelegateWithFixedCrossAxisCount(crossAxisCount:4,crossAxisSpacing:8,mainAxisSpacing:12,mainAxisExtent:84),
      shrinkWrap:true,physics:const NeverScrollableScrollPhysics(),
      children:[for(final c in choices) InkWell(
        key: ValueKey('attachment-${c.$1.name}'),onTap:()=>onAction(c.$1),
        borderRadius:BorderRadius.circular(13),
        child:Column(mainAxisAlignment:MainAxisAlignment.center,children:[
          Container(width:56,height:56,decoration:BoxDecoration(color:Colors.white,borderRadius:BorderRadius.circular(14)),
            child:Icon(c.$2,size:29,color:const Color(0xFF424242))),
          const SizedBox(height:7), Text(c.$3,style:const TextStyle(fontSize:12,color:Color(0xFF555555)))
        ]),
      )]));
}
