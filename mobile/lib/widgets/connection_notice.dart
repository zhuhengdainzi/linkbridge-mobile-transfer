import 'dart:async';
import 'package:flutter/material.dart';

/// One pointer-transparent, centered five-second notice. Replaces a previous
/// notice rather than stacking and never blocks chat input or navigation.
class ConnectionNotice {
  OverlayEntry? _entry;
  Timer? _timer;
  String? _message;

  void show(BuildContext context, String message) {
    if (_entry != null && _message == message) return;
    clear();
    final overlay = Overlay.maybeOf(context);
    if (overlay == null) return;
    _message = message;
    _entry = OverlayEntry(builder: (_) => Positioned.fill(
      child: IgnorePointer(child: Center(child: SafeArea(child: Padding(
        padding: const EdgeInsets.all(24),
        child: Material(
          color: const Color(0xE6263446),
          borderRadius: BorderRadius.circular(12),
          child: Padding(padding: const EdgeInsets.symmetric(horizontal:20,vertical:14),
            child: Text(message,textAlign:TextAlign.center,style:const TextStyle(color:Colors.white,fontSize:15))),
        ),
      )))),
    ));
    overlay.insert(_entry!);
    _timer = Timer(const Duration(seconds:5), clear);
  }

  void clear() {
    _timer?.cancel();
    _timer = null;
    final entry = _entry;
    _entry = null;
    _message = null;
    if (entry != null) {
      entry.remove();
      entry.dispose();
    }
  }
}
