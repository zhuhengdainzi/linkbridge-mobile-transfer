import 'dart:async';
import 'link_service.dart';
import 'pairing.dart';
import 'relay_tunnel.dart';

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

  static Future<ConnectedPeer> _probe(Pairing pairing, Pairing endpoint, Duration timeout,
      {RelayTunnel? relay,String? phoneCredential}) async {
    final service = LinkService(endpoint, relay: relay,phoneCredential:phoneCredential);
    try {
      final info = await service.healthDetails().timeout(timeout);
      return ConnectedPeer(service, info.device, pairing.withAddresses(info.addresses));
    } catch (_) {
      service.close();
      rethrow;
    }
  }

  static Future<ConnectedPeer> connect(Pairing pairing, {Uri? relayOrigin, bool allowRelay = true,String? phoneCredential}) async {
    final candidates = pairing.candidates;
    // Give the remembered LAN a head start. Race remaining authenticated routes
    // together so an unreachable virtual adapter cannot delay remote use.
    Object? last;
    if (candidates.isNotEmpty) {
      try {
        return await _probe(pairing, pairing.withHost(candidates.first),
          const Duration(seconds: 2),phoneCredential:phoneCredential);
      } catch (e) { last = e; }
    }
    final rest = candidates.skip(1).map((host) =>
      () => _probe(pairing, pairing.withHost(host), const Duration(seconds: 3),phoneCredential:phoneCredential));
    final jobs = rest.toList();
    if (jobs.isNotEmpty) {
      final answer = Completer<ConnectedPeer?>();
      int pending = jobs.length;
      for (final job in jobs) {
        unawaited(job().then<void>((peer) {
          if (answer.isCompleted) { peer.service.close(); } else { answer.complete(peer); }
        }, onError: (Object error) {
          last = error;
          if (--pending == 0 && !answer.isCompleted) answer.complete(null);
        }));
      }
      final direct = await answer.future;
      if (direct != null) return direct;
    }
    if (!allowRelay) throw last ?? const FormatException('无可用直连');
    final origin = relayOrigin ?? (RelayTunnel.productionEndpoint.isEmpty
      ? null : Uri.tryParse(RelayTunnel.productionEndpoint));
    if (origin == null) throw last ?? const FormatException('无可用连接');
    final tunnel = await RelayTunnel.start(origin, pairing);
    try {
      return await _probe(pairing, pairing.withLocalRelay(tunnel.port),
        const Duration(seconds: 18), relay: tunnel,phoneCredential:phoneCredential);
    } catch (_) {
      tunnel.close();
      throw TimeoutException('远程连接失败，请确认电脑仍在线');
    }
  }
}
