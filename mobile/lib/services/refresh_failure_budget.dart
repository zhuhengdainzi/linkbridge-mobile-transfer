import 'dart:async';
import 'dart:io';

/// Tolerate only a single transient failure of an *already authenticated*
/// connection. This does not relax TLS/identity/protocol validation, and it
/// does not control the initial connection or offline retry policy.
class RefreshFailureBudget {
  int _failures = 0;
  bool get awaitingRetry => _failures == 1;

  void reset() => _failures = 0;

  bool shouldDisconnect(Object error) {
    if (!_transient(error)) {
      reset();
      return true;
    }
    if (++_failures >= 2) {
      reset();
      return true;
    }
    return false;
  }

  static bool _transient(Object error) {
    if (error is SocketException || error is TimeoutException) return true;
    if (error is HttpException) {
      // _json wraps explicit HTTP status. 401/403 and unexpected protocol
      // responses are not treated as transient authenticated connections.
      final status = RegExp(r'^电脑端返回 (\d{3})$').firstMatch(error.message);
      if (status != null) {
        return const {'408', '429', '500', '502', '503', '504'}
            .contains(status.group(1));
      }
      // HttpClient's transport failure can surface as HttpException rather
      // than SocketException, but unknown HTTP/protocol errors fail closed.
      return error.message.startsWith('Connection closed') ||
          error.message.startsWith('Connection terminated');
    }
    return false;
  }
}
