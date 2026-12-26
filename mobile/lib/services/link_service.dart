import 'dart:convert';
import 'dart:io';
import 'package:crypto/crypto.dart';
import 'package:path_provider/path_provider.dart';
import 'pairing.dart';
import 'relay_tunnel.dart';

typedef Progress = void Function(int transferred, int total);

class TransferItem {
  final String id, kind, direction, text, name, sha256;
  final int size;
  final DateTime time;
  TransferItem.fromJson(Map<String, dynamic> j)
      : id = j['id'] as String,
        kind = j['kind'] as String,
        direction = j['direction'] as String,
        text = j['text'] as String,
        name = j['name'] as String,
        sha256 = j['sha256'] as String,
        size = j['size'] as int,
        time = DateTime.parse(j['time'] as String);
}

class LinkService {
  static const maxBytes = 512 * 1024 * 1024;
  final Pairing pairing;
  final HttpClient _client = HttpClient(context: SecurityContext(withTrustedRoots: false));
  final RelayTunnel? relay;
  bool get isRelayed => relay != null;
  LinkService(this.pairing, {this.relay}) {
    _client.findProxy = (_) => 'DIRECT';
    _client.connectionTimeout = const Duration(seconds: 8);
    _client.idleTimeout = const Duration(seconds: 15);
    _client.badCertificateCallback = (cert, host, port) =>
        host == pairing.uri.host &&
        port == pairing.uri.port &&
        sha256.convert(cert.der).toString() == pairing.pin &&
        DateTime.now().isAfter(cert.startValidity) &&
        DateTime.now().isBefore(cert.endValidity);
  }
  void close() { _client.close(force: true); relay?.close(); }

  Future<HttpClientRequest> _request(String method, String route,
      {Map<String, String>? query}) async {
    final uri = pairing.uri.replace(path: route, queryParameters: query);
    final request = await _client.openUrl(method, uri).timeout(const Duration(seconds: 12));
    request.followRedirects = false;
    request.headers.set('Authorization', 'Bearer ${pairing.key}');
    return request;
  }

  Future<dynamic> _json(HttpClientRequest request) async {
    final response = await request.close().timeout(const Duration(seconds: 25));
    if (response.statusCode != 200) {
      await response.drain<void>();
      throw HttpException('电脑端返回 ${response.statusCode}');
    }
    final text = await utf8.decoder.bind(response).join().timeout(const Duration(seconds: 25));
    return jsonDecode(text);
  }

  Future<({String device, List<String> addresses})> healthDetails() async {
    final data = await _json(await _request('GET', '/api/health')) as Map<String, dynamic>;
    final addresses = data['addresses'];
    return (device: data['device'] as String, addresses: addresses is List ? addresses.whereType<String>().toList() : <String>[]);
  }

  Future<String> health() async => (await healthDetails()).device;

  Future<List<TransferItem>> items() async {
    final data = await _json(await _request('GET', '/api/items')) as List;
    return data.map((x) => TransferItem.fromJson(Map<String, dynamic>.from(x as Map))).toList();
  }

  Future<void> sendText(String text) async {
    if (text.trim().isEmpty || text.length > 65536) {
      throw const FormatException('文字不能为空或超过 65536 字符');
    }
    final bytes = utf8.encode(text);
    final request = await _request('POST', '/api/text');
    request.headers.contentType = ContentType.text;
    request.contentLength = bytes.length;
    request.add(bytes);
    await _json(request);
  }

  Future<void> sendFile(File file, String name, Progress progress) async {
    final length = await file.length();
    if (length > maxBytes) throw const FormatException('第一版文件上限 512 MB');
    final hash = await sha256.bind(file.openRead()).first;
    final request = await _request('POST', '/api/files', query: {'name': name});
    request.contentLength = length;
    request.headers.set('X-File-Sha256', hash.toString());
    request.headers.contentType = ContentType.binary;
    int sent = 0;
    try {
      await request.addStream(file.openRead().map((chunk) {
        sent += chunk.length;
        progress(sent, length);
        return chunk;
      }).timeout(const Duration(seconds: 30)));
      await _json(request);
    } catch (_) {
      request.abort();
      rethrow;
    }
  }

  Future<File> receiveFile(TransferItem item, Progress progress, {Directory? baseDirectory}) async {
    if (item.kind != 'file' || item.size < 0 || item.size > maxBytes ||
        !RegExp(r'^[0-9a-f]{32}$').hasMatch(item.id)) {
      throw const FormatException('文件信息不合法');
    }
    final safe = item.name.replaceAll(RegExp(r'[\\/:*?"<>|\x00-\x1f]'), '_').trim();
    if (safe.isEmpty || safe == '.' || safe == '..') throw const FormatException('文件名无效');
    final base = baseDirectory ?? await getApplicationDocumentsDirectory();
    final dir = Directory('${base.path}/LinkBridge/${item.id}');
    await dir.create(recursive: true);
    final target = File('${dir.path}/$safe');
    final temp = File('${target.path}.part');
    final request = await _request('GET', '/api/files/${item.id}');
    final response = await request.close().timeout(const Duration(seconds: 25));
    if (response.statusCode != 200) {
      await response.drain<void>();
      throw HttpException('下载失败：${response.statusCode}');
    }
    int received = 0;
    final sink = temp.openWrite();
    try {
      try {
        await for (final chunk in response.timeout(const Duration(seconds: 30))) {
          received += chunk.length;
          if (received > item.size) throw const FormatException('超过声明的文件大小');
          sink.add(chunk);
          progress(received, item.size);
        }
        await sink.flush();
      } finally {
        await sink.close();
      }
      if (received != item.size ||
          (await sha256.bind(temp.openRead()).first).toString() != item.sha256.toLowerCase()) {
        throw const FormatException('文件完整性校验失败');
      }
      if (await target.exists()) await target.delete();
      return await temp.rename(target.path);
    } finally {
      if (await temp.exists()) await temp.delete();
    }
  }
}
