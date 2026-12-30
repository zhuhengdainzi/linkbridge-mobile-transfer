import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/transfer_item.dart';
import 'package:linkbridge/widgets/latest_message_list.dart';

TransferItem message(int n, {String direction = 'pc', String? preview}) =>
    TransferItem.fromJson({
      'id': 'msg-$n',
      'kind': 'text',
      'direction': direction,
      'name': '',
      'size': 0,
      'sha256': '',
      'text': '消息$n',
      'time': DateTime.utc(2026, 12, 30, 0, n).toIso8601String(),
      'previewSha256': preview,
    });

void main() {
  testWidgets(
    'new records scroll to visual bottom, metadata does not, hidden peer does not',
    (tester) async {
      var items = List.generate(25, (i) => message(i)).reversed.toList();
      Widget build(
        List<TransferItem> rows, {
        bool active = true,
        String scope = 'private',
      }) => MaterialApp(
        home: Scaffold(
          body: LatestMessageList(
            items: rows,
            active: active,
            conversationKey: scope,
            itemBuilder: (_, i) => SizedBox(
              key: ValueKey(rows[i].id),
              height: 70,
              child: Text(rows[i].text),
            ),
          ),
        ),
      );
      await tester.pumpWidget(build(items));
      await tester.pumpAndSettle();
      final scrollable = tester.state<ScrollableState>(find.byType(Scrollable));
      expect(scrollable.position.pixels, scrollable.position.minScrollExtent);
      scrollable.position.jumpTo(220);
      await tester.pumpAndSettle();

      // Changing preview/progress metadata but not identities must not move the user.
      items = [message(24, preview: 'a' * 64), ...items.skip(1)];
      await tester.pumpWidget(build(items));
      await tester.pumpAndSettle();
      expect(scrollable.position.pixels, 220);

      // New incoming record => latest visual bottom immediately, even away from it.
      items = [message(25), ...items];
      await tester.pumpWidget(build(items));
      await tester.pumpAndSettle();
      expect(scrollable.position.pixels, scrollable.position.minScrollExtent);
      expect(find.text('消息25'), findsOneWidget);

      // A hidden chat can receive an event without stealing scroll/focus.
      scrollable.position.jumpTo(200);
      await tester.pumpAndSettle();
      items = [message(26), ...items];
      await tester.pumpWidget(build(items, active: false));
      await tester.pumpAndSettle();
      expect(scrollable.position.pixels, 200);
      await tester.pumpWidget(build(items, active: true));
      await tester.pumpAndSettle();
      expect(scrollable.position.pixels, scrollable.position.minScrollExtent);

      // Sending and conversation switches naturally keep the latest row visible.
      scrollable.position.jumpTo(200);
      await tester.pumpAndSettle();
      items = [message(27, direction: 'phone'), ...items];
      await tester.pumpWidget(build(items));
      await tester.pumpAndSettle();
      expect(scrollable.position.pixels, scrollable.position.minScrollExtent);
      scrollable.position.jumpTo(150);
      await tester.pumpAndSettle();
      await tester.pumpWidget(build(items, scope: 'group'));
      await tester.pumpAndSettle();
      expect(scrollable.position.pixels, scrollable.position.minScrollExtent);
      expect(tester.takeException(), isNull);
    },
  );
}
