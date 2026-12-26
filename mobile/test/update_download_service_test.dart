import 'dart:io';
import 'package:crypto/crypto.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/update_download_service.dart';
import 'package:linkbridge/services/update_service.dart';

void main() {
  const bytes = [1, 2, 3, 4, 5];
  final digest = sha256.convert(bytes).toString();
  final name = UpdateService.names[1];
  test('download validates and promotes only complete bytes, keeps existing verified file', () async {
    final dir = await Directory.systemTemp.createTemp('linkbridge-update-');
    try {
      final updates = <double>[];
      final file = await UpdateDownloadService.writeVerified(Stream.value(bytes), dir, name, bytes.length, digest, updates.add);
      expect(await file.readAsBytes(), bytes);
      expect(updates.last, 1);
      await expectLater(UpdateDownloadService.writeVerified(Stream.value(bytes), dir, name, bytes.length, List.filled(64,'0').join(), (_){ }), throwsFormatException);
      await expectLater(UpdateDownloadService.writeVerified(Stream.value(bytes.take(2).toList()), dir, name, bytes.length, digest, (_){ }), throwsFormatException);
      await expectLater(UpdateDownloadService.writeVerified(Stream.value(bytes), dir, name, 2, digest, (_){ }), throwsFormatException);
      expect(await file.readAsBytes(), bytes);
      expect(await dir.list().where((file) => file.path.endsWith('.part')).isEmpty, isTrue);
    } finally { await dir.delete(recursive: true); }
  });
  test('rejects untrusted redirect targets', () {
    expect(UpdateDownloadService.isTrusted(Uri.parse('http://github.com/file')), isFalse);
    expect(UpdateDownloadService.isTrusted(Uri.parse('https://github.com.example.org/file')), isFalse);
    expect(UpdateDownloadService.isTrusted(Uri.parse('https://release-assets.githubusercontent.com/file')), isTrue);
  });
}
