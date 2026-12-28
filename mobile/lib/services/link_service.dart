import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';
import 'package:crypto/crypto.dart';
import 'local_attachment_store.dart';
import 'transfer_item.dart';
export 'transfer_item.dart';
import 'pairing.dart';
import 'relay_tunnel.dart';
import 'record_events.dart';

class GroupInfo {
  final String id, name;
  final int memberCount;
  GroupInfo.fromJson(Map<String,dynamic> j):id=j["id"] as String,name=j["name"] as String,memberCount=j["memberCount"] as int;
}

typedef Progress = void Function(int transferred, int total);

class LinkService {
  static const maxBytes = 512 * 1024 * 1024;
  final Pairing pairing;
  late final HttpClient _client;
  RecordEvents? _events;
  bool _supportsEvents = false;
  bool _supportsGroups = false;
  bool _supportsClientItemId = false;
  bool get supportsClientItemId=>_supportsClientItemId;
  String? groupId;
  static String conversationKey(String pin,String? group)=>group==null?pin:sha256.convert(utf8.encode("$pin:$group")).toString();
  bool _closed = false;
  DateTime _nextEventAttempt = DateTime.fromMillisecondsSinceEpoch(0);
  bool get eventsHealthy => _events?.healthy == true;
  final RelayTunnel? relay;
  final String? phoneCredential;
  bool get isRelayed => relay != null;
  LinkService(this.pairing, {this.relay,this.phoneCredential}) {
    _client = _newClient();
  }
  HttpClient _newClient() {
    final client = HttpClient(context: SecurityContext(withTrustedRoots: false));
    client.findProxy = (_) => 'DIRECT';
    client.connectionTimeout = const Duration(seconds: 8);
    client.idleTimeout = const Duration(seconds: 15);
    client.badCertificateCallback = (cert, host, port) =>
        host == pairing.uri.host &&
        port == pairing.uri.port &&
        sha256.convert(cert.der).toString() == pairing.pin &&
        DateTime.now().isAfter(cert.startValidity) &&
        DateTime.now().isBefore(cert.endValidity);
    return client;
  }
  void startEvents(void Function() invalidate) {
    if (_closed || !_supportsEvents || phoneCredential == null ||
      (_events != null && !_events!.finished) || DateTime.now().isBefore(_nextEventAttempt)) return;
    _nextEventAttempt = DateTime.now().add(const Duration(seconds: 30));
    final events = RecordEvents(_newClient(), pairing.uri.replace(scheme: 'wss', path: '/api/events'),
      {'Authorization': 'Bearer ${pairing.key}', 'X-LinkBridge-Phone': phoneCredential!, 'X-LinkBridge-Platform': Platform.operatingSystem}, invalidate);
    _events = events;
    unawaited(events.run());
  }
  void stopEvents() { _events?.stop(); _events = null; _nextEventAttempt = DateTime.fromMillisecondsSinceEpoch(0); }
  void close() { _closed = true; stopEvents(); _client.close(force: true); relay?.close(); }

  Future<HttpClientRequest> _request(String method, String route,
      {Map<String, String>? query}) async {
    final uri = pairing.uri.replace(path: route, queryParameters: query);
    final request = await _client.openUrl(method, uri).timeout(const Duration(seconds: 12));
    request.followRedirects = false;
    // Idle HTTPS keep-alive streams must not consume scarce remote relay slots.
    if (isRelayed) request.persistentConnection = false;
    request.headers.set('Authorization', 'Bearer ${pairing.key}');
    if(phoneCredential!=null){request.headers.set('X-LinkBridge-Phone',phoneCredential!);request.headers.set('X-LinkBridge-Platform',Platform.operatingSystem);}
    if(groupId!=null && route!="/api/health" && route!="/api/groups")request.headers.set("X-LinkBridge-Group",groupId!);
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
    _supportsEvents = data['recordEvents'] == true;
    _supportsGroups = data['groupChats'] == true;
    _supportsClientItemId = data['clientItemId'] == true;
    final addresses = data['addresses'];
    return (device: data['device'] as String, addresses: addresses is List ? addresses.whereType<String>().toList() : <String>[]);
  }

  Future<String> health() async => (await healthDetails()).device;

  Future<List<GroupInfo>> groups() async {
    if(!_supportsGroups || phoneCredential==null)return [];
    final data=await _json(await _request("GET","/api/groups")) as List;
    return data.map((x)=>GroupInfo.fromJson(Map<String,dynamic>.from(x as Map))).toList();
  }

  Future<List<TransferItem>> items() async {
    final data = await _json(await _request('GET', '/api/items')) as List;
    return data.map((x) => TransferItem.fromJson(Map<String, dynamic>.from(x as Map))).toList();
  }

  Future<void> deleteRecord(String id) async {
    if (!RegExp(r'^[0-9a-f]{32}$').hasMatch(id)) throw const FormatException('记录 ID 无效');
    await _json(await _request('DELETE','/api/items/$id'));
  }

  Future<void> clearRecords() async {
    await _json(await _request('DELETE','/api/items'));
  }

  Future<void> sendText(String text,{String? itemId}) async {
    if (text.trim().isEmpty || text.length > 65536) {
      throw const FormatException('文字不能为空或超过 65536 字符');
    }
    final bytes = utf8.encode(text);
    final request = await _request('POST', '/api/text');
    if(itemId!=null&&_supportsClientItemId&&groupId==null)request.headers.set('X-LinkBridge-ItemId',itemId);
    request.headers.contentType = ContentType.text;
    request.contentLength = bytes.length;
    request.add(bytes);
    await _json(request);
  }

  Future<TransferItem> sendFile(File file, String name, Progress progress,{String? itemId}) async {
    final length = await file.length();
    if (length > maxBytes) throw const FormatException('第一版文件上限 512 MB');
    final hash = await sha256.bind(file.openRead()).first;
    final request = await _request('POST', '/api/files', query: {'name': name});
    request.contentLength = length;
    request.headers.set('X-File-Sha256', hash.toString());
    if(itemId!=null&&_supportsClientItemId&&groupId==null)request.headers.set('X-LinkBridge-ItemId',itemId);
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

  Future<bool> confirmReceived(TransferItem item) async {
    if(item.direction!='pc')return false;
    try {
      final req=await _request('POST','/api/items/${item.id}/received');
      if(item.kind=='file')req.headers.set('X-File-Sha256',item.sha256);
      req.contentLength=0;
      await _json(req);return true;
    }catch(_){return false;/* Old hosts and interrupted receipts do not invalidate verified files. */}
  }

  Future<File> receiveFile(TransferItem item, Progress progress, {Directory? baseDirectory}) async {
    final store = LocalAttachmentStore(conversationKey(pairing.pin,groupId),baseDirectory:baseDirectory);
    final target = await store.target(item);
    final cached = await store.findVerified(item);
    if (cached != null) {
      progress(item.size, item.size); await confirmReceived(item); return cached;
    }
    await target.parent.create(recursive:true);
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
      final result=await temp.rename(target.path); await confirmReceived(item); return result;
    } finally {
      if (await temp.exists()) await temp.delete();
    }
  }
}
