import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';
import 'package:crypto/crypto.dart';
import 'package:path_provider/path_provider.dart';
import 'pairing.dart';
import 'relay_tunnel.dart';

typedef Progress = void Function(int transferred, int total);

class TransferItem {
  final String id, kind, direction, text, name, sha256;
  final int size;
  final DateTime time;
  final String? previewSha256;
  final int? durationSeconds;
  TransferItem.pending(this.id,this.name,this.size)
      : kind='file',direction='phone',text='',sha256='',time=DateTime.now(),
        previewSha256=null,durationSeconds=null;
  Map<String,dynamic> toJson()=>{'id':id,'kind':kind,'direction':direction,'text':text,'name':name,'sha256':sha256,'size':size,'time':time.toIso8601String(),'previewSha256':previewSha256,'durationSeconds':durationSeconds};
  TransferItem.fromJson(Map<String, dynamic> j)
      : id = j['id'] as String,
        kind = j['kind'] as String,
        direction = j['direction'] as String,
        text = j['text'] as String,
        name = j['name'] as String,
        sha256 = j['sha256'] as String,
        size = j['size'] as int,
        time = DateTime.parse(j['time'] as String),
        previewSha256 = j['previewSha256'] as String?,
        durationSeconds = j['durationSeconds'] as int?;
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

  Future<TransferItem> sendFile(File file, String name, Progress progress) async {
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
      return TransferItem.fromJson(Map<String, dynamic>.from(await _json(request) as Map));
    } catch (_) {
      request.abort();
      rethrow;
    }
  }

  Future<void> sendPreview(TransferItem item, Uint8List bytes, int? duration) async {
    if (bytes.length > 512 * 1024 || bytes.isEmpty) return;
    final request = await _request('POST', '/api/items/${item.id}/preview',
      query: {if (duration != null) 'duration': duration.toString()});
    request.contentLength = bytes.length;
    request.headers.contentType = ContentType.binary;
    request.add(bytes);
    await _json(request);
  }

  Future<Uint8List?> receivePreview(TransferItem item) async {
    final digest = item.previewSha256;
    if (digest == null || !RegExp(r'^[0-9a-f]{64}$').hasMatch(digest)) return null;
    final req = await _request('GET','/api/items/${item.id}/preview');
    final response = await req.close().timeout(const Duration(seconds:12));
    if (response.statusCode != 200) { await response.drain<void>(); return null; }
    final data = BytesBuilder(copy:false);
    await for (final chunk in response.timeout(const Duration(seconds:12))) {
      if (data.length + chunk.length > 512*1024) { throw const FormatException('预览过大'); }
      data.add(chunk);
    }
    final bytes=data.takeBytes();
    if (sha256.convert(bytes).toString()!=digest) throw const FormatException('预览完整性校验失败');
    return bytes;
  }

  Future<void> _confirmReceived(TransferItem item) async {
    if(item.direction!='pc')return;
    try {
      final req=await _request('POST','/api/items/${item.id}/received');
      req.headers.set('X-File-Sha256',item.sha256);
      req.contentLength=0;
      await _json(req);
    }catch(_){/* Old hosts and interrupted receipts do not invalidate verified files. */}
  }

  Future<File> receiveFile(TransferItem item, Progress progress, {Directory? baseDirectory}) async {
    if (item.kind != 'file' || item.size < 0 || item.size > maxBytes ||
        !RegExp(r'^[0-9a-f]{32}$').hasMatch(item.id)) {
      throw const FormatException('文件信息不合法');
    }
    final safe = item.name.replaceAll(RegExp(r'[\\/:*?"<>|\x00-\x1f]'), '_').trim();
    if (safe.isEmpty || safe == '.' || safe == '..') throw const FormatException('文件名无效');
    final base = baseDirectory ?? await getApplicationDocumentsDirectory();
    final dir = Directory('${base.path}/LinkBridge/${pairing.pin}/${item.id}');
    await dir.create(recursive: true);
    final target = File('${dir.path}/$safe');
    if (await target.exists() && await target.length() == item.size &&
        (await sha256.bind(target.openRead()).first).toString() == item.sha256.toLowerCase()) {
      progress(item.size, item.size); await _confirmReceived(item); return target;
    }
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
      final result=await temp.rename(target.path); await _confirmReceived(item); return result;
    } finally {
      if (await temp.exists()) await temp.delete();
    }
  }
}
