#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SATURN_BIN_DIR="${SATURN_BIN_DIR:-$ROOT/../saturn/target/release}"
SERVER_BIN="$SATURN_BIN_DIR/saturn-server"
CLIENT_BIN="$SATURN_BIN_DIR/saturn-client"

if [[ ! -x "$SERVER_BIN" || ! -x "$CLIENT_BIN" ]]; then
  echo "Build saturn-server and saturn-client first (cargo build --release --workspace in saturn/)." >&2
  exit 1
fi

TMP="$(mktemp -d)"
cleanup() {
  kill ${SRV_PID:-} ${TARGET_PID:-} 2>/dev/null || true
  rm -rf "$TMP"
}
trap cleanup EXIT
DEV_OUT="$("$CLIENT_BIN" --generate-device)"
DEV_KEY="$(echo "$DEV_OUT" | awk '/device-key:/{print $2}')"
DEV_PUB="$(echo "$DEV_OUT" | awk '/device-pub:/{print $2}')"
"$SERVER_BIN" keygen --out "$TMP/server.key" >/dev/null
cat >"$TMP/server.toml" <<EOF
listen_udp = "127.0.0.1:14433"
listen_tcp = "127.0.0.1:14433"
stealth = true
[tls]
server_key_file = "$TMP/server.key"
sni = "localhost"
[egress]
allow_private = true
[[devices]]
name = "mac-e2e"
public_key = "$DEV_PUB"
enabled = true
EOF
cat >"$TMP/target.py" <<'PY'
from http.server import BaseHTTPRequestHandler, HTTPServer

class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        body = b"st-e2e-target-ok"
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass

HTTPServer(("127.0.0.1", 18080), Handler).serve_forever()
PY
python3 "$TMP/target.py" &
TARGET_PID=$!
"$SERVER_BIN" --config "$TMP/server.toml" >"$TMP/server.log" 2>&1 &
SRV_PID=$!
for _ in {1..50}; do
  if curl --fail --silent --noproxy '*' "http://127.0.0.1:18080/" >/dev/null 2>&1 \
    && grep -q 'tls cert sha256:' "$TMP/server.log" 2>/dev/null; then
    break
  fi
  sleep 0.2
done
PIN="$(awk '/tls cert sha256:/{print $4}' "$TMP/server.log" | head -n1)"
test -n "$PIN"
LINK="saturn://v1?addr=127.0.0.1:14433&sni=localhost&pin=${PIN}&key=${DEV_KEY}&transport=auto&stealth=1#MacE2E"
dotnet run --project "$ROOT/tests/Saturn.Mac.E2E/Saturn.Mac.E2E.csproj" -- "$LINK" "$SATURN_BIN_DIR" "http://127.0.0.1:18080/"
