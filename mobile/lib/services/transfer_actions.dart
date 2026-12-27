import 'package:flutter/services.dart';
import 'package:flutter_file_dialog/flutter_file_dialog.dart';

class TransferActions {
  static Future<bool> openLocalFile(String path) async {
    try { return await const MethodChannel('linkbridge/share').invokeMethod<bool>('open',{'path':path})??false; }
    catch (_) { return false; }
  }

  /// Neither uploads nor selects a recipient: native share sheet lets the user choose.
  static Future<bool> shareFile(String path) async {
    return await const MethodChannel('linkbridge/share').invokeMethod<bool>('shareFile',{'path':path})??false;
  }

  static Future<bool> shareText(String text) async {
    return await const MethodChannel('linkbridge/share').invokeMethod<bool>('shareText',{'text':text})??false;
  }

  static Future<bool> saveToFolder(String filePath) async {
    final result = await FlutterFileDialog.saveFile(
      params: SaveFileDialogParams(sourceFilePath: filePath),
    );
    return result != null;
  }

  static Future<void> copyText(String text) => Clipboard.setData(ClipboardData(text: text));
}
