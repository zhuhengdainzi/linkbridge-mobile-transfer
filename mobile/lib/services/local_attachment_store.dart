import 'dart:io';
import 'package:crypto/crypto.dart';
import 'package:path_provider/path_provider.dart';
import 'transfer_item.dart';

/// Persistent per-computer attachment storage shared by outgoing and incoming files.
class LocalAttachmentStore {
  final String peerId;
  final Future<Directory> Function() _base;
  static const maxBytes = 512 * 1024 * 1024;

  LocalAttachmentStore(this.peerId, {Directory? baseDirectory})
      : _base = (baseDirectory == null ? getApplicationDocumentsDirectory : (() async => baseDirectory)) {
    if (!RegExp(r'^[a-f0-9]{64}$').hasMatch(peerId)) {
      throw ArgumentError('invalid peer identity');
    }
  }

  Future<File> target(TransferItem item) async {
    if (item.kind != 'file' || item.size < 0 || item.size > maxBytes ||
        !RegExp(r'^[a-f0-9]{32}$').hasMatch(item.id) ||
        !RegExp(r'^[a-fA-F0-9]{64}$').hasMatch(item.sha256)) {
      throw const FormatException('文件信息不合法');
    }
    final safe = item.name.replaceAll(RegExp(r'[\\/:*?"<>|\x00-\x1f]'), '_').trim();
    if (safe.isEmpty || safe == '.' || safe == '..') throw const FormatException('文件名无效');
    final base = await _base();
    return File('${base.path}/LinkBridge/$peerId/${item.id}/$safe');
  }

  Future<bool> matches(File file, TransferItem item) async {
    try {
      return await file.exists() && await file.length() == item.size &&
          (await sha256.bind(file.openRead()).first).toString() == item.sha256.toLowerCase();
    } on FileSystemException { return false; }
  }

  Future<File?> findVerified(TransferItem item) async {
    final file = await target(item);
    return await matches(file, item) ? file : null;
  }

  /// Keep a verified copy, including files returned by ephemeral system pickers.
  /// A source change or interrupted copy cannot replace a valid cached attachment.
  Future<File> rememberSent(TransferItem item, File source) async {
    final file = await target(item);
    if (await matches(file, item)) return file;
    await file.parent.create(recursive: true);
    final part = File('${file.path}.${DateTime.now().microsecondsSinceEpoch}.part');
    try {
      await source.copy(part.path);
      if (!await matches(part, item)) throw const FormatException('本地文件已改变，无法缓存');
      return await part.rename(file.path);
    } finally { if (await part.exists()) await part.delete(); }
  }

  /// The remote closure is never evaluated on a verified local hit.
  Future<File> resolve(TransferItem item, Future<File> Function() download) async {
    return await findVerified(item) ?? await download();
  }
}
