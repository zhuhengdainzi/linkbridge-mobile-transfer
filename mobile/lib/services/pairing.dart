class Pairing {
  final Uri uri;
  final String pin;
  final String key;
  const Pairing._(this.uri, this.pin, this.key);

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
    return Pairing._(
      Uri(scheme: 'https', host: link.host, port: link.port),
      pin.toLowerCase(),
      key.toLowerCase(),
    );
  }
}
