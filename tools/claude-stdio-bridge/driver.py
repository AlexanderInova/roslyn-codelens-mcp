#!/usr/bin/env python3
"""Persistent stdio JSON-RPC driver for the RoslynCodeLens MCP server.

Lets shell-based agents (e.g. Claude Code without MCP registration) call the
server's tools through a FIFO without paying the solution-load cost per call.

Usage:
    python3 driver.py [solution.sln|.slnx ...]

Environment:
    RCL_DLL          Path to RoslynCodeLens.dll
                     (default: <repo>/src/RoslynCodeLens/bin/Release/net10.0/RoslynCodeLens.dll)
    RCL_RUNTIME_DIR  Directory for the FIFO, responses, and logs
                     (default: /tmp/rcl-bridge-$USER)

Protocol (see rcl.sh for a ready-made client):
    Write one JSON line to $RCL_RUNTIME_DIR/req.pipe:
        {"id": "<token>", "tool": "<name>", "args": {...}, "timeout": 180}
    The response is written to $RCL_RUNTIME_DIR/resp/<token>.json.
    Special tools: "__list__" (tools/list), "__shutdown__" (stop driver+server).

Notes:
    - Send requests one at a time. Multiple concurrent FIFO writers can lose
      lines to open/close races.
    - "ready" (in the runtime dir) is written once the server finished loading
      the solution(s) and answered `initialize`.
"""
import json
import os
import signal
import subprocess
import sys
import threading

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
DLL = os.environ.get(
    "RCL_DLL",
    os.path.join(REPO_ROOT, "src", "RoslynCodeLens", "bin", "Release", "net10.0", "RoslynCodeLens.dll"),
)
BASE = os.environ.get("RCL_RUNTIME_DIR", f"/tmp/rcl-bridge-{os.environ.get('USER', 'default')}")
FIFO = os.path.join(BASE, "req.pipe")
RESP = os.path.join(BASE, "resp")
LOG = os.path.join(BASE, "server.log")
READY = os.path.join(BASE, "ready")

os.makedirs(RESP, exist_ok=True)
if os.path.exists(FIFO):
    os.remove(FIFO)
os.mkfifo(FIFO)
if os.path.exists(READY):
    os.remove(READY)

proc = subprocess.Popen(
    ["dotnet", DLL, *sys.argv[1:]],
    stdin=subprocess.PIPE,
    stdout=subprocess.PIPE,
    stderr=open(LOG, "w"),
    text=True,
    bufsize=1,
)


def _shutdown(signum, frame):
    proc.terminate()
    sys.exit(0)


# Don't leak the server when the driver is killed.
signal.signal(signal.SIGTERM, _shutdown)
signal.signal(signal.SIGINT, _shutdown)

lock = threading.Lock()
pending = {}  # jsonrpc id -> {"event": Event, "result": message}


def reader():
    for line in proc.stdout:
        line = line.strip()
        if not line:
            continue
        try:
            msg = json.loads(line)
        except json.JSONDecodeError:
            continue
        mid = msg.get("id")
        if mid is not None and mid in pending:
            pending[mid]["result"] = msg
            pending[mid]["event"].set()


threading.Thread(target=reader, daemon=True).start()

_next_id = [1]


def rpc(method, params, timeout=180):
    with lock:
        mid = _next_id[0]
        _next_id[0] += 1
        holder = {"event": threading.Event(), "result": None}
        pending[mid] = holder
        proc.stdin.write(json.dumps({"jsonrpc": "2.0", "id": mid, "method": method, "params": params}) + "\n")
        proc.stdin.flush()
    if not holder["event"].wait(timeout):
        return {"error": {"message": f"timeout after {timeout}s waiting for {method}"}}
    return holder["result"]


def notify(method, params=None):
    with lock:
        msg = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            msg["params"] = params
        proc.stdin.write(json.dumps(msg) + "\n")
        proc.stdin.flush()


# Blocks until the server has loaded the solution(s) and responds.
init = rpc(
    "initialize",
    {
        "protocolVersion": "2024-11-05",
        "capabilities": {},
        "clientInfo": {"name": "claude-stdio-bridge", "version": "1.0"},
    },
    timeout=1800,
)
notify("notifications/initialized")

with open(READY, "w") as f:
    json.dump(init, f)


def handle(req):
    token = req["id"]
    if req.get("tool") == "__list__":
        res = rpc("tools/list", {})
    else:
        res = rpc(
            "tools/call",
            {"name": req["tool"], "arguments": req.get("args", {})},
            timeout=req.get("timeout", 180),
        )
    tmp = os.path.join(RESP, f"{token}.json.tmp")
    with open(tmp, "w") as out:
        json.dump(res, out, indent=1)
    os.replace(tmp, os.path.join(RESP, f"{token}.json"))


# Each request runs on its own thread so one slow call cannot block the queue.
while True:
    with open(FIFO) as f:
        for line in f:
            line = line.strip()
            if not line:
                continue
            try:
                req = json.loads(line)
            except json.JSONDecodeError:
                print(f"[bridge] dropping malformed request line: {line[:200]}", file=sys.stderr, flush=True)
                continue
            if req.get("tool") == "__shutdown__":
                token = req.get("id", "shutdown")
                tmp = os.path.join(RESP, f"{token}.json.tmp")
                with open(tmp, "w") as out:
                    json.dump({"result": {"content": [{"type": "text", "text": "shutting down"}]}}, out)
                os.replace(tmp, os.path.join(RESP, f"{token}.json"))
                proc.terminate()
                sys.exit(0)
            threading.Thread(target=handle, args=(req,), daemon=True).start()
