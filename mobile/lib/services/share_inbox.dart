import 'dart:io';
import 'package:flutter/services.dart';
import 'attachment_picker.dart';

/// The platform provides only user-shared, app-owned copies. Nothing is sent
/// until the user explicitly chooses a remembered computer.
class ShareInbox {
  static const channel=MethodChannel('linkbridge/share');
  String? warning;
  Future<List<OutgoingAttachment>> take() async {
    try {
      final data=await channel.invokeMethod<List<dynamic>>('take')??[];
      warning=data.whereType<Map>().map((m)=>m["error"]).whereType<String>().firstOrNull;
      return parse(data);
    } on MissingPluginException { return []; }
  }
  static List<OutgoingAttachment> parse(List<dynamic> data) => data.whereType<Map>().where((x)=>
      x['path'] is String && x['name'] is String && (x['name'] as String).isNotEmpty).take(20)
      .map((x)=>OutgoingAttachment(File(x['path'] as String),x['name'] as String)).toList();
}
