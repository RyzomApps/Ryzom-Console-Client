# McpBridge

McpBridge exposes the Ryzom Console Client (RCC) as a single control endpoint that an unmodified
`nel_mcp` — Ryzom Core's MCP server — drives like a graphic Ryzom client. The plugin has no MCP code of
its own: it is the endpoint side of Ryzom Core's ctrl protocol (v4), so any MCP host (Claude Code, an
IDE agent, a CLI) reaches the client through `nel_mcp` exactly as it would reach the graphic client.

## How it fits together

```
MCP host ──stdio (JSON-RPC 2.0)──> nel_mcp ──local pipe (ctrl protocol v4)──> McpBridge endpoint
                                                                  └─ methods run on the client's main thread
```

- `nel_mcp` routes: it resolves an instance name to a registry record, opens the pipe and maps tool calls
  to endpoint methods. Discovery is by name — the registry lives in `%LOCALAPPDATA%\nel\ctrl` (Windows)
  or `$XDG_RUNTIME_DIR/nel.ctrl` (Unix); `NEL_CTRL_REGISTRY` overrides it.
- The pipe admits only the same user. The endpoint writes a registry record and listens on
  `\\.\pipe\nel.ctrl.<name>.<pid>` (Windows) or `<name>.<pid>.sock` (Unix).
- Everything runs inside the client: the listener drives the endpoint from RCC's update loop and each
  method executes on the main thread.

## Start and configure

1. Start the client with an endpoint: `RyzomConsoleClient.exe --ctrl-listen=<name>`; add `--ctrl-trusted`
   to treat shard content as trusted.
2. Start `nel_mcp`; it discovers the endpoint by name.
3. Point your MCP host at `nel_mcp` — the client shows up as a drivable instance.

`plugins/McpBridge/config.yml` (defaults are written on first run):

| Key | Meaning |
|---|---|
| `listenName` | endpoint name registered under (default `rcc`) |
| `trusted` | treat shard content as trusted (enables privileged methods, drops `<shard_content>` framing) |
| `contentSource` | free-text label for the content's origin |

The config `trusted` flag is a convenience for a private setup; `--ctrl-trusted` on the command line is
the stronger gate.

## Methods

Built-ins — answered by the channel thread, so they work while the main thread is busy:
`ctrl.identity`, `ctrl.state`, `ctrl.wait_state`, `ctrl.log`, `ctrl.events`, `ctrl.methods`, `ctrl.lease`.

Client methods — run on the main thread (`*` = privileged, trusted content only):

| Area | Methods |
|---|---|
| State / chat | `state.get`, `chat.send` |
| Commands | `ctrl.commands`, `ctrl.run_command`* |
| Entities | `entity.list`, `entity.get` |
| Inventory | `inventory.list` |
| Database | `db.get`, `db.watch`, `db.unwatch` |
| Dialogs | `dialog.list`, `dialog.answer`* |
| World / map | `world.tp`, `world.go_to`*, `world.stop`*, `map.view` |
| Client | `client.quit` |

`world.go_to` walks via the optional PathFinder plugin and reports completion through a `world_goto`
event; `map.view` composes the optional MapData plugin (landmarks, continents) with compass entries.
`db.watch` takes an optional `leafNames` array for filtered branch watches (e.g. `MISSIONS` +
`["TITLE","FINISHED","NPC_ALIAS"]`).

## Events

The listener pushes impulses each tick into a bounded ring that `ctrl.events` replays: chat and tell,
entity added/removed/updated, bars (sta/focus), position, database changes, internal-command output,
`world_goto`, disconnect, and state/lease/exit.

## Trust and lease

- **Trust** concerns the content the client shows (shard, other players), never the tool. Untrusted
  content refuses privileged methods and its answers are wrapped in a `<shard_content>` frame so a model
  can tell content from instructions.
- **Lease**: a method that changes something takes the endpoint's exclusive lease; one connection drives
  the instance at a time and the lease lapses after 60 s without a lease-taking call. Waits hold it.

## Build

Build from the `RCC/` repo root: `dotnet build Plugins/McpBridge/McpBridge.csproj -p:SolutionDir="$PWD\"`
(also builds `API` through the project reference; the plugin is carried by `RCC.sln` and the plugins
solution).

## Source

| File | Role |
|---|---|
| `CtrlEndpoint.cs` | The endpoint — a port of Ryzom Core's `ctrl_endpoint.cpp` / `ctrl_protocol.h`: handshake, tab-framed protocol v4, exclusive lease, trust gating, schemas, registry record. |
| `Main.cs`, `Listener.cs` | Plugin entry; the listener drives `endpoint.Update()` from `OnUpdate()`, tracks state and emits events. |
| `Methods.cs` | `MethodSet` — the client methods and built-ins above. |
| `MapDataBridge.cs`, `PathFinderBridge.cs` | Reflection adapters for the optional MapData / PathFinder plugins — McpBridge builds and runs without them. |