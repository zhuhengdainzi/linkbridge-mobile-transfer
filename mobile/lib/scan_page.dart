import 'package:flutter/material.dart';
import 'package:mobile_scanner/mobile_scanner.dart';
import 'services/pairing.dart';

class ScanPage extends StatefulWidget {
  const ScanPage({super.key});
  @override
  State<ScanPage> createState() => _ScanPageState();
}

class _ScanPageState extends State<ScanPage> {
  final _controller = MobileScannerController(
    formats: const [BarcodeFormat.qrCode],
    detectionSpeed: DetectionSpeed.noDuplicates,
  );
  bool _accepted = false;
  String? _hint;

  void _detect(BarcodeCapture capture) {
    if (_accepted || !mounted) return;
    for (final barcode in capture.barcodes) {
      final value = barcode.rawValue;
      if (value == null) continue;
      try {
        Pairing.parse(value);
        _accepted = true;
        Navigator.pop(context, value);
        return;
      } on FormatException {
        setState(() => _hint = '请扫描 LinkBridge 电脑端的配对二维码');
      }
    }
  }

  @override
  void dispose() {
    _controller.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    backgroundColor: const Color(0xFF10253E),
    appBar: AppBar(title: const Text('扫码连接'), backgroundColor: const Color(0xFF10253E), foregroundColor: Colors.white),
    body: SafeArea(child: Column(children: [
      const Padding(padding: EdgeInsets.all(20), child: Text('将电脑上的二维码放入扫描框', style: TextStyle(color: Colors.white, fontSize: 17))),
      Expanded(child: Padding(padding: const EdgeInsets.symmetric(horizontal: 24), child: ClipRRect(
        borderRadius: BorderRadius.circular(24), child: Stack(fit: StackFit.expand, children: [
          MobileScanner(controller: _controller, onDetect: _detect,
            errorBuilder: (context, error) => Center(child: Padding(padding: const EdgeInsets.all(20), child: Text('无法使用相机，请在手机设置中允许相机权限，或返回使用手动配对。', style: const TextStyle(color: Colors.white))))),
          IgnorePointer(child: Center(child: Container(width: 245, height: 245, decoration: BoxDecoration(border: Border.all(color: const Color(0xFF79CFFF), width: 3), borderRadius: BorderRadius.circular(18))))),
        ]),
      ))),
      Padding(padding: const EdgeInsets.all(24), child: Text(_hint ?? '仅扫描你信任的电脑，不要公开配对二维码。', textAlign: TextAlign.center, style: const TextStyle(color: Color(0xFFC4D7ED)))),
    ])),
  );
}
