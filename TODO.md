# RCC TODO

## Object model (for multiple client instances in one process)
- remove all GetInstance() and add a reference to the client
- non static ClientConfig
- non static DatabaseManager
- action factory registry and impulse decode state per connection
- web transfer thread per client

## Missing features (not ported from the Ryzom client)
- ServerToLocalAutoCopy: class is complete but never wired up (inventory/exchange/context menu sync to the local database)
- Entity observers for mission, team and animal databases
- Remove entity: deregister database observers on entity removal
- HLState of creature sheets (lootable / harvestable flags on entities)
- PacketStamps: latency and retransmission bookkeeping in the connection
- Long actions cannot be sent to the server (empty pack)
- UDP datagram fragmentation over the proxied socket
- Dynamic chat channels are not updated after joining
- Critical zone proposals: accept/decline commands

## Acknowledged gaps (fine as is for a console client)
- Phrase UI helpers (progression, success table, action regen) — no UI
- Smooth server tick prediction — not important without graphics
- Core4 ACHIEVEMENTS / TELEPORTER impulses — acknowledged only

## Housekeeping
- Remove the large commented-out C++ leftovers (sheet manager, string manager, web transfer, browse handler, user entity)
- ~~Save string cache periodically~~ (flush timer, 60 s)
