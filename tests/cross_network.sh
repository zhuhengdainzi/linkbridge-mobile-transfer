#!/usr/bin/env bash
# Real routed network data-plane simulation. No external VPN account, relay, or public port.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
RUN_UID="$(id -u)"
RUN_GID="$(id -g)"
DOTNET_BIN="$(command -v dotnet)"
DOTNET_DIR="${DOTNET_ROOT:-$(dirname "$(readlink -f "$DOTNET_BIN")")}"
RUN_HOME="$HOME"
DART_PATH="$PATH"
TMP="$(mktemp -d)"
PC="lbpc-$$"; PHONE="lbphone-$$"; ROUTER="lbrouter-$$"
HOST_PID=""
cleanup() {
  if [[ -n "$HOST_PID" ]]; then kill "$HOST_PID" 2>/dev/null || true; fi
  sudo ip netns del "$PHONE" 2>/dev/null || true
  sudo ip netns del "$PC" 2>/dev/null || true
  sudo ip netns del "$ROUTER" 2>/dev/null || true
  rm -rf "$TMP"
}
trap cleanup EXIT
for ns in "$PC" "$PHONE" "$ROUTER"; do
  sudo ip netns add "$ns"
  sudo ip -n "$ns" link set lo up
done
# Shared LAN is initially available.
sudo ip link add lpc type veth peer name lphone
sudo ip link set lpc netns "$PC"
sudo ip link set lphone netns "$PHONE"
sudo ip -n "$PC" addr add 192.168.55.1/30 dev lpc
sudo ip -n "$PHONE" addr add 192.168.55.2/30 dev lphone
sudo ip -n "$PC" link set lpc up
sudo ip -n "$PHONE" link set lphone up
# Distinct routed overlay address spaces, not a shared Layer-2 segment.
sudo ip link add mpc type veth peer name rleft
sudo ip link set mpc netns "$PC"
sudo ip link set rleft netns "$ROUTER"
sudo ip link add mphone type veth peer name rright
sudo ip link set mphone netns "$PHONE"
sudo ip link set rright netns "$ROUTER"
sudo ip -n "$PC" addr add 100.74.1.1/30 dev mpc
sudo ip -n "$ROUTER" addr add 100.74.1.2/30 dev rleft
sudo ip -n "$PHONE" addr add 100.74.2.1/30 dev mphone
sudo ip -n "$ROUTER" addr add 100.74.2.2/30 dev rright
for pair in "$PC mpc" "$PHONE mphone" "$ROUTER rleft" "$ROUTER rright"; do
  read -r ns nic <<< "$pair"; sudo ip -n "$ns" link set "$nic" up
done
sudo ip netns exec "$ROUTER" sysctl -q -w net.ipv4.ip_forward=1
sudo ip -n "$PC" route add 100.74.2.0/30 via 100.74.1.2
sudo ip -n "$PHONE" route add 100.74.1.0/30 via 100.74.2.2
# Add a fake proxy adapter to exercise real interface filtering.
sudo ip -n "$PC" addr add 198.18.0.1/24 dev lpc
cd "$ROOT"
dotnet build desktop/LinkBridge.Host -c Release
python - "$TMP/pc-source.bin" <<'PY'
import sys
open(sys.argv[1], 'wb').write(bytes(i % 251 for i in range(8192)))
PY
mkfifo "$TMP/input"; exec 3<>"$TMP/input"
# Host and phone run as ordinary runner user inside their own network namespaces.
sudo -n ip netns exec "$PC" setpriv --reuid "$RUN_UID" --regid "$RUN_GID" --init-groups env HOME="$RUN_HOME" PATH="$DART_PATH" DOTNET_ROOT="$DOTNET_DIR" "$DOTNET_BIN" "$ROOT/desktop/LinkBridge.Host/bin/Release/net10.0/LinkBridge.Host.dll" "$TMP/store" 17443 <"$TMP/input" >"$TMP/host.log" 2>&1 &
HOST_PID=$!
host_failure() {
  # Show actual error without ephemeral PIN/key or pairing link.
  sed -E 's#linkbridge://[^[:space:]]+#<pairing-redacted>#g; s/[0-9a-fA-F]{64}/<credential-redacted>/g' "$TMP/host.log" >&2
  echo "Host did not start" >&2
  exit 1
}
# Never print the full ephemeral PIN/key to CI logs.
for i in $(seq 1 30); do
  if grep -q '^linkbridge://192.168.55.1:17443?' "$TMP/host.log"; then break; fi
  if ! kill -0 "$HOST_PID" 2>/dev/null; then host_failure; fi
  sleep 1
done
grep -q '^linkbridge://192.168.55.1:17443?' "$TMP/host.log" || host_failure
PAIRING="$(grep -m1 '^linkbridge://192.168.55.1:17443?' "$TMP/host.log")"
if [[ "$PAIRING" != *100.74.1.1* || "$PAIRING" == *198.18.0.1* ]] || grep -q '^linkbridge://198.18.0.1:' "$TMP/host.log"; then
  echo 'Incorrect network address advertisement'; exit 1
fi
printf 'pc-message\n/file %s\n' "$TMP/pc-source.bin" >&3
for i in $(seq 1 10); do
  if find "$TMP/store/Transfers" -name '*.json' | grep -q . && [[ "$(find "$TMP/store/Transfers" -name '*.json' | wc -l)" -ge 2 ]]; then break; fi
  sleep 1
done
cd "$ROOT/mobile"
# Explicit --no-pub because the sandbox network intentionally lacks internet access.
run_phone() {
  sudo -n ip netns exec "$PHONE" setpriv --reuid "$RUN_UID" --regid "$RUN_GID" --init-groups env HOME="$RUN_HOME" PATH="$DART_PATH" CI=true FLUTTER_SUPPRESS_ANALYTICS=true \
    LINKBRIDGE_TEST_PAIRING="$PAIRING" LINKBRIDGE_TEST_PHASE="$1" \
    flutter test --no-pub test/cross_network_live_test.dart
}
run_phone LAN
sudo ip -n "$PHONE" link set lphone down
sudo ip -n "$PHONE" addr del 192.168.55.2/30 dev lphone
if sudo ip -n "$PHONE" route get 192.168.55.1 >/dev/null 2>&1; then
  echo 'LAN route unexpectedly remains reachable'; exit 1
fi
sudo ip -n "$PHONE" route get 100.74.1.1 >/dev/null
run_phone WAN
printf '/quit\n' >&3
wait "$HOST_PID"; HOST_PID=""
echo 'PASS: distinct network namespaces, LAN physically disconnected, same pairing remote routed HTTPS text/file roundtrips and proxy filter.'
