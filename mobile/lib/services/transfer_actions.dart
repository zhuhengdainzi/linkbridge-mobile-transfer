import 'package:flutter/services.dart';
import 'package:flutter_file_dialog/flutter_file_dialog.dart';

class TransferActions {
  static Future<bool> openLocalFile(String path) async {
    try { return await const MethodChannel('linkbridge/share').invokeMethod<bool>('open',{'path':path})??false; }
    catch (_) { return false; }
  }

  static Future<bool> saveToFolder(String filePath) async {
    final result = await FlutterFileDialog.saveFile(
      params: SaveFileDialogParams(sourceFilePath: filePath),
    );
    return result != null;
  }

  static Future<void> copyText(String text) => Clipboard.setData(ClipboardData(text: text));
}
