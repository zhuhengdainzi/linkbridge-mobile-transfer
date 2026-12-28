import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:crypto/crypto.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/local_attachment_store.dart';
import 'package:linkbridge/services/offline_mailbox.dart';
import 'package:linkbridge/services/pairing.dart';
import 'package:linkbridge/services/relay_settings.dart';
import 'package:linkbridge/services/relay_tunnel.dart';
import 'package:linkbridge/services/transfer_item.dart';

Uint8List unhex(String text) => Uint8List.fromList(
  List.generate(
    text.length ~/ 2,
    (i) => int.parse(text.substring(i * 2, i * 2 + 2), radix: 16),
  ),
);
TransferItem textItem(String dir, String text, {String? id}) =>
    TransferItem.fromJson({
      'id': id ?? OfflineMailbox.freshId(),
      'kind': 'text',
      'direction': dir,
      'text': text,
      'name': '',
      'sha256': '',
      'size': 0,
      'time': DateTime.now().toUtc().toIso8601String(),
    });
TransferItem fileItem(String dir, List<int> bytes, {String? id}) =>
    TransferItem.fromJson({
      'id': id ?? OfflineMailbox.freshId(),
      'kind': 'file',
      'direction': dir,
      'text': '',
      'name': '测试.bin',
      'sha256': sha256.convert(bytes).toString(),
      'size': bytes.length,
      'time': DateTime.now().toUtc().toIso8601String(),
    });
Pairing pairing(String key, String pin) =>
    Pairing.parse('linkbridge://127.0.0.1:17443?key=$key&pin=$pin');

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  test('independent known AES-GCM/HMAC vector and tamper rejection', () async {
    final vector = jsonDecode(
      File('test/offline_crypto_vector.json').readAsStringSync(),
    ) as Map;
    final p = pairing(vector['pairingKey'] as String, vector['pin'] as String);
    expect(RelayTunnel.room(p), vector['room']);
    expect(
      sha256.convert(utf8.encode(vector['credential'] as String)).toString(),
      vector['peer'],
    );
    final cipher = MailboxCipher(
      vector['room'] as String,
      vector['peer'] as String,
      p.key,
      vector['credential'] as String,
    );
    expect(cipher.auth, vector['auth']);
    final packet = unhex(vector['packet'] as String);
    final id = vector['id'] as String;
    final plain = unhex(vector['plaintext'] as String);
    expect(await cipher.decrypt('h2p', id, 0, packet), plain);
    final fresh = await cipher.encrypt('h2p', id, 0, plain);
    expect(await cipher.decrypt('h2p', id, 0, fresh), plain);
    expect(fresh, isNot(packet));
    await expectLater(cipher.decrypt('p2h', id, 0, packet), throwsA(anything));
    await expectLater(cipher.decrypt('h2p', id, 1, packet), throwsA(anything));
    packet[15] ^= 1;
    await expectLater(cipher.decrypt('h2p', id, 0, packet), throwsA(anything));
  });
  test(
    'journal durable independent per-pair and cached file verified',
    () async {
      final temp = await Directory.systemTemp.createTemp('linkbridge-mailbox-');
      try {
        final id = List.filled(64, 'a').join();
        final bytes = utf8.encode('离线文件');
        final item = fileItem('phone', bytes);
        final source = File('${temp.path}/source')..writeAsBytesSync(bytes);
        final cache = LocalAttachmentStore(id, baseDirectory: temp);
        await cache.rememberSent(item, source);
        final journal = MailboxJournal(id, directory: temp);
        await journal.save(
          MailboxJournalEntry(item, 'queued', 'wss://example.test/linkbridge'),
        );
        await source.delete();
        final loaded = await MailboxJournal(id, directory: temp).load();
        expect(loaded.single.item.id, item.id);
        expect(loaded.single.state, 'queued');
        expect(
          await (await cache.findVerified(loaded.single.item))!.readAsBytes(),
          bytes,
        );
        expect(
          await MailboxJournal(
            List.filled(64, 'b').join(),
            directory: temp,
          ).load(),
          isEmpty,
        );
        await journal.save(
          MailboxJournalEntry(
            item,
            'uploaded',
            'wss://example.test/linkbridge',
          ),
        );
        expect((await journal.load()).single.state, 'uploaded');
        await journal.remove(item.id);
        expect(await journal.load(), isEmpty);
      } finally {
        await temp.delete(recursive: true);
      }
    },
  );
  test('only explicitly configured custom relay is eligible', () {
    expect(OfflineMailbox.customOrigin(const RelaySettings()), isNull);
    expect(
      OfflineMailbox.customOrigin(
        RelaySettings(
          mode: RelayMode.free,
          customOrigin: Uri.parse('wss://example.test'),
        ),
      ),
      isNull,
    );
    expect(
      OfflineMailbox.customOrigin(
        RelaySettings(customOrigin: Uri.parse(RelayTunnel.productionEndpoint)),
      ),
      isNull,
    );
    expect(
      OfflineMailbox.customOrigin(
        RelaySettings(customOrigin: Uri.parse('wss://example.test/linkbridge')),
      )?.path,
      '/linkbridge',
    );
  });
  final originText = Platform.environment['LINKBRIDGE_OFFLINE_TEST_ORIGIN'];
  final enrollment = Platform.environment['LINKBRIDGE_OFFLINE_TEST_ENROLLMENT'];
  test(
    'live loopback selfhost: both directions, no PC running, resume and ACK',
    () async {
      HttpOverrides.global=null;
      final origin = Uri.parse(originText!);
      final code = enrollment!;
      expect(origin.scheme, 'ws');
      expect(origin.host, '127.0.0.1');
      final p = pairing(
        OfflineMailbox.freshId() + OfflineMailbox.freshId(),
        OfflineMailbox.freshId() + OfflineMailbox.freshId(),
      );
      final cred = OfflineMailbox.freshId() + OfflineMailbox.freshId();
      final room = RelayTunnel.room(p),
          peer = sha256.convert(utf8.encode(cred)).toString();
      final host = OfflineMailbox.freshId() + OfflineMailbox.freshId();
      final cipher = MailboxCipher(room, peer, p.key, cred);
      final client = HttpClient();
      final temp = await Directory.systemTemp.createTemp(
        'linkbridge-live-mailbox-',
      );
      final prefix = origin.path.startsWith('/linkbridge') ? '/linkbridge' : '';
      final root = '$prefix/v2/offline/$room';
      final base = '$root/peers/$peer';
      Future<Uint8List> request(
        String method,
        String path,
        String token, {
        Map<String, dynamic>? json,
        Uint8List? bytes,
        String? hostHeader,
      }) async {
        final req = await client.openUrl(
          method,
          origin.replace(scheme: 'http', path: path),
        );
        req.headers.set('Authorization', 'Bearer $token');
        if (hostHeader != null)
          req.headers.set('X-LinkBridge-Host', hostHeader);
        if (json != null) {
          bytes = Uint8List.fromList(utf8.encode(jsonEncode(json)));
          req.headers.contentType = ContentType.json;
        }
        if (bytes != null) {
          req.contentLength = bytes.length;
          req.add(bytes);
        } else {
          req.contentLength = 0;
        }
        final res = await req.close();
        final out = BytesBuilder();
        await for (final chunk in res) {
          out.add(chunk);
        }
        expect(
          res.statusCode,
          inInclusiveRange(200, 299),
          reason: '$method endpoint failure (synthetic test)',
        );
        return out.takeBytes();
      }

      OfflineMailbox? phone;
      try {
        await request('POST', '$prefix/v1/enroll/$room', code);
        await request('POST', '$root/host', code, hostHeader: host);
        await request('PUT', base, host, json: {'auth': cipher.auth});
        // PC uploads a message and file then ceases all application-side work.
        final payload = List<int>.generate(
          mailboxPartSize + 37,
          (n) => n % 251,
        );
        final incoming = [
          textItem('pc', '电脑在关机前上传的一句话'),
          fileItem('pc', payload),
        ];
        for (final item in incoming) {
          final meta = utf8.encode(jsonEncode(item.toJson()));
          final parts = <List<int>>[meta];
          if (item.kind == 'file') {
            for (var i = 0; i < payload.length; i += mailboxPartSize) {
              parts.add(
                payload.sublist(
                  i,
                  (i + mailboxPartSize).clamp(0, payload.length).toInt(),
                ),
              );
            }
          }
          final route = '$base/h2p/${item.id}';
          await request(
            'PUT',
            route,
            host,
            json: {
              'parts': parts.length,
              'totalBytes': parts.fold<int>(0, (n, p) => n + p.length + 28),
            },
          );
          for (var i = 0; i < parts.length; i++) {
            await request(
              'PUT',
              '$route/parts/$i',
              host,
              bytes: await cipher.encrypt('h2p', item.id, i, parts[i]),
            );
          }
          await request('POST', '$route/commit', host);
        }
        // No direct PC/HTTPS LinkService exists. Only mailbox is contacted.
        phone = OfflineMailbox(origin, p, cred, allowLoopbackForTest: true);
        final cache = LocalAttachmentStore(p.pin, baseDirectory: temp);
        final journal = MailboxJournal(p.pin, directory: temp);
        final manifests = await phone.list();
        expect(manifests.length, 2);
        for (final m in manifests) {
          final item = await phone.metadata(m);
          if (item.kind == 'file') {
            final target = await cache.target(item);
            await target.parent.create(recursive: true);
            // Simulate a previous interrupted receive after authenticated part 1.
            await File('${target.path}.cloud.part')
                .writeAsBytes(payload.sublist(0, mailboxPartSize), flush: true);
            final progress = <int>[];
            final file = await phone.receive(
              m,
              item,
              cache,
              (n, _) => progress.add(n),
            );
            expect(progress.first, mailboxPartSize);
            expect(await file.readAsBytes(), payload);
          }
          await journal.save(
            MailboxJournalEntry(item, 'received', origin.toString()),
          );
          await phone.ack(item.id);
        }
        expect(await phone.list(), isEmpty);
        phone.close();
        phone = OfflineMailbox(origin, p, cred, allowLoopbackForTest: true);
        expect((await journal.load()).length, 2);
        expect(await phone.list(), isEmpty);
        final text = textItem('phone', '手机离线文字');
        final file = fileItem('phone', payload);
        final source = File('${temp.path}/outgoing')..writeAsBytesSync(payload);
        // Simulate previous interrupted upload; same metadata and part 0 already persisted.
        final meta = utf8.encode(jsonEncode(file.toJson()));
        final route = '$base/p2h/${file.id}';
        await request(
          'PUT',
          route,
          cipher.auth,
          json: {
            'parts': 3,
            'totalBytes': meta.length + payload.length + 3 * 28,
          },
        );
        await request(
          'PUT',
          '$route/parts/0',
          cipher.auth,
          bytes: await cipher.encrypt('p2h', file.id, 0, meta),
        );
        await phone.upload(text, null, (n, total) {});
        await phone.upload(file, source, (n, total) {});
        await phone.upload(file, source, (n, total) {}); // same id no duplicate
        expect((await phone.status(file.id))?.committed, true);
        // PC restarts; host receives and acknowledges both stable IDs once.
        final hosted = jsonDecode(
          utf8.decode(await request('GET', '$base/p2h', host)),
        ) as List;
        expect(hosted.length, 2);
        for (final m in hosted) {
          final id = m['id'] as String;
          final route = '$base/p2h/$id';
          final plain = await cipher.decrypt(
            'p2h',
            id,
            0,
            await request('GET', '$route/parts/0', host),
          );
          final item = TransferItem.fromJson(
            Map<String, dynamic>.from(jsonDecode(utf8.decode(plain)) as Map),
          );
          expect(item.id, id);
          if (item.kind == 'file') {
            final received = BytesBuilder();
            for (var i = 1; i < (m['parts'] as int); i++) {
              received.add(
                await cipher.decrypt(
                  'p2h',
                  id,
                  i,
                  await request('GET', '$route/parts/$i', host),
                ),
              );
            }
            expect(sha256.convert(received.toBytes()).toString(), item.sha256);
          }
          await request('POST', '$route/ack', host);
          expect((await phone.status(id))?.acked, true);
        }
      } finally {
        phone?.close();
        try {
          await request('POST', '$prefix/v1/revoke/$room', code);
        } catch (_) {}
        client.close(force: true);
        await temp.delete(recursive: true);
      }
    },
    skip: originText == null || enrollment == null,
    timeout: const Timeout(Duration(minutes: 4)),
  );
}
