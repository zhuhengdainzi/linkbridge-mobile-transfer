import 'dart:io';
import 'dart:math' as math;
import 'dart:typed_data';
import 'dart:ui' as ui;
import 'package:flutter_video_thumbnail_plus/flutter_video_thumbnail_plus.dart';
import 'package:video_player/video_player.dart';

enum ChatMediaKind { image, video, audio, location, contact, file }

class MediaPreview {
  static ChatMediaKind kind(String name) {
    final ext = name.split('.').last.toLowerCase();
    if (const ['jpg','jpeg','png','gif','webp','bmp','heic','heif'].contains(ext)) return ChatMediaKind.image;
    if (const ['mp4','mov','m4v','webm','avi','mkv'].contains(ext)) return ChatMediaKind.video;
    if (const ['mp3','m4a','aac','wav','ogg','flac'].contains(ext)) return ChatMediaKind.audio;
    if (ext == 'geojson') return ChatMediaKind.location;
    if (ext == 'vcf') return ChatMediaKind.contact;
    return ChatMediaKind.file;
  }
  static String sizeLabel(int n) {
    if (n < 1024) return '$n B';
    if (n < 1024*1024) return '${(n/1024).toStringAsFixed(1)} KB';
    if (n < 1024*1024*1024) return '${(n/1048576).toStringAsFixed(1)} MB';
    return '${(n/1073741824).toStringAsFixed(1)} GB';
  }
  static String durationLabel(int n) => '${n~/60}:${(n%60).toString().padLeft(2,'0')}';

  /// Only tiny derived thumbnail bytes cross the relay in the chat list.
  static Future<({Uint8List bytes, int? duration})?> generate(File file,String name) async {
    try {
      final type=kind(name);
      if (type == ChatMediaKind.image) {
        // Constrain decode to a small output; never decode a giant preview raster.
        if (await file.length()>32*1024*1024) return null;
        final encoded = await file.readAsBytes();
        final buffer=await ui.ImmutableBuffer.fromUint8List(encoded);
        final descriptor=await ui.ImageDescriptor.encoded(buffer);
        final factor=math.min(1.0, 320/math.max(descriptor.width,descriptor.height));
        final codec=await descriptor.instantiateCodec(targetWidth:math.max(1,(descriptor.width*factor).round()),
          targetHeight:math.max(1,(descriptor.height*factor).round()));
        try {
          final frame=await codec.getNextFrame();
          try {
            final png=await frame.image.toByteData(format:ui.ImageByteFormat.png);
            if (png == null || png.lengthInBytes>512*1024) return null;
            return (bytes:png.buffer.asUint8List(png.offsetInBytes,png.lengthInBytes),duration:null);
          } finally { frame.image.dispose(); }
        } finally { codec.dispose(); descriptor.dispose(); buffer.dispose(); }
      }
      if (type == ChatMediaKind.video) {
        final jpeg = await FlutterVideoThumbnailPlus.thumbnailData(video:file.path,imageFormat:ImageFormat.jpeg,
          maxWidth:320,maxHeight:320,timeMs:300,quality:75).timeout(const Duration(seconds:8));
        if (jpeg == null || jpeg.isEmpty || jpeg.length>512*1024) return null;
        int? seconds;
        final controller = VideoPlayerController.file(file);
        try { await controller.initialize().timeout(const Duration(seconds:5)); seconds=controller.value.duration.inSeconds.clamp(0,86400); }
        catch (_) {} finally { await controller.dispose(); }
        return (bytes:jpeg,duration:seconds);
      }
    } catch (_) { /* Media codecs differ; retain original transfer even if preview unsupported. */ }
    return null;
  }
}
