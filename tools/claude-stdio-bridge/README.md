# Claude stdio bridge

A tiny shell-friendly client for the RoslynCodeLens MCP server, for environments
where the server is not registered as an MCP server (e.g. an ad-hoc Claude Code
session, CI scripts, or plain terminal use). The driver starts the server once,
keeps the loaded solution warm, and serves tool calls through a FIFO.

## Start

```bash
# Build the server once
dotnet build src/RoslynCodeLens -c Release

# Start the driver (loads the solution, then serves requests until killed)
nohup python3 tools/claude-stdio-bridge/driver.py /path/to/Your.slnx > /tmp/rcl-driver.out 2>&1 &

# Wait until the solution is loaded
until [ -f "/tmp/rcl-bridge-$USER/ready" ]; do sleep 5; done
```

Solution load takes on the order of a minute for large solutions; background
project compilation continues afterwards, but tools already respond during it.

## Call tools

```bash
BRIDGE=tools/claude-stdio-bridge

$BRIDGE/rcl.sh list_solutions
$BRIDGE/rcl.sh search_symbols '{"query": "TenantProvider", "limit": 10}'
$BRIDGE/rcl.sh go_to_definition '{"symbol": "MyNamespace.MyClass"}'
$BRIDGE/rcl.sh find_implementations '{"symbol": "ICommandHandler"}'
$BRIDGE/rcl.sh __list__       # tools/list: all tool names + input schemas
$BRIDGE/rcl.sh __shutdown__   # stop driver + server
```

Configuration via environment variables: `RCL_DLL` (server dll path),
`RCL_RUNTIME_DIR` (FIFO/response dir, default `/tmp/rcl-bridge-$USER`),
`RCL_TIMEOUT` (per-call seconds, default 180).

## Gotchas

- **Check parameter names against `__list__` schemas** — most symbol tools take
  `symbol` / `query` and `limit`.
- **Send requests serially.** Parallel writers on one FIFO can lose lines to
  open/close races. The driver handles each request on its own thread, so a
  slow call does not block the next one, but submit them one at a time.
- **Run exactly one driver per runtime dir.** A second driver recreates the
  FIFO and the two processes steal each other's requests.
- `get_symbol_context` on widely-referenced types walks references across the
  whole workspace and can take minutes on large solutions; prefer
  `go_to_definition` / `search_symbols` for lookups.
