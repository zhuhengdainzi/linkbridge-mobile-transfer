#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
TMP="$(mktemp -d)"
PID=""
cleanup(){ if [[ -n "$PID" ]]; then kill "$PID" 2>/dev/null || true; fi; rm -rf "$TMP"; }
trap cleanup EXIT
cp "$ROOT/tests/relay_workerd.mjs" "$TMP/run.mjs"
npm install --no-audit --no-fund --prefix "$TMP" miniflare@4.20260730.0
python -m venv "$TMP/venv"
"$TMP/venv/bin/pip" install 'websockets==16.0'
node "$TMP/run.mjs" "$ROOT/relay/src/index.js" >"$TMP/workerd.log" 2>&1 &
PID=$!
for i in $(seq 1 20); do
  if curl -fsS --noproxy '*' http://127.0.0.1:17781/healthz >/dev/null; then break; fi
  sleep 1
done
curl -fsS --noproxy '*' http://127.0.0.1:17781/healthz
export LINKBRIDGE_TEST_ENROLLMENT=local-test-activation-not-production
export LINKBRIDGE_RELAY_TEST_ORIGIN=ws://127.0.0.1:17781
export NO_PROXY="127.0.0.1,localhost,${NO_PROXY:-}"
cd "$ROOT"
dotnet build desktop/LinkBridge.Host -c Release
"$TMP/venv/bin/python" tests/relay_smoke.py
python tests/run_flutter_relay.py
