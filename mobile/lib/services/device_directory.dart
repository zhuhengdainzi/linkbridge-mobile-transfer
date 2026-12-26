import 'dart:convert';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'pairing.dart';

/// The pinned certificate identifies a computer, not the potentially changing IP or name.
class SavedComputer {
  final Pairing pairing;
  final String name;
  final String? alias;
  const SavedComputer(this.pairing, this.name, {this.alias});
  String get id => pairing.pin;
  String get displayName => alias?.trim().isNotEmpty == true ? alias! : name;
  Map<String,dynamic> toJson() => {'pairing':pairing.encoded,'name':name,'alias':alias};
  factory SavedComputer.fromJson(Map<String,dynamic> json) => SavedComputer(
    Pairing.parse(json['pairing'] as String), json['name'] as String? ?? '电脑',
    alias:json['alias'] as String?);
  SavedComputer updated(Pairing next,String nextName) => SavedComputer(next,nextName,alias:alias);
}

class DeviceDirectory {
  static const key='paired-computers-v2';
  final FlutterSecureStorage storage;
  DeviceDirectory({this.storage=const FlutterSecureStorage()});
  Future<void> _tail=Future.value();
  Future<List<SavedComputer>> load() async {
    final raw=await storage.read(key:key);
    if(raw!=null) {
      final records=<String,SavedComputer>{};
      for(final value in jsonDecode(raw) as List) {
        try {final record=SavedComputer.fromJson(Map<String,dynamic>.from(value as Map));records[record.id]=record;} catch (_) {}
      }
      return records.values.toList();
    }
    final legacy=await storage.read(key:'pairing');
    if(legacy==null)return [];
    final pairing=Pairing.parse(legacy);
    final result=[SavedComputer(pairing,'电脑 ${pairing.uri.host}')];
    await save(result); // Do not delete legacy credentials before successful migration.
    return result;
  }
  Future<void> save(List<SavedComputer> records) {
    final data=jsonEncode(records.map((r)=>r.toJson()).toList());
    final next=_tail.then((_)=>storage.write(key:key,value:data));
    _tail=next.then<void>((_) {},onError:(Object _,StackTrace __){});
    return next;
  }
}
