#!/usr/bin/env bash
# Call a RoslynCodeLens MCP tool via the persistent stdio bridge (driver.py).
#
# Usage:
#   rcl.sh <tool-name> ['<json-args>']      # args default to {}
#   rcl.sh __list__                         # tools/list (names + input schemas)
#   rcl.sh __shutdown__                     # stop driver + server
#
# Environment:
#   RCL_RUNTIME_DIR  Runtime dir of the driver (default: /tmp/rcl-bridge-$USER)
#   RCL_TIMEOUT      Seconds to wait for a response (default: 180)
#
# Examples:
#   rcl.sh search_symbols '{"query": "TenantProvider", "limit": 10}'
#   rcl.sh go_to_definition '{"symbol": "Auex.Tenancy.Tenant"}'
#   rcl.sh find_implementations '{"symbol": "ICommandHandler"}'
#
# Note: send requests one at a time; parallel invocations can lose FIFO lines.
set -euo pipefail

BASE="${RCL_RUNTIME_DIR:-/tmp/rcl-bridge-${USER:-default}}"
TIMEOUT="${RCL_TIMEOUT:-180}"
TOOL="$1"
ARGS="${2:-}"
if [ -z "$ARGS" ]; then
  ARGS='{}'
fi

if [ ! -p "$BASE/req.pipe" ]; then
  echo "ERROR: $BASE/req.pipe not found - is driver.py running?" >&2
  exit 1
fi

TOKEN="$(date +%s%N)-$$"
RESP="$BASE/resp/$TOKEN.json"

printf '%s\n' "{\"id\": \"$TOKEN\", \"tool\": \"$TOOL\", \"args\": $ARGS, \"timeout\": $TIMEOUT}" > "$BASE/req.pipe"

for _ in $(seq 1 $((TIMEOUT * 2 + 10))); do
  [ -f "$RESP" ] && break
  sleep 0.5
done
if [ ! -f "$RESP" ]; then
  echo "ERROR: no response for $TOOL within ${TIMEOUT}s" >&2
  exit 1
fi

python3 - "$RESP" <<'EOF'
import json, sys
msg = json.load(open(sys.argv[1]))
result = msg.get("result")
if result and "content" in result:
    for c in result["content"]:
        if c.get("type") == "text":
            t = c["text"]
            try:
                print(json.dumps(json.loads(t), indent=1))
            except Exception:
                print(t)
    if result.get("isError"):
        print("(isError=true)", file=sys.stderr)
else:
    print(json.dumps(msg, indent=1))
EOF
rm -f "$RESP"
