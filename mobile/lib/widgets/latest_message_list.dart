import 'package:flutter/material.dart';

import '../services/transfer_item.dart';

/// The chat list is reversed: minScrollExtent (normally zero) is the latest
/// message at the visual bottom. Only a genuinely new message, activating a
/// conversation, or a conversation change requests a new bottom position.
class LatestMessageList extends StatefulWidget {
  const LatestMessageList({
    super.key,
    required this.items,
    required this.active,
    required this.conversationKey,
    required this.itemBuilder,
  });
  final List<TransferItem> items;
  final bool active;
  final String conversationKey;
  final IndexedWidgetBuilder itemBuilder;

  @override
  State<LatestMessageList> createState() => _LatestMessageListState();
}

class _LatestMessageListState extends State<LatestMessageList> {
  final _scroll = ScrollController(keepScrollOffset: false);
  bool _scheduled = false;

  @override
  void initState() {
    super.initState();
    _requestLatest();
  }

  @override
  void didUpdateWidget(covariant LatestMessageList oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (!widget.active) return;
    final oldIds = oldWidget.items.map((item) => item.id).toSet();
    if (!oldWidget.active ||
        oldWidget.conversationKey != widget.conversationKey ||
        widget.items.any((item) => !oldIds.contains(item.id))) {
      _requestLatest();
    }
  }

  void _requestLatest() {
    if (!widget.active || _scheduled) return;
    _scheduled = true;
    WidgetsBinding.instance.addPostFrameCallback((_) {
      _scheduled = false;
      if (!mounted || !widget.active || !_scroll.hasClients) return;
      final position = _scroll.position;
      if (position.hasContentDimensions &&
          position.pixels != position.minScrollExtent) {
        _scroll.jumpTo(position.minScrollExtent);
      }
    });
  }

  @override
  void dispose() {
    _scroll.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => ListView.builder(
    controller: _scroll,
    primary: false,
    reverse: true,
    keyboardDismissBehavior: ScrollViewKeyboardDismissBehavior.onDrag,
    padding: const EdgeInsets.fromLTRB(12, 8, 12, 10),
    itemCount: widget.items.length,
    itemBuilder: widget.itemBuilder,
    findChildIndexCallback: (key) {
      final index = widget.items.indexWhere((item) => ValueKey(item.id) == key);
      return index < 0 ? null : index;
    },
  );
}
