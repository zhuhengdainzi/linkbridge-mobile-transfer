class Pairing {
  final Uri uri;
  final String pin;
  final String key;
  final List<String> alternateHosts;
  Pairing._(this.uri, this.pin, this.key, Iterable<String> alternates)
      : alternateHosts = List.unmodifiable(alternates);

  static List<int>? _ipv4(String value) {
    final parts = value.split('.');
    if (parts.length != 4) return null;
    final bytes = parts.map(int.tryParse).toList();
    if (bytes.any((v) => v == null || v < 0 || v > 255)) return null;
    final result = bytes.cast<int>();
    return result.join('.') == value ? result : null;
  }

  static bool isOverlay(String host) {
    final ip = _ipv4(host);
    return ip != null && ip[0] == 100 && ip[1] >= 64 && ip[1] <= 127;
  }

  static bool _trustedAlternate(String host) {
    final ip = _ipv4(host);
    return ip != null && (isOverlay(host) || ip[0] == 10 ||
      (ip[0] == 172 && ip[1] >= 16 && ip[1] <= 31) ||
      (ip[0] == 192 && ip[1] == 168));
  }

  static List<String> _filter(String primary, Iterable<String> values) {
    final valid = values.map((s) => s.trim()).where((s) => s != primary && _trustedAlternate(s)).toSet();
    // Retain mesh endpoints even if the PC has many virtual network adapters.
    return [...valid.where(isOverlay), ...valid.where((s) => !isOverlay(s))].take(7).toList();
  }

  factory Pairing.parse(String value) {
    final link = Uri.parse(value.trim());
    final pin = link.queryParameters['pin'] ?? '';
    final key = link.queryParameters['key'] ?? '';
    final validHex = RegExp(r'^[a-fA-F0-9]{64}$');
    if (link.scheme != 'linkbridge' ||
        link.host.isEmpty ||
        !link.hasPort ||
        link.port < 1 ||
        link.port > 65535 ||
        link.userInfo.isNotEmpty ||
        !validHex.hasMatch(pin) ||
        !validHex.hasMatch(key)) {
      throw const FormatException('配对链接格式错误，请在电脑端重新复制');
    }
    final alt = (link.queryParameters['alt'] ?? '').split(',');
    return Pairing._(
      Uri(scheme: 'https', host: link.host, port: link.port),
      pin.toLowerCase(), key.toLowerCase(), _filter(link.host, alt),
    );
  }

  Pairing withHost(String host) => Pairing._(
    uri.replace(host: host), pin, key,
    _filter(host, [uri.host, ...alternateHosts]),
  );

  // Ephemeral loopback endpoint for the inner TLS stream. Never persist it.
  Pairing withLocalRelay(int port) => Pairing._(
    Uri(scheme: 'https', host: '127.0.0.1', port: port), pin, key, const [],
  );

  Pairing withAddresses(Iterable<String> addresses) => Pairing._(
    uri, pin, key, _filter(uri.host, [...addresses, ...alternateHosts]),
  );

  // First try the saved primary LAN address, then the mesh endpoint, then backups.
  // If the selected primary is a mesh address, prefer the known LAN on reconnection.
  List<String> get candidates {
    final hosts = [uri.host, ...alternateHosts];
    final local = hosts.where((h) => !isOverlay(h)).toList();
    final mesh = hosts.where(isOverlay).toList();
    return [...local.take(1), ...mesh, ...local.skip(1)];
  }

  bool get hasOverlayRoute => candidates.any(isOverlay);

  String get encoded => Uri(
    scheme: 'linkbridge', host: uri.host, port: uri.port,
    queryParameters: {'pin': pin, 'key': key, if (alternateHosts.isNotEmpty) 'alt': alternateHosts.join(',')},
  ).toString();
}
