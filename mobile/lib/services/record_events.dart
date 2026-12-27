import 'dart:async';
import 'dart:io';

/// Owns one authenticated notification socket. A changed event only requests
/// an HTTP history refresh; it is deliberately never the data source.
class RecordEvents {
  final HttpClient client;
  final Uri uri;
  final Map<String, dynamic> headers;
  final void Function() invalidate;
  bool healthy = false;
  bool finished = false;
  bool _stopped = false;
  WebSocket? _socket;
  RecordEvents(this.client, this.uri, this.headers, this.invalidate);

  Future<void> run() async {
    try {
      final socket = await WebSocket.connect(uri.toString(), customClient: client,
        headers: headers, compression: CompressionOptions.compressionOff)
        .timeout(const Duration(seconds: 12));
      _socket = socket;
      if (_stopped) return;
      socket.pingInterval = const Duration(seconds: 15);
      await for (final event in socket.timeout(const Duration(seconds: 35))) {
        if (_stopped) break;
        if (event == 'ready') {
          healthy = true;
          invalidate();
        } else if (event == 'changed' && healthy) {
          invalidate();
        } else if (event != 'heartbeat' || !healthy) {
          break;
        }
      }
    } catch (_) {
      // Older servers, quota limits, and network interruption fall back to HTTP.
    } finally {
      healthy = false;
      finished = true;
      stop();
    }
  }

  void stop() {
    _stopped = true;
    healthy = false;
    final socket = _socket;
    if (socket != null) {
      unawaited(socket.close().timeout(const Duration(seconds: 2)).then<void>((_) {}, onError: (Object _) {}));
    }
    client.close(force: true);
  }
}
