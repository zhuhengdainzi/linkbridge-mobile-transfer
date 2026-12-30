enum PeerConnectionPhase { disconnected, connecting, online, checking, offline, paused }

/// PC status is independent of the cloud mailbox. Only authenticated success
/// marks a PC online; one transient failure is a visible verification state.
class PeerConnectionStatus {
  PeerConnectionPhase phase = PeerConnectionPhase.disconnected;
  bool _wasOnline = false;
  bool _outageNotified = false;
  bool get online => phase == PeerConnectionPhase.online;
  String label({bool retrying = false}) => switch (phase) {
    PeerConnectionPhase.disconnected => '未连接',
    PeerConnectionPhase.connecting => '正在连接',
    PeerConnectionPhase.online => '在线',
    PeerConnectionPhase.checking => '正在检测连接（1/2）',
    PeerConnectionPhase.offline => retrying ? '已离线 · 正在重连' : '已离线',
    PeerConnectionPhase.paused => '已断开',
  };
  /// At most one notice per confirmed outage and recovery.
  String? transition(PeerConnectionPhase next) {
    if (next == phase) return null;
    phase = next;
    switch (next) {
      case PeerConnectionPhase.online:
        final recovered = _wasOnline && _outageNotified;
        _wasOnline = true;
        _outageNotified = false;
        return recovered ? '电脑连接已恢复' : null;
      case PeerConnectionPhase.offline:
        if (_wasOnline && !_outageNotified) {
          _outageNotified = true;
          return '电脑连接已断开，将自动重连';
        }
        return null;
      case PeerConnectionPhase.paused:
        _wasOnline = false;
        _outageNotified = false;
        return null;
      default:
        return null;
    }
  }
}
