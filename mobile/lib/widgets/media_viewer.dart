import 'dart:async';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:video_player/video_player.dart';

import '../services/media_preview.dart';
import '../services/transfer_actions.dart';

class MediaViewer extends StatefulWidget {
  const MediaViewer({
    super.key,
    required this.file,
    required this.name,
    required this.kind,
  });
  final File file;
  final String name;
  final ChatMediaKind kind;
  @override
  State<MediaViewer> createState() => _MediaViewerState();
}

class _MediaViewerState extends State<MediaViewer> {
  VideoPlayerController? _player;
  String? _error;
  bool _fullscreen = false;
  // Serialize orientation changes. Even if the user exits during an async
  // landscape request, the last command restores the original app policy.
  static Future<void> _orientationChanges = Future<void>.value();

  @override
  void initState() {
    super.initState();
    if (widget.kind == ChatMediaKind.video ||
        widget.kind == ChatMediaKind.audio) {
      unawaited(_load());
    }
  }

  Future<void> _load() async {
    final p = VideoPlayerController.file(widget.file);
    _player = p;
    try {
      await p.initialize();
      if (!mounted) return;
      p.addListener(_tick);
      setState(() {});
      await p.play();
    } catch (_) {
      if (mounted) setState(() => _error = '此设备不支持该媒体格式，可保存后使用其他播放器。');
    }
  }

  void _tick() {
    if (mounted) setState(() {});
  }

  void _requestOrientation(bool fullscreen) {
    _orientationChanges = _orientationChanges.then((_) async {
      try {
        // The main application does not lock orientation; restore [] on exit.
        await SystemChrome.setPreferredOrientations(
          fullscreen
              ? const [
                  DeviceOrientation.landscapeLeft,
                  DeviceOrientation.landscapeRight,
                ]
              : const <DeviceOrientation>[],
        );
      } catch (_) {
        // Some big screens disallow app-specific rotation. The expanded player
        // still uses the current screen and supports natural device rotation.
      }
    });
  }

  void _toggleFullscreen() {
    if (!mounted ||
        widget.kind != ChatMediaKind.video ||
        _player?.value.isInitialized != true)
      return;
    setState(() => _fullscreen = !_fullscreen);
    _requestOrientation(_fullscreen);
  }

  @override
  void dispose() {
    if (_fullscreen) _requestOrientation(false);
    _player?.removeListener(_tick);
    unawaited(_player?.dispose() ?? Future<void>.value());
    super.dispose();
  }

  Future<void> _save() async {
    try {
      final saved = await TransferActions.saveToFolder(widget.file.path);
      if (mounted && saved)
        ScaffoldMessenger.of(context)
            .showSnackBar(const SnackBar(content: Text('文件已保存')));
    } catch (_) {
      if (mounted)
        ScaffoldMessenger.of(context)
            .showSnackBar(const SnackBar(content: Text('保存失败')));
    }
  }

  Future<void> _share() async {
    try {
      await _player?.pause();
      if (!mounted) return;
      final opened = await TransferActions.shareFile(widget.file.path);
      if (!opened && mounted)
        ScaffoldMessenger.of(context)
            .showSnackBar(const SnackBar(content: Text('无法打开分享菜单')));
    } catch (_) {
      if (mounted)
        ScaffoldMessenger.of(context)
            .showSnackBar(const SnackBar(content: Text('分享失败，请保存原文件后重试')));
    }
  }

  Widget _controls(VideoPlayerController p) => Column(
    mainAxisSize: MainAxisSize.min,
    children: [
      VideoProgressIndicator(
        p,
        allowScrubbing: true,
        padding: const EdgeInsets.fromLTRB(16, 8, 16, 8),
      ),
      Row(
        mainAxisAlignment: MainAxisAlignment.center,
        children: [
          Text(
            MediaPreview.durationLabel(p.value.position.inSeconds),
            style: const TextStyle(color: Colors.white),
          ),
          IconButton(
            onPressed: () => p.value.isPlaying ? p.pause() : p.play(),
            icon: Icon(
              p.value.isPlaying
                  ? Icons.pause_circle_filled
                  : Icons.play_circle_filled,
              size: 44,
              color: Colors.white,
            ),
            tooltip: p.value.isPlaying ? '暂停' : '播放',
          ),
          Text(
            MediaPreview.durationLabel(p.value.duration.inSeconds),
            style: const TextStyle(color: Colors.white),
          ),
          if (widget.kind == ChatMediaKind.video) ...[
            const SizedBox(width: 12),
            IconButton(
              onPressed: _toggleFullscreen,
              icon: Icon(
                _fullscreen ? Icons.fullscreen_exit : Icons.fullscreen,
                color: Colors.white,
              ),
              tooltip: _fullscreen ? '退出横屏' : '横屏全屏播放',
            ),
          ],
        ],
      ),
      if (!_fullscreen) const SizedBox(height: 16),
    ],
  );

  @override
  Widget build(BuildContext context) {
    final p = _player;
    final ready = p?.value.isInitialized ?? false;
    return PopScope(
      canPop: !_fullscreen,
      onPopInvokedWithResult: (didPop, _) {
        if (!didPop && _fullscreen) _toggleFullscreen();
      },
      child: Scaffold(
        backgroundColor: Colors.black,
        appBar: _fullscreen
            ? null
            : AppBar(
                backgroundColor: Colors.black,
                foregroundColor: Colors.white,
                title: Text(
                  widget.name,
                  maxLines: 1,
                  overflow: TextOverflow.ellipsis,
                ),
                actions: [
                  IconButton(
                    onPressed: _share,
                    icon: const Icon(Icons.ios_share),
                    tooltip: '转发到其他应用',
                  ),
                  IconButton(
                    onPressed: _save,
                    icon: const Icon(Icons.download),
                    tooltip: '保存原文件',
                  ),
                ],
              ),
        body: SafeArea(
          child: widget.kind == ChatMediaKind.image
              ? Center(
                  child: InteractiveViewer(
                    minScale: .5,
                    maxScale: 5,
                    child: Image.file(
                      widget.file,
                      fit: BoxFit.contain,
                      errorBuilder: (_, error, stack) => const Text(
                        '无法预览该图片格式，可保存原文件',
                        style: TextStyle(color: Colors.white),
                      ),
                    ),
                  ),
                )
              : _error != null
              ? Center(
                  child: Text(
                    _error!,
                    style: const TextStyle(color: Colors.white),
                  ),
                )
              : !ready
              ? const Center(child: CircularProgressIndicator())
              : Column(
                  children: [
                    Expanded(
                      child: Center(
                        child: widget.kind == ChatMediaKind.video
                            ? AspectRatio(
                                aspectRatio: p!.value.aspectRatio > 0
                                    ? p.value.aspectRatio
                                    : 16 / 9,
                                child: VideoPlayer(p),
                              )
                            : const Icon(
                                Icons.music_note_rounded,
                                color: Colors.white,
                                size: 90,
                              ),
                      ),
                    ),
                    _controls(p!),
                  ],
                ),
        ),
      ),
    );
  }
}
