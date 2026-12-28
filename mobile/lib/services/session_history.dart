import 'dart:convert';
import 'dart:io';
import 'package:path_provider/path_provider.dart';
import 'link_service.dart';

/// Only local metadata; no pairing secrets or shared database. Per pinned identity.
class SessionHistory {
  final String id;
  SessionHistory(this.id) { if(!RegExp(r'^[a-f0-9]{64}$').hasMatch(id)) throw ArgumentError('invalid identity'); }
  Future<File> _file() async {
    final base=await getApplicationSupportDirectory();
    return File('${base.path}/LinkBridge/conversations/$id.json');
  }
  Future<List<TransferItem>> load() async {
    try {
      final file=await _file();
      if(!await file.exists()) return [];
      return (jsonDecode(await file.readAsString()) as List).map((x)=>TransferItem.fromJson(Map<String,dynamic>.from(x as Map))).toList();
    }catch(_){return [];}
  }
  Future<void> save(List<TransferItem> items) async {
    try{await saveVerified(items);}catch(_){}
  }
  Future<void> saveVerified(List<TransferItem> items) async {
      final file=await _file();await file.parent.create(recursive:true);
      final temp=File('${file.path}.tmp');
      await temp.writeAsString(jsonEncode(items.take(100).map((x)=>x.toJson()).toList()),flush:true);
      await temp.rename(file.path);
  }
}
