import 'dart:async';
import 'dart:io';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/media_preview.dart';
import 'package:linkbridge/widgets/media_viewer.dart';
// This is the platform interface already resolved by the production plugin.
// ignore: depend_on_referenced_packages
import 'package:video_player_platform_interface/video_player_platform_interface.dart';

class _VideoPlatform extends VideoPlayerPlatform {
  int created = 0, disposed = 0, playCount = 0;
  @override
  Future<void> init() async {}
  @override
  Future<int?> createWithOptions(VideoCreationOptions options) async =>
      ++created;
  @override
  Future<void> dispose(int playerId) async {
    disposed++;
    unawaited(_events.close());
  }

  late final StreamController<VideoEvent> _events =
      StreamController<VideoEvent>(onListen: () {
    _events.add(VideoEvent(
      eventType: VideoEventType.initialized,
      duration: const Duration(minutes: 2),
      size: const Size(1920, 1080),
    ));
  });
  @override
  Stream<VideoEvent> videoEventsFor(int playerId) => _events.stream;
  @override
  Future<void> setLooping(int playerId, bool looping) async {}
  @override
  Future<void> play(int playerId) async {
    playCount++;
  }

  @override
  Future<void> pause(int playerId) async {}
  @override
  Future<void> setVolume(int playerId, double volume) async {}
  @override
  Future<void> seekTo(int playerId, Duration position) async {}
  @override
  Future<void> setPlaybackSpeed(int playerId, double speed) async {}
  @override
  Future<Duration> getPosition(int playerId) async =>
      const Duration(seconds: 12);
  @override
  Future<void> setMixWithOthers(bool mixWithOthers) async {}
  @override
  Future<void> setAllowBackgroundPlayback(bool allowBackgroundPlayback) async {}
  @override
  Widget buildViewWithOptions(VideoViewOptions options) =>
      const ColoredBox(color: Colors.blue);
}

void main() {
  testWidgets(
    'video fullscreen keeps same player and restores normal orientation on exit',
    (tester) async {
      final original = VideoPlayerPlatform.instance;
      final platform = _VideoPlatform();
      VideoPlayerPlatform.instance = platform;
      final orientationRequests = <List<String>>[];
      final messenger =
          TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
      messenger.setMockMethodCallHandler(SystemChannels.platform, (call) async {
        if (call.method == 'SystemChrome.setPreferredOrientations') {
          orientationRequests.add(List<String>.from(call.arguments as List));
        }
        return null;
      });
      tester.view.physicalSize = const Size(400, 800);
      tester.view.devicePixelRatio = 1;
      addTearDown(() {
        VideoPlayerPlatform.instance = original;
        messenger.setMockMethodCallHandler(SystemChannels.platform, null);
        tester.view.resetPhysicalSize();
        tester.view.resetDevicePixelRatio();
      });
      await tester.pumpWidget(
        MaterialApp(
          home: Builder(
            builder: (context) => Scaffold(
              body: TextButton(
                onPressed: () => Navigator.of(context).push(
                  MaterialPageRoute<void>(
                    builder: (_) => MediaViewer(
                      file: File('/test-video.mp4'),
                      name: '视频.mp4',
                      kind: ChatMediaKind.video,
                    ),
                  ),
                ),
                child: const Text('打开视频'),
              ),
            ),
          ),
        ),
      );
      await tester.tap(find.text('打开视频'));
      await tester.pumpAndSettle();
      await tester.pump(const Duration(milliseconds: 250));
      expect(find.byTooltip('横屏全屏播放'), findsOneWidget);
      expect(platform.created, 1);
      final playCount = platform.playCount;
      expect(playCount, greaterThan(0));
      await tester.tap(find.byTooltip('横屏全屏播放'));
      await tester.pump();
      expect(orientationRequests.last, [
        'DeviceOrientation.landscapeLeft',
        'DeviceOrientation.landscapeRight',
      ]);
      tester.view.physicalSize = const Size(900, 500);
      await tester.pump();
      expect(find.byTooltip('退出横屏'), findsOneWidget);
      expect(find.byType(AppBar), findsNothing);
      expect(platform.created, 1);
      expect(platform.playCount, playCount);
      expect(tester.takeException(), isNull);
      // Android/system back exits fullscreen first, retaining the same player.
      await tester.binding.handlePopRoute();
      await tester.pumpAndSettle();
      expect(orientationRequests.last, isEmpty);
      tester.view.physicalSize = const Size(400, 800);
      await tester.pump();
      expect(find.byTooltip('横屏全屏播放'), findsOneWidget);
      expect(platform.created, 1);
      // Leaving the route while fullscreen must restore normal orientation even
      // on a forced route replacement/app teardown.
      await tester.tap(find.byTooltip('横屏全屏播放'));
      await tester.pump();
      expect(orientationRequests.last, isNotEmpty);
      await tester.pumpWidget(const SizedBox.shrink());
      await tester.pumpAndSettle();
      expect(orientationRequests.last, isEmpty);
      await tester.pump(const Duration(milliseconds: 50));
      // Native player disposal completes asynchronously outside this widget
      // simulation; the route is gone and orientation has been restored.
      expect(find.byType(MediaViewer), findsNothing);
      expect(platform.created, 1);
      expect(tester.takeException(), isNull);
    },
  );
}
