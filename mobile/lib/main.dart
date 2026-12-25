import 'dart:async';
import 'dart:io';
import 'package:cross_file/cross_file.dart';
import 'package:file_picker/file_picker.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'package:share_plus/share_plus.dart';
import 'services/link_service.dart';
import 'services/pairing.dart';

void main() => runApp(const LinkBridgeApp());

class LinkBridgeApp extends StatelessWidget {
  const LinkBridgeApp({super.key});
  @override
  Widget build(BuildContext context) => MaterialApp(
        debugShowCheckedModeBanner: false,
        title: 'LinkBridge',
        theme: ThemeData(colorScheme: ColorScheme.fromSeed(seedColor: const Color(0xFF145B77)), useMaterial3: true),
        home: const TransferPage(),
      );
}

class TransferPage extends StatefulWidget {
  const TransferPage({super.key});
  @override
  State<TransferPage> createState() => _TransferPageState();
}

class _TransferPageState extends State<TransferPage> {
  final _message = TextEditingController();
  final _storage = const FlutterSecureStorage();
  LinkService? _service;
  Timer? _timer;
  bool _busy = false, _refreshing = false;
  String _status = '尚未连接电脑';
  List<TransferItem> _items = [];
  double? _progress;

  @override
  void initState() {
    super.initState();
    _restore();
    _timer = Timer.periodic(const Duration(seconds: 3), (_) => _refresh());
  }

  Future<void> _restore() async {
    try {
      final saved = await _storage.read(key: 'pairing');
      if (saved != null && mounted) await _connect(saved, save: false);
    } catch (_) {
      if (mounted) setState(() => _status = '请重新配对电脑');
    }
  }

  Future<void> _connect(String value, {bool save = true}) async {
    final pairing = Pairing.parse(value);
    final next = LinkService(pairing);
    try {
      final name = await next.health();
      if (save) await _storage.write(key: 'pairing', value: value.trim());
      if (!mounted) { next.close(); return; }
      _service?.close();
      _service = next;
      setState(() { _items = []; _status = '已连接 · $name'; });
      await _refresh();
    } catch (_) {
      next.close();
      rethrow;
    }
  }

  Future<void> _pair() async {
    final controller = TextEditingController();
    final value = await showDialog<String>(
      context: context,
      builder: (dialog) => AlertDialog(
        title: const Text('配对电脑'),
        content: Column(mainAxisSize: MainAxisSize.min, crossAxisAlignment: CrossAxisAlignment.start, children: [
          const Text('在电脑端复制配对链接，再粘贴到这里。只有分享给可信设备才能保护数据。'),
          const SizedBox(height: 12),
          TextField(controller: controller, maxLines: 4, obscureText: false, decoration: const InputDecoration(border: OutlineInputBorder(), labelText: '配对链接')),
        ]),
        actions: [
          TextButton(onPressed: () => Navigator.pop(dialog), child: const Text('取消')),
          FilledButton(onPressed: () => Navigator.pop(dialog, controller.text), child: const Text('连接')),
        ],
      ),
    );
    controller.dispose();
    if (value == null || !mounted) return;
    await _task(() => _connect(value), requireConnection: false);
  }

  Future<void> _refresh() async {
    final service = _service;
    if (service == null || _refreshing) return;
    _refreshing = true;
    try {
      final data = await service.items();
      if (mounted && identical(service, _service)) {
        setState(() { _items = data; if (_status.startsWith('连接中断')) _status = '已重新连接'; });
      }
    } catch (_) {
      if (mounted && identical(service, _service)) setState(() => _status = '连接中断，正在重试…');
    } finally {
      _refreshing = false;
    }
  }

  Future<void> _task(Future<void> Function() action, {bool requireConnection = true}) async {
    if (_busy) return;
    if (requireConnection && _service == null) {
      await _pair();
      return;
    }
    setState(() { _busy = true; _progress = null; });
    try { await action(); }
    catch (e) {
      if (mounted) ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text('操作失败：$e')));
    } finally {
      if (mounted) setState(() { _busy = false; _progress = null; });
    }
  }

  void _showProgress(int count, int total) {
    if (mounted) setState(() => _progress = total == 0 ? 1 : (count / total).clamp(0.0, 1.0).toDouble());
  }

  Future<void> _sendText() => _task(() async {
    await _service!.sendText(_message.text);
    _message.clear();
    await _refresh();
  });

  Future<void> _sendFile() => _task(() async {
    final picked = await FilePicker.platform.pickFiles(withData: false, allowMultiple: false);
    if (picked == null) return;
    final file = picked.files.single;
    if (file.path == null) throw const FileSystemException('无法读取文件路径');
    await _service!.sendFile(File(file.path!), file.name, _showProgress);
    await _refresh();
  });

  Future<void> _openFile(TransferItem item) => _task(() async {
    final file = await _service!.receiveFile(item, _showProgress);
    if (!mounted) return;
    await Share.shareXFiles([XFile(file.path)], text: item.name);
  });

  @override
  void dispose() {
    _timer?.cancel();
    _service?.close();
    _message.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(title: const Text('LinkBridge · 手机电脑互传'), actions: [
      IconButton(onPressed: _busy ? null : _pair, icon: const Icon(Icons.link), tooltip: '配对电脑'),
      IconButton(onPressed: _refresh, icon: const Icon(Icons.refresh), tooltip: '刷新'),
    ]),
    body: SafeArea(child: Column(children: [
      Container(
        color: Theme.of(context).colorScheme.surfaceContainerHighest,
        padding: const EdgeInsets.all(12),
        child: Row(children: [
          Icon(_service == null ? Icons.link_off : Icons.devices),
          const SizedBox(width: 8),
          Expanded(child: Text(_status)),
          if (_service == null) TextButton(onPressed: _busy ? null : _pair, child: const Text('连接')),
        ]),
      ),
      if (_busy) LinearProgressIndicator(value: _progress),
      Expanded(child: _items.isEmpty
        ? const Center(child: Text('暂无记录，连接电脑后可双向传输。'))
        : ListView.separated(
            padding: const EdgeInsets.symmetric(vertical: 8),
            itemCount: _items.length,
            separatorBuilder: (_, __) => const Divider(height: 1),
            itemBuilder: (context, index) {
              final x = _items[index];
              final file = x.kind == 'file';
              final source = x.direction == 'pc' ? '电脑' : '手机';
              return ListTile(
                leading: Icon(file ? Icons.insert_drive_file_outlined : Icons.chat_bubble_outline),
                title: Text(file ? x.name : x.text, maxLines: 3, overflow: TextOverflow.ellipsis),
                subtitle: Text('$source · ${x.time.toLocal()} ${file ? '· ${x.size} B' : ''}'),
                trailing: IconButton(
                  icon: Icon(file ? Icons.download : Icons.copy),
                  onPressed: _busy ? null : () {
                    if (file) { _openFile(x); }
                    else { Clipboard.setData(ClipboardData(text: x.text)); }
                  },
                ),
              );
            },
          )),
      Padding(padding: const EdgeInsets.all(12), child: Row(children: [
        Expanded(child: TextField(controller: _message, maxLines: 3, minLines: 1, decoration: const InputDecoration(hintText: '输入文字或 JSON…', border: OutlineInputBorder()))),
        IconButton(onPressed: _busy ? null : _sendFile, icon: const Icon(Icons.attach_file), tooltip: '发送文件'),
        IconButton.filled(onPressed: _busy ? null : _sendText, icon: const Icon(Icons.send), tooltip: '发送文本'),
      ])),
    ])),
  );
}
