# TEMP_DEBUG — inventory of temporary diagnostic code

All temporary diagnostics carry a `// TEMP` marker in code. This file is the single
registry: every insert, its purpose, findings, and the removal checklist.
Nothing here may be committed to `main` — remove all entries before commit.
(The registry file itself may live on as a session log; the `// TEMP` code may not.)

## Session 2026-02: core4 PHRASE:DOWNLOAD decode failure — RESOLVED

Root cause (two independent divergences of the deployed core4 server from the repo C++ source):

1. **`CSPhraseCom::serial` on the deployed core4 server does not write `IconIndex`**
   (field added in later Ryzom code; atys-live source also has no icon in serial, but RCC
   historically serialized it against atys, so it is kept for atys mode).
   RCC reading it anyway shifted every following field by 8 bits — the visible
   `Index was outside the bounds of the array` / garbage slot values (`512`, `25088`).
2. **`CSPhraseSlot::KnownSlot` is `uint32` on the deployed core4 server** (repo C++ says
   `uint16`; deployed build predates/differs).

Verification: full Python bit-decode of the 743-byte impulse with layout
`u32 count + [u32 nameLen + name + u32 brickCnt + u16 bricks×n + u32 KnownSlot + u32 SheetId]×20
+ u32 memCount + [u8 + u8 + u16]×20` consumed 5939 of 5944 bits (5 spare) and produced
coherent data: slots 2..21 sequential, real phrase names ("Fyros Armor Crafting 1",
"Increase Damage 1", "New Action 1..6", "Create Sap Crystal 1"), sheet-build entries
(sheet != 0, empty name) vs learned-name entries alternating exactly as the server sends them.
Live run 13 after both fixes: 20/20 phrases logged valid, memorized list parsed,
**no callback failures anywhere in the session**.

Also confirmed during tracing (via `[SELECT]` trace, removed again):
- Deployed core4 root selection: 6 bits; PHRASE at root index 31, DOWNLOAD at PHRASE index 7
  (STRING_MANAGER at 28 — GUILD now at 29 and `GUILD:UPDATE_PLAYER_TITLE` idx 17 selects AND
  decodes without error in the deployed tree). STRING_MANAGER gained RELOAD_CACHE/PHRASE_SEND children.
- MultiPart reassembly is correct: DOWNLOAD arrives as multipart number 6, 21 blocks; assembled
  BMS 743 bytes, selection starts at bit 11 as expected.

### Live diagnostics (ALL REMOVED 2026-02 — verified by `grep -rn "// TEMP" RCC/Client` = empty,
`grep -rn "DIAG" RCC/Client` = empty)

| # | File | Marker | Purpose | Status |
|---|------|--------|---------|--------|
| 1 | `Client/Network/NetworkManager.cs` `ImpulsePhraseDownload()` | `// TEMP` | stream bytes/pos + full hex dump (`[DIAG DOWNLOAD]`, `[DIAG HEX]`) | removed |
| 2 | same, after count read | `// TEMP` | known-phrase count | removed |
| 3 | same, entry loop | `// TEMP` | per-entry `[DIAG PH]` decode trace | removed |
| 4 | `Client/Network/NetworkConnection.cs` multipart action | `// TEMP` | `[DIAG MP]` part/nbBlock/cont | removed |
| 5 | same, generic action | `// TEMP` | `[DIAG GEN]` BMS size | removed |
| 6 | `Client/Messages/GenericMessageHeaderManager.cs` | — | stack trace on 'callback failed' | reverted |
| 7 | `Client/Messages/MessageNode.cs` `Select(strm)` | `// TEMP` | `[SELECT]` per-level trace (budget 60 lines) | removed |

### Permanent fixes from this hunt (kept in tree)

- `Client/Phrase/PhraseSlot.cs` — core4-gated `KnownSlot` u32 read (`ClientConfig.Core4`).
- `Client/Phrase/PhraseCom.cs` — `IconIndex` serialization skipped in core4 mode
  (`if (!ClientConfig.Core4)`), atys path unchanged.

### Removal checklist

- [x] remove entries 1–7 (all `// TEMP` markers)
- [x] `grep -rn "// TEMP" RCC/Client` returns nothing
- [x] `grep -rn "DIAG" RCC/Client` returns nothing
- [x] rebuild 0 errors + one clean core4 live run with zero `[DIAG` lines (final verify)


## Session 2026-12-12: GetSessionInfo verification

### Active diagnostics

1. `RCC/Client/RyzomClient.cs` (initMainLoop, after `OnConnectionReadySent`):
   `// TEMP (see RCC/TEMP_DEBUG.md, remove)` — logs one `[SESS] account=... server=...
   chars=... shards=... sel=.../name=...` line post-join to verify the GetSessionInfo
   snapshot (com/023 session-info exposure) against a live core4 session.

### Removal checklist

- [x] remove the `[SESS]` TEMP block after the first successful live verification
- [x] `grep -rn "// TEMP" RCC/Client` returns nothing
- [ ] rebuild 0 errors + clean core4 live run without `[SESS]` lines

Verified live (run 2026-12-12 18:11, core4): `[SESS] account=Sami server=prod chars=5
shards=3 sel=0 name=Sami` — GetSessionInfo returns the full snapshot post-join; log tap
caused no recursion or duplicate lines (187 log lines, normal size).

## Session 2026-12-12: DB path probe (com/021 ask #2)

### Active diagnostics

1. `RCC/Client/RyzomClient.cs` (initMainLoop, after "Created user entity"):
   `// TEMP ... DB path probe` — logs `[DBPROBE]` lines listing root/PLR/PLR:PROPERTY/
   PLR:PROPERTY:HP/UI:SAVE:CHATLOG_STATE resolution + children, to give McpBridge a valid
   db.watch target.

### Removal checklist

- [x] remove the `[DBPROBE]` TEMP block after the probe answers com/021 #2
- [x] `grep -rn "// TEMP" RCC/Client` returns nothing

Answered (run 2026-12-12 18:21, core4): valid live paths are `USER`, `USER:SKILL_POINTS`,
`USER:TEAM_MEMBER`, `GROUP:0` (children HP/NAME/POS/PRESENT/SAP/STA/UID), `GROUP:0:HP`,
`TARGET:BARS:HP` — there is NO `PLR:` prefix in client paths; PLR is a bank name in
`database.xml`, not a node path.

Note: the `// TEMP` marker at `Client/Network/NetworkConnection.cs` (Received mode with
null pos, Debug line) is upstream code from commit a27ad97 "commands overhaul", not a
session diagnostic — it predates this policy and is left untouched.
