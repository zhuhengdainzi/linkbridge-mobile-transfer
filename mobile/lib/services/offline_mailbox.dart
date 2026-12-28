import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'package:crypto/crypto.dart' as hash;
import 'package:cryptography/cryptography.dart';
import 'package:path_provider/path_provider.dart';

import 'local_attachment_store.dart';
import 'pairing.dart';
import 'relay_settings.dart';
import 'relay_tunnel.dart';
import 'transfer_item.dart';

const mailboxPartSize = 1024 * 1024;
final _idPattern = RegExp(r'^[a-f0-9]{32}$');
final _digestPattern = RegExp(r'^[a-f0-9]{64}$');

class MailboxException implements Exception {
  const MailboxException(this.status);
  final int status;
  @override
  String toString() => switch (status) {
    401 || 403 || 404 => '离线信箱未启用或尚未登记。请在新版电脑端重新激活自建服务器，然后手机连接一次电脑。',
    413 || 429 || 507 => '云端暂存空间不足或文件超过限制，已保留本地待发送记录。',
    409 => '离线记录冲突，请稍后同步，不要重复发送。',
    _ => '离线信箱暂时不可用，记录已保留。',
  };
}

/// Separated capabilities: the server sees only a per-peer bearer token and
/// ciphertext. The AES key never leaves the paired endpoints.
class MailboxCipher {
  MailboxCipher(this.room, this.peer, String pairingKey, String credential)
    : auth = hash.Hmac(hash.sha256, utf8.encode(pairingKey))
          .convert(utf8.encode('LinkBridge mailbox auth v1:$credential'))
          .toString(),
      _key = SecretKey(
        hash.Hmac(hash.sha256, utf8.encode(pairingKey))
            .convert(
              utf8.encode('LinkBridge mailbox encryption v1:$credential'),
            )
            .bytes,
      );
  final String room, peer, auth;
  final SecretKey _key;
  final _algorithm = AesGcm.with256bits();
  List<int> _aad(String dir, String id, int part) =>
      utf8.encode('LinkBridge offline v1:$room:$peer:$dir:$id:$part');
  Future<Uint8List> encrypt(
    String dir,
    String id,
    int part,
    List<int> plaintext,
  ) async {
    final box = await _algorithm.encrypt(
      plaintext,
      secretKey: _key,
      nonce: _algorithm.newNonce(),
      aad: _aad(dir, id, part),
    );
    return Uint8List.fromList([
      ...box.nonce,
      ...box.cipherText,
      ...box.mac.bytes,
    ]);
  }

  Future<Uint8List> decrypt(
    String dir,
    String id,
    int part,
    List<int> packet,
  ) async {
    if (packet.length < 28 || packet.length > mailboxPartSize + 28)
      throw const FormatException('无效的离线数据分片');
    final plain = await _algorithm.decrypt(
      SecretBox(
        packet.sublist(12, packet.length - 16),
        nonce: packet.sublist(0, 12),
        mac: Mac(packet.sublist(packet.length - 16)),
      ),
      secretKey: _key,
      aad: _aad(dir, id, part),
    );
    return Uint8List.fromList(plain);
  }
}

class MailboxManifest {
  MailboxManifest.fromJson(Map<String, dynamic> json)
    : id = json['id'] as String,
      parts = json['parts'] as int,
      totalBytes = json['totalBytes'] as int,
      committed = json['committed'] == true,
      acked = json['acked'] == true,
      received = (json['received'] as List).cast<int>().toSet(),
      createdAt = DateTime.parse(json['createdAt'] as String),
      expiresAt = DateTime.parse(json['expiresAt'] as String) {
    if (!_idPattern.hasMatch(id) ||
        parts < 1 ||
        parts > 513 ||
        totalBytes < 28 ||
        totalBytes > 513 * (mailboxPartSize + 28) ||
        received.any((n) => n < 0 || n >= parts)) {
      throw const FormatException('无效的离线消息清单');
    }
  }
  final String id;
  final int parts, totalBytes;
  final bool committed, acked;
  final Set<int> received;
  final DateTime createdAt, expiresAt;
}

class OfflineMailbox {
  OfflineMailbox(
    Uri origin,
    Pairing pairing,
    String credential, {
    HttpClient? client,
    bool allowLoopbackForTest = false,
  }) : cipher = MailboxCipher(
         RelayTunnel.room(pairing),
         hash.sha256.convert(utf8.encode(credential)).toString(),
         pairing.key,
         credential,
       ),
       _origin = origin,
       _client = client ?? HttpClient() {
    if (origin.host == Uri.parse(RelayTunnel.productionEndpoint).host ||
        (origin.scheme != 'wss' &&
            !(allowLoopbackForTest &&
                origin.scheme == 'ws' &&
                origin.host == '127.0.0.1')) ||
        origin.host.isEmpty ||
        origin.userInfo.isNotEmpty ||
        origin.hasQuery ||
        origin.hasFragment ||
        !['', '/', '/linkbridge', '/linkbridge/'].contains(origin.path)) {
      throw const FormatException('离线信箱只支持自建 WSS 中转');
    }
    _client.connectionTimeout = const Duration(seconds: 8);
    _client.idleTimeout = const Duration(seconds: 10);
  }
  final Uri _origin;
  final HttpClient _client;
  final MailboxCipher cipher;
  static Uri? customOrigin(RelaySettings settings) {
    final origin = settings.customOrigin;
    if (settings.mode == RelayMode.free ||
        origin == null ||
        origin.host == Uri.parse(RelayTunnel.productionEndpoint).host)
      return null;
    return origin;
  }

  static String freshId() {
    final random = Random.secure();
    return List.generate(
      16,
      (_) => random.nextInt(256).toRadixString(16).padLeft(2, '0'),
    ).join();
  }

  void close() => _client.close(force: true);
  Uri _uri(String tail) => _origin.replace(
    scheme: _origin.scheme == 'wss' ? 'https' : 'http',
    path:
        '${_origin.path.startsWith('/linkbridge') ? '/linkbridge' : ''}/v2/offline/${cipher.room}/peers/${cipher.peer}/$tail',
  );
  Future<Uint8List> _request(
    String method,
    String tail, {
    Object? json,
    List<int>? bytes,
    int max = 1024 * 1024 + 28,
  }) async {
    final request = await _client
        .openUrl(method, _uri(tail))
        .timeout(const Duration(seconds: 10));
    request.followRedirects = false;
    request.headers.set('Authorization', 'Bearer ${cipher.auth}');
    if (json != null) {
      bytes = utf8.encode(jsonEncode(json));
      request.headers.contentType = ContentType.json;
    } else if (bytes != null) {
      request.headers.contentType = ContentType.binary;
    }
    request.contentLength = bytes?.length ?? 0;
    try {
      if (bytes != null) request.add(bytes);
      final response = await request.close().timeout(
        const Duration(seconds: 35),
      );
      if (response.statusCode < 200 || response.statusCode >= 300) {
        // Do not surface URLs, capabilities or relay-generated response bodies.
        throw MailboxException(response.statusCode);
      }
      final result = BytesBuilder(copy: false);
      await for (final chunk in response.timeout(const Duration(seconds: 20))) {
        if (result.length + chunk.length > max)
          throw const FormatException('离线响应超过限制');
        result.add(chunk);
      }
      return result.takeBytes();
    } catch (_) {
      request.abort();
      rethrow;
    }
  }

  Future<dynamic> _json(String method, String tail, {Object? json}) async =>
      jsonDecode(utf8.decode(await _request(method, tail, json: json)));
  MailboxManifest _manifest(dynamic json) =>
      MailboxManifest.fromJson(Map<String, dynamic>.from(json as Map));
  Future<MailboxManifest?> status(String id) async {
    try {
      return _manifest(await _json('GET', 'p2h/$id'));
    } on MailboxException catch (e) {
      if (e.status == 404) return null;
      rethrow;
    }
  }

  Future<List<MailboxManifest>> list() async {
    final records = await _json('GET', 'h2p') as List;
    return records.map(_manifest).toList();
  }

  Future<void> upload(
    TransferItem item,
    File? file,
    void Function(int, int) progress,
  ) async {
    _validateItem(item, item.id, 'phone');
    if (item.kind == 'file' &&
        (file == null ||
            await file.length() != item.size ||
            (await hash.sha256.bind(file.openRead()).first).toString() !=
                item.sha256)) {
      throw const FormatException('待发送文件已丢失或改变');
    }
    final metadata = utf8.encode(jsonEncode(item.toJson()));
    if (metadata.length > mailboxPartSize)
      throw const FormatException('离线记录过大');
    final parts = 1 + (item.size + mailboxPartSize - 1) ~/ mailboxPartSize;
    final totalBytes = metadata.length + item.size + parts * 28;
    final existing = await status(item.id);
    final manifest =
        existing ??
        _manifest(
          await _json(
            'PUT',
            'p2h/${item.id}',
            json: {'parts': parts, 'totalBytes': totalBytes},
          ),
        );
    if (manifest.parts != parts || manifest.totalBytes != totalBytes)
      throw const MailboxException(409);
    if (manifest.committed) return;
    if (!manifest.received.contains(0)) {
      await _request(
        'PUT',
        'p2h/${item.id}/parts/0',
        bytes: await cipher.encrypt('p2h', item.id, 0, metadata),
      );
    }
    int sent = 0;
    if (file != null) {
      final input = await file.open();
      try {
        for (var i = 1; i < parts; i++) {
          final chunk = await input.read(
            min(mailboxPartSize, item.size - sent),
          );
          if (chunk.length != min(mailboxPartSize, item.size - sent))
            throw const FormatException('待发送文件已改变');
          if (!manifest.received.contains(i)) {
            await _request(
              'PUT',
              'p2h/${item.id}/parts/$i',
              bytes: await cipher.encrypt('p2h', item.id, i, chunk),
            );
          }
          sent += chunk.length;
          progress(sent, item.size);
        }
      } finally {
        await input.close();
      }
    }
    final committed = _manifest(await _json('POST', 'p2h/${item.id}/commit'));
    if (!committed.committed) throw const FormatException('云端未完成存储');
  }

  Future<TransferItem> metadata(MailboxManifest manifest) async {
    if (!manifest.committed) throw const FormatException('离线数据尚未完整上传');
    final packet = await _request('GET', 'h2p/${manifest.id}/parts/0');
    final plain = await cipher.decrypt('h2p', manifest.id, 0, packet);
    final item = TransferItem.fromJson(
      Map<String, dynamic>.from(jsonDecode(utf8.decode(plain)) as Map),
    );
    _validateItem(item, manifest.id, 'pc');
    final expectedParts =
        1 + (item.size + mailboxPartSize - 1) ~/ mailboxPartSize;
    if (manifest.parts != expectedParts ||
        manifest.totalBytes != plain.length + item.size + expectedParts * 28) {
      throw const FormatException('离线消息尺寸不符');
    }
    return item;
  }

  Future<File> receive(
    MailboxManifest manifest,
    TransferItem item,
    LocalAttachmentStore store,
    void Function(int, int) progress,
  ) async {
    _validateItem(item, manifest.id, 'pc');
    final cached = await store.findVerified(item);
    if (cached != null) return cached;
    final target = await store.target(item);
    await target.parent.create(recursive: true);
    final tmp = File('${target.path}.cloud.part');
    // Preserve only complete authenticated plaintext chunks in private storage.
    // A final SHA-256 check protects against interrupted writes/corrupt local
    // staging; the target is never exposed or acknowledged until verified.
    final expected = 1 + (item.size + mailboxPartSize - 1) ~/ mailboxPartSize;
    if (manifest.parts != expected || !manifest.committed)
      throw const FormatException('离线分片清单不符');
    var received = await tmp.exists() ? await tmp.length() : 0;
    if (received > item.size) received = 0;
    if (received != item.size)
      received = (received ~/ mailboxPartSize) * mailboxPartSize;
    final out = await tmp.open(mode: FileMode.append);
    try {
      await out.truncate(received);
      await out.setPosition(received);
      progress(received, item.size);
      final startPart = received == item.size
          ? manifest.parts
          : 1 + received ~/ mailboxPartSize;
      for (var i = startPart; i < manifest.parts; i++) {
        final packet = await _request('GET', 'h2p/${item.id}/parts/$i');
        final plain = await cipher.decrypt('h2p', item.id, i, packet);
        if (plain.length != min(mailboxPartSize, item.size - received)) {
          throw const FormatException('离线分片长度不符');
        }
        await out.writeFrom(plain);
        received += plain.length;
        await out.flush();
        progress(received, item.size);
      }
    } finally {
      await out.close();
    }
    if (!await store.matches(tmp, item)) {
      await tmp.delete();
      throw const FormatException('离线文件完整性校验失败，请重新接收');
    }
    return await tmp.rename(target.path);
  }

  Future<void> ack(String id) async {
    final manifest = _manifest(await _json('POST', 'h2p/$id/ack'));
    if (!manifest.acked) throw const FormatException('云端未确认接收回执');
  }

  static void _validateItem(
    TransferItem item,
    String expectedId,
    String direction,
  ) {
    if (!_idPattern.hasMatch(expectedId) ||
        item.id != expectedId ||
        item.direction != direction ||
        item.senderId != null ||
        item.senderName != null ||
        item.size < 0 ||
        item.size > LocalAttachmentStore.maxBytes) {
      throw const FormatException('无效的离线消息');
    }
    if (item.kind == 'text') {
      if (item.size != 0 ||
          item.sha256.isNotEmpty ||
          item.name.isNotEmpty ||
          item.text.trim().isEmpty ||
          item.text.length > 65536) {
        throw const FormatException('无效的离线文字');
      }
    } else if (item.kind == 'file') {
      if (!_digestPattern.hasMatch(item.sha256) ||
          item.name.isEmpty ||
          item.name.length > 240 ||
          item.text.isNotEmpty ||
          item.name.contains(RegExp(r'[\\/\x00-\x1f]')) ||
          item.name == '.' ||
          item.name == '..') {
        throw const FormatException('无效的离线文件');
      }
    } else {
      throw const FormatException('无效的离线消息类型');
    }
  }
}

/// Durable per-pair journal separate from capped display history. Outgoing
/// records are retained until confirmed by either endpoint; incoming metadata
/// is fsynced before ACK. Journal entries only disappear after seeing the same
/// stable ID in the authenticated direct server history.
class MailboxJournalEntry {
  MailboxJournalEntry(this.item, this.state, this.origin, {this.committedAt});
  final TransferItem item;
  final String state, origin;
  final DateTime? committedAt;
  Map<String, dynamic> toJson() => {
    'item': item.toJson(),
    'state': state,
    'origin': origin,
    'committedAt': committedAt?.toIso8601String(),
  };
  static MailboxJournalEntry fromJson(Map<String, dynamic> json) =>
      MailboxJournalEntry(
        TransferItem.fromJson(Map<String, dynamic>.from(json['item'] as Map)),
        json['state'] as String,
        json['origin'] as String,
        committedAt: json['committedAt'] == null
            ? null
            : DateTime.parse(json['committedAt'] as String),
      );
}

class MailboxJournal {
  MailboxJournal(this.peer, {Directory? directory}) : _directory = directory {
    if (!_digestPattern.hasMatch(peer)) throw ArgumentError('invalid peer');
  }
  final String peer;
  final Directory? _directory;
  Future<Directory> _root() async {
    final base = _directory ?? await getApplicationSupportDirectory();
    return Directory('${base.path}/LinkBridge/mailbox/$peer');
  }

  Future<List<MailboxJournalEntry>> load() async {
    final dir = await _root();
    if (!await dir.exists()) return [];
    final result = <MailboxJournalEntry>[];
    await for (final entity in dir.list(followLinks: false)) {
      if (entity is! File || !entity.path.endsWith('.json')) continue;
      try {
        final entry = MailboxJournalEntry.fromJson(
          Map<String, dynamic>.from(
            jsonDecode(await entity.readAsString()) as Map,
          ),
        );
        if (_idPattern.hasMatch(entry.item.id)) result.add(entry);
      } catch (_) {
        /* Preserve corrupt record for investigation, never ACK it. */
      }
    }
    return result;
  }

  Future<void> save(MailboxJournalEntry entry) async {
    if (!_idPattern.hasMatch(entry.item.id))
      throw ArgumentError('invalid record id');
    final dir = await _root();
    await dir.create(recursive: true);
    final file = File('${dir.path}/${entry.item.id}.json');
    final tmp = File('${file.path}.tmp');
    await tmp.writeAsString(jsonEncode(entry.toJson()), flush: true);
    await tmp.rename(file.path);
  }

  Future<void> remove(String id) async {
    if (!_idPattern.hasMatch(id)) throw ArgumentError('invalid record id');
    final file = File('${(await _root()).path}/$id.json');
    if (await file.exists()) await file.delete();
  }
}
