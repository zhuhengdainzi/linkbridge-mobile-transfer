import 'dart:async';
import 'link_service.dart';
import 'pairing.dart';

class ConnectedPeer {
  final LinkService service;
  final String name;
  final Pairing pairing;
  const ConnectedPeer(this.service, this.name, this.pairing);
}

class ConnectionRouter {
  /// Probe each candidate for the same paired identity. No payload is sent
  /// until certificate pin and bearer key have been checked by the peer.
  static Future<T> firstReachable<T>(
    Pairing pairing, Future<T> Function(Pairing endpoint) probe,
  ) async {
    Object? error;
    for (final host in pairing.candidates) {
      try {
        return await probe(pairing.withHost(host));
      } catch (e) {
        error = e;
      }
    }
    throw error ?? const FormatException('没有可用的电脑地址');
  }

  static Future<ConnectedPeer> connect(Pairing pairing) =>
      firstReachable(pairing, (endpoint) async {
        final service = LinkService(endpoint);
        try {
          final info = await service.healthDetails().timeout(const Duration(seconds: 4));
          // Preserve the original LAN preference while learning authenticated
          // addresses (e.g. Tailscale installed after first pairing).
          final remembered = pairing.withAddresses(info.addresses);
          return ConnectedPeer(service, info.device, remembered);
        } catch (_) {
          service.close();
          rethrow;
        }
      });
}
