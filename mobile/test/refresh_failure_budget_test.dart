import 'dart:async';
import 'dart:io';
import 'package:flutter_test/flutter_test.dart';
import 'package:linkbridge/services/refresh_failure_budget.dart';

void main() {
  test(
      'first temporary failure keeps existing online state, second disconnects',
      () {
    final budget = RefreshFailureBudget();
    expect(
        budget.shouldDisconnect(TimeoutException('read timed out')), isFalse);
    expect(budget.awaitingRetry, isTrue);
    expect(budget.shouldDisconnect(const SocketException('network changed')),
        isTrue);
    expect(budget.awaitingRetry, isFalse);
  });
  test('a successful refresh resets the consecutive error counter', () {
    final budget = RefreshFailureBudget();
    expect(
        budget.shouldDisconnect(const SocketException('temporary')), isFalse);
    budget.reset();
    expect(budget.awaitingRetry, isFalse);
    expect(budget.shouldDisconnect(TimeoutException('new temporary failure')),
        isFalse);
    expect(budget.awaitingRetry, isTrue);
  });
  test(
      'certificate, identity, untrusted HTTP or protocol errors fail immediately',
      () {
    final budget = RefreshFailureBudget();
    for (final error in [
      const HandshakeException('bad certificate'),
      const HttpException('电脑端返回 401'),
      const HttpException('电脑端返回 403'),
      const FormatException('wrong response'),
    ]) {
      expect(budget.shouldDisconnect(error), isTrue);
      expect(budget.awaitingRetry, isFalse);
    }
    expect(budget.shouldDisconnect(const HttpException('电脑端返回 503')), isFalse);
    expect(
        budget.shouldDisconnect(const HttpException(
            'Connection closed before full header received')),
        isTrue);
  });
}
