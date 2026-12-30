import 'package:flutter/material.dart';

import '../services/relay_settings.dart';

/// Dialog routes own their controllers until their exit animation has finished.
/// showDialog's Future resolves on pop, *before* the old route is deactivated.
class RelaySettingsDialog extends StatefulWidget {
  const RelaySettingsDialog({super.key, required this.initial});
  final RelaySettings initial;

  @override
  State<RelaySettingsDialog> createState() => _RelaySettingsDialogState();
}

class _RelaySettingsDialogState extends State<RelaySettingsDialog> {
  late RelayMode _mode = widget.initial.mode;
  late final TextEditingController _controller;
  String? _error;
  bool _closing = false;

  @override
  void initState() {
    super.initState();
    _controller = TextEditingController(
      text: widget.initial.customOrigin?.toString() ?? '',
    );
  }

  @override
  void dispose() {
    _controller.dispose();
    super.dispose();
  }

  void _finish([RelaySettings? settings]) {
    if (_closing) return;
    _closing = true;
    FocusScope.of(context).unfocus();
    Navigator.of(context).pop(settings);
  }

  void _save() {
    if (_closing) return;
    try {
      final value = _controller.text.trim();
      final endpoint = value.isEmpty ? null : RelaySettings.parseCustom(value);
      if (_mode == RelayMode.custom && endpoint == null) {
        throw const FormatException('请输入自建服务器地址');
      }
      _finish(RelaySettings(mode: _mode, customOrigin: endpoint));
    } on FormatException catch (e) {
      setState(() => _error = e.message);
    }
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
        title: const Text('异地中转服务器'),
        content: SingleChildScrollView(
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              const Text('局域网始终优先直连。仅异地连接使用此设置。'),
              RadioGroup<RelayMode>(
                groupValue: _mode,
                onChanged: (value) {
                  if (_closing || value == null) return;
                  setState(() {
                    _mode = value;
                    _error = null;
                  });
                },
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    for (final mode in RelayMode.values)
                      RadioListTile<RelayMode>(
                        value: mode,
                        title: Text(switch (mode) {
                          RelayMode.automatic => '自动选择（自建优先）',
                          RelayMode.free => '免费 Cloudflare',
                          RelayMode.custom => '我的服务器',
                        }),
                      ),
                  ],
                ),
              ),
              TextField(
                controller: _controller,
                keyboardType: TextInputType.url,
                autocorrect: false,
                onChanged: (_) {
                  if (!_closing && _error != null)
                    setState(() => _error = null);
                },
                decoration: InputDecoration(
                  labelText: '自建 WSS 地址',
                  hintText: 'wss://relay.example.com',
                  errorText: _error,
                ),
              ),
              const SizedBox(height: 8),
              const Text(
                '自建服务须先部署，并在电脑端配置同一地址。切换不会删除配对记录或会话。',
                style: TextStyle(fontSize: 12),
              ),
            ],
          ),
        ),
        actions: [
          TextButton(onPressed: _finish, child: const Text('取消')),
          FilledButton(onPressed: _save, child: const Text('保存')),
        ],
      );
}

/// Text input route for pairing and renaming. Results are immutable values,
/// not a controller which the caller may dispose during the exit transition.
class TextInputDialog extends StatefulWidget {
  const TextInputDialog({
    super.key,
    required this.title,
    required this.confirmLabel,
    this.initial = '',
    this.description,
    this.fieldLabel,
    this.maxLines = 1,
    this.maxLength,
    this.trim = false,
  });
  final String title, confirmLabel, initial;
  final String? description, fieldLabel;
  final int maxLines;
  final int? maxLength;
  final bool trim;
  @override
  State<TextInputDialog> createState() => _TextInputDialogState();
}

class _TextInputDialogState extends State<TextInputDialog> {
  late final _controller = TextEditingController(text: widget.initial);
  bool _closing = false;
  @override
  void dispose() {
    _controller.dispose();
    super.dispose();
  }

  void _finish([String? value]) {
    if (_closing) return;
    _closing = true;
    FocusScope.of(context).unfocus();
    Navigator.of(context).pop(value);
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
        title: Text(widget.title),
        content: SingleChildScrollView(
          child: Column(
            mainAxisSize: MainAxisSize.min,
            children: [
              if (widget.description != null) ...[
                Text(widget.description!),
                const SizedBox(height: 12),
              ],
              TextField(
                controller: _controller,
                maxLines: widget.maxLines,
                maxLength: widget.maxLength,
                decoration: widget.fieldLabel == null
                    ? null
                    : InputDecoration(labelText: widget.fieldLabel),
              ),
            ],
          ),
        ),
        actions: [
          TextButton(onPressed: _finish, child: const Text('取消')),
          FilledButton(
            onPressed: () => _finish(
                widget.trim ? _controller.text.trim() : _controller.text),
            child: Text(widget.confirmLabel),
          ),
        ],
      );
}

class ContactDialog extends StatefulWidget {
  const ContactDialog({super.key});
  @override
  State<ContactDialog> createState() => _ContactDialogState();
}

class _ContactDialogState extends State<ContactDialog> {
  final _name = TextEditingController(),
      _phone = TextEditingController(),
      _email = TextEditingController();
  bool _closing = false;
  @override
  void dispose() {
    _name.dispose();
    _phone.dispose();
    _email.dispose();
    super.dispose();
  }

  void _finish([(String, String, String)? result]) {
    if (_closing) return;
    _closing = true;
    FocusScope.of(context).unfocus();
    Navigator.of(context).pop(result);
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
        title: const Text('发送个人名片'),
        content: SingleChildScrollView(
          child: Column(
            mainAxisSize: MainAxisSize.min,
            children: [
              TextField(
                controller: _name,
                decoration: const InputDecoration(labelText: '姓名'),
              ),
              const SizedBox(height: 8),
              TextField(
                controller: _phone,
                keyboardType: TextInputType.phone,
                decoration: const InputDecoration(labelText: '电话'),
              ),
              const SizedBox(height: 8),
              TextField(
                controller: _email,
                keyboardType: TextInputType.emailAddress,
                decoration: const InputDecoration(labelText: '邮箱'),
              ),
            ],
          ),
        ),
        actions: [
          TextButton(onPressed: _finish, child: const Text('取消')),
          FilledButton(
            onPressed: () => _finish((_name.text, _phone.text, _email.text)),
            child: const Text('发送'),
          ),
        ],
      );
}
