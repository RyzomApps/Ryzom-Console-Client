# RCC TODO

## Object model (for multiple client instances in one process)
- ~~remove all GetInstance() and add a reference to the client~~ *(done: no static client accessor remains; loggers, DB nodes, message nodes, actions/decoder, proxy manager and commands all take their client/config/logger explicitly. `ConsoleIO.Channel` is deliberately static — console is a system binding)*
- ~~non static ClientConfig~~ *(done: instance class with `Load()` / `CreateDefault()`; injected via `RyzomClient.Config`; core4 tables moved to `Inventory.ItemSlotLayout` (static Atys/Core4 constants, selected once per client) and constructor params on `InventoryCategoryForCharacter`/`PhraseCom`/`PhraseSlot`)*
- ~~non static DatabaseManager~~ (done: root database per instance)
- ~~action factory registry and impulse decode state per connection~~ *(done: `ActionFactory` instance per NetworkConnection (process-wide code table + `RegisterBuiltins`); `ImpulseDecoder` instance per connection holding its own last-ack arrays; `ActionBlock` takes the factory)*
- ~~web transfer thread per client~~ (done)

## Missing features (not ported from the Ryzom client)
- Dynamic chat channels are not updated after joining *(medium; only worth it if channel-based chat handling is ever needed)*
- ServerToLocalAutoCopy: class is complete but never wired up (inventory/exchange/context menu sync to the local database) *(medium; solves a UI problem RCC does not have — keep as reference, do not wire)*
- ~~Remove entity: deregister database observers on entity removal~~ *(done: slot guards, target-slot clearing (C++ slotRemoved parity), backup-property and DB-entry reference cleanup)*
- ~~HLState of creature sheets (lootable / harvestable flags on entities)~~ *(done: CharacterSheet.HLState read as sint32 — C++ serialEnum parity, core4 sheet format identical; InitProperties switch per CCharacterCL::initProperties)*
- PacketStamps: latency and retransmission bookkeeping in the connection *(medium-hard: C++ algorithm port, live-shard validation)*
- ~~Long actions cannot be sent to the server (empty pack)~~ *(done: Pack = Serial(ref _value, _nbBits), C++ CActionSint64::pack parity; ActionBlock.Serial already validates declared size at pack time)*
- ~~Critical zone proposals: accept/decline commands~~ *(done: 'crzoneenter accept|decline' sends MISSION:ENTER_CRITICAL bool — CEnterCRZone parity; pending flag set by ASK_ENTER_CRITICAL, cleared by CLOSE_ENTER_CRITICAL)*
- UDP datagram fragmentation over the proxied socket *(hard: rarely needed, only for oversized impulses; MultiPart already covers the overflow case)*
- ~~Plugin loading via AssemblyLoadContext per plugin: isolate plugin dependencies, allow per-plugin versions, no "first load wins"; plugin.yml read without loading the assembly (PEReader)~~ — done: `PluginClassLoader` uses a per-plugin `AssemblyLoadContext` (API.dll resolves from the default context for type identity; private deps resolve from the plugin folder; `Close()` unloads); `GetPluginDescription`/`IsPluginCandidate` read PE metadata only
- Mission / team DB observers + NPC-icon parity: register branch observers on MISSIONS (npc_icon.cpp is the C++ template: mission start/stop leaves, npc alias, skill/inventory prerequisites); RCC has the observing infrastructure, only registration + evaluation are missing *(medium; highest remaining value — feeds mission availability to map.view / future missions.list)* — API groundwork done: `IDatabaseManager.Subscribe(path, leafNames, onChange)` + `Unsubscribe(path, leafNames)` expose the filtered branch observer (C++ positiveLeafNameFilter), and McpBridge `db.watch` accepts `leafNames`
- ~~Expose MapFogChunks / MapMarks / TargetWeakness / OnlinePlayerNames via INetworkManager (or a small IMapInfoProvider interface) so plugins stop casting to the internal NetworkManager~~ *(done: explicit interface implementations on NetworkManager; MapMarkEntry struct moved to API.Network)*

## Acknowledged gaps (fine as is for a console client)
- Phrase UI helpers (progression, success table, action regen) — no UI
- Smooth server tick prediction — not important without graphics
- Core4 ACHIEVEMENTS / TELEPORTER impulses — acknowledged only

## Housekeeping
- ~~Remove the large commented-out C++ leftovers (sheet manager, string manager, web transfer, browse handler, user entity)~~ (done: ~1100 lines removed; stale WebIG test fixed)
- ~~Save string cache periodically~~ (flush timer, 60 s)
