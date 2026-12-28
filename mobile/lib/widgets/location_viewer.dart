import 'dart:io';
import 'package:flutter/material.dart';
import '../services/location_card.dart';
import '../services/transfer_actions.dart';

/// Offline-friendly location details with a deliberate external map action.
/// The header is a location illustration, not fabricated cartographic imagery.
class LocationViewer extends StatelessWidget {
  const LocationViewer({super.key,required this.location,required this.file});
  final SharedLocation location;
  final File file;

  void _message(BuildContext context,String text){
    if(context.mounted)ScaffoldMessenger.of(context).showSnackBar(SnackBar(content:Text(text)));
  }
  Future<void> _map(BuildContext context,bool directions) async {
    if(!await location.openMap(directions:directions))_message(context,'无法打开地图应用，请复制坐标后手动导航。');
  }
  Future<void> _copy(BuildContext context) async {
    try{await TransferActions.copyText(location.coordinates);_message(context,'坐标已复制');}
    catch(_){_message(context,'复制失败，请长按坐标复制。');}
  }
  Future<void> _save(BuildContext context) async {
    try{if(await TransferActions.saveToFolder(file.path))_message(context,'原始位置文件已保存');}
    catch(_){_message(context,'保存位置文件失败');}
  }
  Future<void> _share(BuildContext context) async {
    try{if(!await TransferActions.shareFile(file.path))_message(context,'无法打开分享菜单');}
    catch(_){_message(context,'分享失败，可先保存原文件。');}
  }

  @override Widget build(BuildContext context)=>Scaffold(
    backgroundColor:const Color(0xFFF3F5F6),
    appBar:AppBar(title:const Text('位置详情'),backgroundColor:Colors.white,
      actions:[IconButton(onPressed:()=>_share(context),icon:const Icon(Icons.ios_share),tooltip:'转发位置文件'),
        IconButton(onPressed:()=>_save(context),icon:const Icon(Icons.download_outlined),tooltip:'保存位置文件')]),
    body:SafeArea(child:ListView(padding:const EdgeInsets.all(16),children:[
      Container(height:210,decoration:BoxDecoration(color:const Color(0xFFE3F2E8),borderRadius:BorderRadius.circular(16)),
        child:Center(child:Column(mainAxisSize:MainAxisSize.min,children:[
          Container(width:92,height:92,decoration:const BoxDecoration(color:Colors.white,shape:BoxShape.circle),
            child:const Icon(Icons.location_on_rounded,size:66,color:Color(0xFF159B57))),
          const SizedBox(height:14),const Text('位置坐标',style:TextStyle(color:Color(0xFF52745D),fontWeight:FontWeight.w600)),
          const SizedBox(height:4),const Text('离线可查看 · 地图需单独打开',style:TextStyle(color:Color(0xFF52745D),fontSize:12)),
        ]))),
      const SizedBox(height:16),
      Container(padding:const EdgeInsets.all(18),decoration:BoxDecoration(color:Colors.white,borderRadius:BorderRadius.circular(16)),
        child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
          Text(location.name,style:const TextStyle(fontSize:23,fontWeight:FontWeight.w600)),
          const SizedBox(height:12),
          const Text('经纬度（WGS84）',style:TextStyle(color:Color(0xFF687582),fontSize:12)),
          const SizedBox(height:7),
          SelectableText(location.coordinates,style:const TextStyle(fontSize:18,fontWeight:FontWeight.w500)),
          const SizedBox(height:5),
          const Text('纬度在前，经度在后',style:TextStyle(color:Color(0xFF687582),fontSize:12)),
          const SizedBox(height:10),
          TextButton.icon(onPressed:()=>_copy(context),icon:const Icon(Icons.copy_rounded,size:18),label:const Text('复制坐标')),
        ])),
      const SizedBox(height:16),
      FilledButton.icon(onPressed:()=>_map(context,true),icon:const Icon(Icons.directions),label:const Text('路线导航'),
        style:FilledButton.styleFrom(backgroundColor:const Color(0xFF159B57),padding:const EdgeInsets.symmetric(vertical:14))),
      const SizedBox(height:10),
      OutlinedButton.icon(onPressed:()=>_map(context,false),icon:const Icon(Icons.map_outlined),label:const Text('在地图中打开'),
        style:OutlinedButton.styleFrom(padding:const EdgeInsets.symmetric(vertical:14))),
      const SizedBox(height:12),
      const Text('打开地图或导航会将此位置交给系统地图应用。',textAlign:TextAlign.center,
        style:TextStyle(color:Color(0xFF687582),fontSize:12)),
    ])),
  );
}
