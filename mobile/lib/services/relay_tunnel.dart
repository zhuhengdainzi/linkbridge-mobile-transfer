import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';
import 'package:crypto/crypto.dart';
import 'pairing.dart';

/// Loopback TCP bridge for the existing HTTPS client. Only TLS ciphertext enters WSS.
class RelayTunnel {
  static const productionEndpoint = 'wss://linkbridge-relay.zhuhengdianzi.workers.dev';
  static const frameSize = 65536;
  final ServerSocket _server;
  final Uri _uri;
  final Set<_RelayPipe> _pipes = {};
  bool _closed = false;
  RelayTunnel._(this._server, this._uri);

  int get port => _server.port;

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
        (origin.path.isNotEmpty && origin.path != '/') || origin.host.isEmpty) {
      throw const FormatException('中转地址必须使用 WSS');
    }
    return origin.replace(path: '/v1/connect/${room(pairing)}/phone');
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
    final pipe = _RelayPipe(socket, _uri);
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
  final HttpClient _http = HttpClient()..connectionTimeout = const Duration(seconds: 8);
  WebSocket? _ws;
  Completer<void>? _credit;
  bool _closed = false;
  _RelayPipe(this.socket, this.uri);

  Future<void> run() async {
    StreamIterator<dynamic>? messages;
    try {
      final ws = await WebSocket.connect(uri.toString(), customClient: _http, compression: CompressionOptions.compressionOff)
        .timeout(const Duration(seconds: 10));
      _ws = ws;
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
      if (!paired || _closed) return;
      final up = _up(ws);
      final down = _down(ws, stream);
      // In both cases close cancels the other direction.
      await Future.any<void>([up, down]);
    } catch (_) {
      // Never expose the room URL/credentials through UI exception text.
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
