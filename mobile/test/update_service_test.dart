import 'dart:convert';
import 'dart:io';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/update_service.dart';

void main() {
  final fixture = jsonDecode(File('../tests/update-fixture.json').readAsStringSync());
  test('numerical versions and complete releases only, even if unsorted', () {
    for (final name in UpdateService.names) {
      final result = UpdateService.select(fixture, '0.3.0', name);
      expect(result?.version, '0.3.10');
      expect(result?.download.toString(), '${UpdateService.repo}/releases/download/v0.3.10-preview/$name');
    }
  });
  test('no downgrade or equal offer, unsupported platforms ignored', () {
    expect(UpdateService.select(fixture, '0.3.10', UpdateService.names[1]), isNull);
    expect(UpdateService.select(fixture, '0.3.0', 'bad.exe'), isNull);
  });
  test('malformed payload fails safely', () {
    expect(() => UpdateService.select({}, '0.3.0', UpdateService.names[2]), throwsFormatException);
  });
}
