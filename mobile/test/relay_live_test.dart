import 'dart:io';
import 'dart:convert';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/connection_router.dart';
import 'package:linkbridge/services/pairing.dart';

void main() {
  final encoded = Platform.environment['LINKBRIDGE_RELAY_TEST_PAIRING'];
  final relay = Platform.environment['LINKBRIDGE_RELAY_TEST_ORIGIN'];
  test('real fallback through relay with existing QR, encrypted two-way files', () async {
    HttpOverrides.global = null;
    final original = Pairing.parse(encoded!);
    // The real PC listener is deliberately inaccessible through this saved LAN address.
    final unreachable = Pairing.parse(Uri(scheme:'linkbridge',host:'192.0.2.7',
      port:original.uri.port,queryParameters:{'pin':original.pin,'key':original.key}).toString());
    final peer = await ConnectionRouter.connect(unreachable, relayOrigin: Uri.parse(relay!));
    final dir = await Directory.systemTemp.createTemp('lb-relay-test');
    try {
      expect(peer.service.isRelayed, isTrue);
      expect(peer.pairing.uri.host, '192.0.2.7');
      expect(peer.pairing.key, original.key);
      expect(peer.pairing.pin, original.pin);
      const length = 1024 * 1024;
      final bytes = List<int>.generate(length,(i)=>i%251);
      final file = await File('${dir.path}/phone.bin').writeAsBytes(bytes);
      await peer.service.sendText('mobile-relay');
      await peer.service.sendFile(file,'phone-live.bin',(_, second){});
      final png=base64Decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAACklEQVQIHWP4DwABAQEAG7buVgAAAABJRU5ErkJggg==');
      final photo=await File('${dir.path}/thumb.png').writeAsBytes(png);
      final media=await peer.service.sendFile(photo,'relay-preview.png',(_,second){});
      await peer.service.sendPreview(media,png,null);
      final items = await peer.service.items();
      final mediaItem=items.firstWhere((x)=>x.id==media.id);
      expect(await peer.service.receivePreview(mediaItem),png);
      expect(items.any((x)=>x.text == 'pc-message'), isTrue);
      expect(items.any((x)=>x.text == 'mobile-relay'),isTrue);
      final incoming = items.firstWhere((x)=>x.name == 'pc.bin');
      final downloaded = await peer.service.receiveFile(incoming,(_, second){},baseDirectory:dir);
      expect(await downloaded.readAsBytes(), bytes);
      final sent = items.firstWhere((x)=>x.name == 'phone-live.bin');
      final roundtrip = await peer.service.receiveFile(sent,(_, second){},baseDirectory:dir);
      expect(await roundtrip.readAsBytes(),bytes);
    } finally {
      peer.service.close();
      await dir.delete(recursive:true);
    }
    // Two upgraded phones share the relay room but not a conversation.
    final phones=await Future.wait([
      ConnectionRouter.connect(unreachable,relayOrigin:Uri.parse(relay),phoneCredential:List.filled(64,'a').join()),
      ConnectionRouter.connect(unreachable,relayOrigin:Uri.parse(relay),phoneCredential:List.filled(64,'b').join()),
    ]);
    try{
      await Future.wait([phones[0].service.sendText('phone-A-only'),phones[1].service.sendText('phone-B-only')]);
      final data=await Future.wait(phones.map((p)=>p.service.items()));
      expect(data[0].map((x)=>x.text),['phone-A-only']);
      expect(data[1].map((x)=>x.text),['phone-B-only']);
      await phones[1].service.deleteRecord(data[0].single.id);
      expect((await phones[0].service.items()).single.text,'phone-A-only');
      await phones[1].service.clearRecords();
      expect((await phones[0].service.items()).single.text,'phone-A-only');
    }finally{for(final phone in phones){phone.service.close();}}
    // Same pairing must reconnect after balance/transport interruption.
    final again = await ConnectionRouter.connect(unreachable, relayOrigin:Uri.parse(relay));
    try { expect(again.service.isRelayed,isTrue); expect(await again.service.health(),peer.name); }
    finally { again.service.close(); }
  }, skip: encoded == null || relay == null ? 'Requires real relay fixture' : false,
    timeout: const Timeout(Duration(minutes:2)));
}
