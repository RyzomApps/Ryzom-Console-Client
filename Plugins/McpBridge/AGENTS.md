# AGENTS.md — McpBridge

Development guide for the McpBridge plugin. User-facing docs and the method reference: `README.md`.

## Architecture

`Main : Plugin` (entry) → `Listener : ListenerBase` (drives the endpoint) → `CtrlEndpoint` + `MethodSet`.

- **Main** builds the `Listener` and the endpoint from `config.yml`.
- **Listener** drives `endpoint.Update()` from `OnUpdate()` on the main thread, maps RCC state to the
  endpoint state each tick, forwards chat / entity / bars / position / db / internal-command impulses as
  events, and shuts the `MethodSet` down before the endpoint stops.
- **CtrlEndpoint** is the transport: handshake, tab-framed protocol v4, exclusive lease, trust gating,
  argument-schema validation, registry record. It is a port of Ryzom Core's `ctrl_endpoint.cpp` — keep it
  wire-compatible with the C++ endpoint and `nel_mcp`.
- **MethodSet** is an instance class owned by the Listener; it registers the methods and holds the
  endpoint plus the watched-DB paths.

## Conventions

- Slim, optimized, human-readable, good object model: small cohesive classes, clear ownership wired
  through constructors, one public type per file, no framework abstractions beyond a real requirement.
- No static classes in plugin code — instance classes owned via constructors. The one exception is the
  ported `CtrlEndpoint.cs`, which keeps its static helpers (`CtrlLimits`, `CtrlRegistry`); change it
  deliberately, not casually.
- Touch game state only on the main thread (marshal with `IClient.InvokeOnMainThread`); long-running work
  uses the endpoint's existing poll/cancel hooks — no worker threads on game state.
- Listeners only push impulses into the endpoint's bounded event ring; never keep a parallel event log.
- The endpoint and the RCC API already cover the usual patterns (command, ring buffer, snapshot,
  producer-consumer) — extend what is there, add nothing new.

## Adding a method

Register it in `MethodSet` with an argument schema (`CtrlSchema`) and a `CtrlFunctionMethod` delegate
(`Call`, optional `Poll` / `Cancel`). Mark it read-only or privileged as fits; privileged methods run
only under trusted content. Split `Methods.cs` into per-group files if it grows.

## Build

Build from the `RCC/` repo root: `dotnet build Plugins/McpBridge/McpBridge.csproj -p:SolutionDir="$PWD\"`
(also builds `API` via the project reference; the plugin is carried by `RCC.sln` and the plugins
solution). Never commit build output (`bin/`, `obj/`).

## Testing

Drive it with an unmodified `nel_mcp`: start the client with `--ctrl-listen=<name>`, run `nel_mcp`, and
exercise the methods over MCP. Check handshake, lease refusal, trust gating (`<shard_content>` framing)
and the event ring.