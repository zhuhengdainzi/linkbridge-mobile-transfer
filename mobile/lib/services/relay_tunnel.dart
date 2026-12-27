import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';
import 'package:crypto/crypto.dart';
import 'pairing.dart';

/// Safe diagnostic messages: never contain the room capability, key, URL or raw exception.
enum RelayFailure {
  network('中转网络不可达（DNS/网络连接失败）'),
  tls('中转 TLS 证书验证失败，请检查设备系统时间和网络'),
  upgrade('中转 WebSocket 握手失败，请检查安卓网络是否允许 WSS'),
  unauthorized('中转房间未激活或已变更，请核对电脑是否异地在线及配对身份'),
  busy('中转连接暂时繁忙，稍后自动重试'),
  waiting('已连接中转，但电脑未接通，请确认 Windows 异地互传在线'),
  protocol('中转协议连接中断，正在自动重试'),
  innerTls('电脑 TLS 身份验证失败，请核对配对身份及手机系统时间'),
  request('中转已连接，但电脑响应超时，请稍后重试');

  const RelayFailure(this.message);
  final String message;
}
class RelayConnectionException implements Exception {
  const RelayConnectionException(this.failure);
  final RelayFailure failure;
  @override String toString()=>failure.message;
}

/// Loopback TCP bridge for the existing HTTPS client. Only TLS ciphertext enters WSS.
class RelayTunnel {
  static const productionEndpoint = 'wss://linkbridge-relay.zhuhengdianzi.workers.dev';
  static const frameSize = 65536;
  final ServerSocket _server;
  final Uri _uri;
  final Set<_RelayPipe> _pipes = {};
  bool _closed = false;
  RelayFailure? lastFailure;
  RelayTunnel._(this._server, this._uri);

  int get port => _server.port;
  bool get isFree => _uri.host==Uri.parse(productionEndpoint).host;

  static String room(Pairing pairing) {
    final key = List<int>.generate(32, (i) =>
      int.parse(pairing.key.substring(i * 2, i * 2 + 2), radix: 16));
    return Hmac(sha256, key)
      .convert(ascii.encode('linkbridge-relay-v1:${pairing.pin}')).toString();
  }

  static Uri connectionUri(Uri origin, Pairing pairing) {
    final local = origin.host == '127.0.0.1' || origin.host == 'localhost';
    if ((origin.scheme != 'wss' && !(origin.scheme == 'ws' && local)) ||
        origin.userInfo.isNotEmpty || origin.hasQuery || origin.hasFragment ||
        !['','/','/linkbridge','/linkbridge/'].contains(origin.path) || origin.host.isEmpty) {
      throw const FormatException('中转地址必须使用 WSS');
    }
    final prefix=origin.path.startsWith('/linkbridge')?'/linkbridge':'';
    return origin.replace(path: '$prefix/v1/connect/${room(pairing)}/phone');
  }

  static Future<RelayTunnel> start(Uri origin, Pairing pairing) async {
    final uri = connectionUri(origin, pairing);
    final server = await ServerSocket.bind(InternetAddress.loopbackIPv4, 0);
    final tunnel = RelayTunnel._(server, uri);
    server.listen(tunnel._accept, onError: (Object error) => tunnel.close());
    return tunnel;
  }

  void _accept(Socket socket) {
    if (_closed || _pipes.length >= 3) { socket.destroy(); return; }
    final pipe = _RelayPipe(socket, _uri, (failure){lastFailure=failure;});
    _pipes.add(pipe);
    unawaited(pipe.run().whenComplete(() => _pipes.remove(pipe)));
  }

  void close() {
    if (_closed) return;
    _closed = true;
    unawaited(_server.close().then<void>((_) {}));
    for (final p in _pipes.toList()) { p.close(); }
  }
}

class _RelayPipe {
  final Socket socket;
  final Uri uri;
  final void Function(RelayFailure) reportFailure;
  final HttpClient _http = HttpClient()..connectionTimeout = const Duration(seconds: 8);
  WebSocket? _ws;
  Completer<void>? _credit;
  bool _closed = false;
  _RelayPipe(this.socket, this.uri, this.reportFailure);

  Future<void> run() async {
    StreamIterator<dynamic>? messages;
    var stage=RelayFailure.upgrade;
    try {
      final ws = await WebSocket.connect(uri.toString(), customClient: _http, compression: CompressionOptions.compressionOff)
        .timeout(const Duration(seconds: 10));
      _ws = ws;
      stage=RelayFailure.waiting;
      if (_closed) { unawaited(ws.close()); return; }
      ws.pingInterval = const Duration(seconds: 20);
      final stream = StreamIterator<dynamic>(ws);
      messages = stream;
      bool paired = false;
      while (await stream.moveNext().timeout(const Duration(seconds: 8))) {
        if (stream.current == 'ready') { paired = true; break; }
        if (stream.current != 'waiting' && stream.current != 'pong') {
          throw const FormatException('中转握手失败');
        }
      }
      if (!paired || _closed) { if(!_closed)reportFailure(RelayFailure.waiting);return; }
      stage=RelayFailure.protocol;
      final up = _up(ws);
      final down = _down(ws, stream);
      // In both cases close cancels the other direction.
      await Future.any<void>([up, down]);
    } catch (error) {
      if(!_closed){
        if(error is HandshakeException)reportFailure(RelayFailure.tls);
        else if(error is SocketException)reportFailure(RelayFailure.network);
        else if(error is WebSocketException && stage==RelayFailure.upgrade){
          // Only consume the numeric HTTP status; never return raw URI/room.
          if(error.httpStatusCode==403)reportFailure(RelayFailure.unauthorized);
          else if(error.httpStatusCode==429)reportFailure(RelayFailure.busy);
          else reportFailure(stage);
        } else reportFailure(stage);
      }
    } finally {
      close();
      if (messages != null) {
        try { await messages.cancel(); } catch (_) {}
      }
    }
  }

  Future<void> _up(WebSocket ws) async {
    try {
      await for (final bytes in socket) {
        for (var offset = 0; offset < bytes.length && !_closed; offset += RelayTunnel.frameSize) {
          final end = offset + RelayTunnel.frameSize < bytes.length
            ? offset + RelayTunnel.frameSize : bytes.length;
          final credit = Completer<void>(); _credit = credit;
          ws.add(Uint8List.sublistView(bytes, offset, end));
          await credit.future.timeout(const Duration(seconds: 40));
          _credit = null;
        }
        if (_closed) return;
      }
    } catch (_) { /* Closing the bridge surfaces a real connection failure. */ }
  }

  Future<void> _down(WebSocket ws, StreamIterator<dynamic> stream) async {
    try {
      while (!_closed && await stream.moveNext()) {
        final msg = stream.current;
        if (msg == 'pong') continue;
        if (msg == 'ack') {
          final credit = _credit;
          if (credit == null || credit.isCompleted) return;
          credit.complete();
          continue;
        }
        if (msg is! List<int> || msg.isEmpty || msg.length > RelayTunnel.frameSize) return;
        socket.add(msg);
        await socket.flush();
        if (!_closed) ws.add('ack');
      }
    } catch (_) {}
  }

  void close() {
    if (_closed) return;
    _closed = true;
    final credit = _credit;
    if (credit != null && !credit.isCompleted) credit.complete();
    socket.destroy();
    final ws = _ws;
    if (ws != null) {
      unawaited(ws.close().timeout(const Duration(seconds: 2)).then<void>((_) {}, onError: (Object _) {}));
    }
    _http.close(force: true);
  }
}
