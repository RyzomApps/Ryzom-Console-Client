# RCC TODO

## Object model (for multiple client instances in one process)
- remove all GetInstance() and add a reference to the client *(medium, ~50 call sites in 17 files, mostly mechanical)*
- non static ClientConfig *(medium-hard, ~140 accesses; risk: core4 tables frozen at type init)*
- ~~non static DatabaseManager~~ (done: root database per instance)
- action factory registry and impulse decode state per connection *(easy-medium, half a day)*
- ~~web transfer thread per client~~ (done)

## Missing features (not ported from the Ryzom client)
- ServerToLocalAutoCopy: class is complete but never wired up (inventory/exchange/context menu sync to the local database) *(medium: wiring + testing against live DB)*
- Entity observers for mission, team and animal databases *(medium: needs message handling for those DB trees)*
- ~~Remove entity: deregister database observers on entity removal~~ *(done: slot guards, target-slot clearing (C++ slotRemoved parity), backup-property and DB-entry reference cleanup)*
- HLState of creature sheets (lootable / harvestable flags on entities) *(easy)*
- PacketStamps: latency and retransmission bookkeeping in the connection *(medium-hard: C++ algorithm port, live-shard validation)*
- Long actions cannot be sent to the server (empty pack) *(easy-medium: wire format already known from unpack)*
- UDP datagram fragmentation over the proxied socket *(hard: rarely needed, only for oversized impulses)*
- Dynamic chat channels are not updated after joining *(medium)*
- Critical zone proposals: accept/decline commands *(easy: two impulse sends + a command)*
- Plugin loading via AssemblyLoadContext per plugin: isolate plugin dependencies, allow per-plugin versions, no "first load wins"; plugin.yml read without loading the assembly (PEReader) *(medium-hard: rework PluginClassLoader/PluginLoader; API stays in the default context for type identity)*

## Acknowledged gaps (fine as is for a console client)
- Phrase UI helpers (progression, success table, action regen) — no UI
- Smooth server tick prediction — not important without graphics
- Core4 ACHIEVEMENTS / TELEPORTER impulses — acknowledged only

## Housekeeping
- Remove the large commented-out C++ leftovers (sheet manager, string manager, web transfer, browse handler, user entity) *(easy but tedious, several hundred lines)*
- ~~Save string cache periodically~~ (flush timer, 60 s)
