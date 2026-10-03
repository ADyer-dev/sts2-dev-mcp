# game_state: reading a running game

`game_state` returns the live state of one Slay the Spire 2 copy for the verify harness (`../.claude/verify`).
It is read-only end to end and the server never starts or ends a game. State-mutating routes (`game_console`,
`game_run`) are separate, off by default and gated; see "action routes" below.

## pieces and where they live

- `bridge/Sts2DevBridge.Core` (net9.0, no game refs): protocol constants, discovery files, `StateSerializer`
  (snapshot to contract), the loopback http listener. The server references it for the wire contract; tests cover it.
- `bridge/Sts2DevBridge` (code-only mod, single dll): compiles Core in, plus the only game-API code
  (`GameStateSource`, `NodeContributionReader`, `GodotMainThreadDispatcher`). That code is verified in game only.
- `src/Services/GameBridge` + `src/Tools/GameStateTools.cs`: locate, fetch, validate, filter.
- Why `bridge/` in this repo and not a boilerplate-style mod repo: the wire protocol and both ends change together
  in one commit; it is a dev tool, not content (no pck, BaseLib, Workshop listing), and having no
  `export_presets.cfg` keeps it out of the PR verify gate.

## channel

- Raw http/1.1 on `127.0.0.1:<ephemeral port>`, one port per game process, so the fastmp host and clients never clash.
  Raw sockets rather than HttpListener: http.sys needs a url acl for non-admin binds.
- Discovery: `%LOCALAPPDATA%\sts2-dev-bridge\instances\<pid>.json` = `{protocol,pid,port,token,instance,started_utc,game_version}`
  (`STS2_DEV_BRIDGE_DIR` overrides). LOCALAPPDATA is per-user and never syncs, so the token stays local.
- Instance names come from the mp-test.ps1 switches: `--fastmp <mode>` is `host`, `--fastmp join --clientId N000`
  is `clientN`, no fastmp is `solo`.
- Guards: token header `X-Sts2-Bridge-Token` (constant-time compare), Host header must be loopback (dns rebinding),
  GET `/state` (plus gated POST action routes, see below), 8 KB request heads, 2 s read timeout, 4 concurrent connections, a 1.5 s main-thread budget (then 503).
  The response echoes the pid; the server rejects a mismatch (port reused by another process).
  Over the connection cap the bridge answers `429 busy`.
- Stale files: `started_utc` is the game process start time. The server ignores a file whose pid is dead,
  inaccessible, or whose process started more than 5 s away from `started_utc` (pid reuse). At startup the bridge
  deletes such files, only `<pid>.json` files in its own folder that parse as a discovery record for that pid.

## tool

`game_state {instance: auto|host|client1..3|solo|<pid>, fields?: ["run.floor","players",...], timeoutMs: 100..10000 (default 2000)}`
returns `{instance, pid, capturedUtc, state, warnings}`; `timeoutMs` is also forwarded to the bridge
(`X-Sts2-Bridge-Timeout-Ms` = timeoutMs - 250, clamped to 100..10000 there) as its main-thread wait; `state` is the README contract. Errors carry a stable code
(the SDK prefixes `An error occurred invoking 'game_state': `, so match the code as a substring):

| code | meaning | harness exit |
|---|---|---|
| `bridge_unavailable` | no live discovery file, port refused (750 ms connect budget), or connection dropped | 3 |
| `bridge_timeout` | connected but no answer in time, or 503 from a busy main thread | 1 (retryable) |
| `bridge_busy` | bridge is up but its 4-connection cap is full (429, or connection closed without an answer) | 1 (retryable) |
| `bridge_capture_failed` | bridge 500: a game API threw while reading state (boot, scene change) | 1 (retryable) |
| `bridge_ambiguous` / `invalid_argument` | selector matched several copies / bad argument | 2 |
| `bridge_unauthorized` / `bridge_invalid_response` | stale token / payload outside the contract or a stale bridge protocol (message says rebuild and redeploy the bridge) | 1 |

The server validates strictly: vanilla fields are type-checked (first bad path named), unknown top-level keys,
control characters, strings over 256 chars, deep or oversized mod values (>3 levels, >1 MB body) are dropped or fail.

## mod ui values (`players[].drawing_color`, `cursor`, `ui.*`)

These belong to other mods, so the bridge cannot know them. A wrong type for `drawing_color` or `cursor`
(`{tint: string|null, tinted: bool}`, extra keys dropped) drops that field with a `warnings` entry; vanilla state is still returned. A mod publishes them with no dll dependency: add the
node to Godot group `sts2_verify` and set meta `verify_collection` (e.g. `player_panels`) or `verify_player` (index),
optional `verify_order`, and `verify_props` (Dictionary of primitives; dotted keys nest, `potion_slots.0.id`).
Colors become `#rrggbb`. A contribution can never override a vanilla player field.

## install (the user deploys; building never does)

`dotnet build bridge/Sts2DevBridge/Sts2DevBridge.csproj -p:BridgeDeployDir="%LOCALAPPDATA%\sts2-mp-test\game\mods\"`
puts `Sts2DevBridge.dll` + `.json` in the mp-test mirror; the game log then shows `Sts2DevBridge serving ...`.

## needs in-game verification

Main-thread dispatch via `Callable.CallDeferred`, `RunManager.DebugOnlyGetState`, `TotalFloor` vs the floor counter,
screen names (`NMapScreen` -> `map`), `LocalContext.NetId` for `local`, group/meta reading, mod load with `has_pck: false`.

## action routes (state-mutating, gated)

Every route that changes the game goes through one gate, `bridge/Sts2DevBridge.Core/ActionGate.cs`, evaluated once
at bridge start and logged (`Sts2DevBridge actions ENABLED|disabled: <reason>`). Actions run only when BOTH hold:

- the game process has `STS2_BRIDGE_ALLOW_ACTIONS=1` (exactly `1`);
- its exe is under `%LOCALAPPDATA%\sts2-mp-test\game\` and that folder has mp-test.ps1's `.sts2-mp-test-mirror`
  stamp. The Steam install never qualifies.

Otherwise the route answers 403 `actions_disabled` with the reason. Host and token checks run first, so only an
authenticated caller learns why. Action routes are POST only, with a `Content-Length` body of at most 4 KB
(413 over, chunked refused). They use the same main-thread dispatcher and timeout header as `/state`.
New action routes implement `IBridgeActionRoute` and are added in `bridge/Sts2DevBridge/src/ActionRoutes.cs`.

Enable for a test run (PowerShell, same window that launches the games; child processes inherit the variable):

```
$env:STS2_BRIDGE_ALLOW_ACTIONS = '1'
powershell -File ..\sts2-mod-boilerplate\scripts\mp-test.ps1 <usual args>
```

Close the window (or `Remove-Item Env:STS2_BRIDGE_ALLOW_ACTIONS`) to turn it off for the next launch.

## game_console

`game_console {command, instance: auto|host|client1..3|solo|<pid>, timeoutMs: 100..10000 (default 2000)}` runs one
dev-console line as that copy's local player through `POST /console` `{"command": "..."}` and returns
`{instance, pid, command, output}` (`command` is the canonical line, `output` has bbcode tags removed).

- Allowlist (`ConsoleCommandPolicy`, applied by the server and again by the bridge): `gold <-9999..9999>`,
  `potion <POTION_ID>` (upper snake case; the bridge also checks the id against `ModelDb.AllPotions`), `help [command]`.
  Everything else is `invalid_argument`. Lines are at most 128 chars with no control characters.
- The bridge calls the game's own `DevConsole.ProcessCommand`, so co-op behaves like typing it: `gold` and `potion`
  are queued to every peer and land a moment later. Confirm with `game_state`.
- A 503 / `bridge_timeout` means the command may or may not have run; read `game_state` before retrying.

| code | meaning | harness exit |
|---|---|---|
| `bridge_actions_disabled` | gate closed: env var missing or game not in the mp-test mirror (message says which) | 3 |
| `invalid_argument` | command outside the allowlist, bad amount, malformed or unknown potion id, bad timeoutMs, body too large | 2 |
| `bridge_command_rejected` | the game ran the command and refused it (no run in progress, potion belt full) | 1 |
| `bridge_command_failed` | bridge 500: the command threw in game; see the game log | 1 |
| `bridge_invalid_response` | also: bridge older than the server (404/405 on `/console`); rebuild and redeploy the bridge | 1 |

`bridge_unavailable`, `bridge_ambiguous`, `bridge_timeout`, `bridge_busy` and `bridge_unauthorized` mean the same as
for `game_state`.

Needs in-game verification: `NDevConsole._devConsole` reflection and `NDevConsole.Instance` timing, that debug commands
are registered (the game enables them when modded), `ModelDb.AllPotions` ids, the co-op queueing of `gold`/`potion`,
and the gate's `Environment.ProcessPath` under the mirror.

## run control (`game_run`)

`game_run {action, instance, character?, seed?, timeoutMs: 100..10000 (default 2000)}` returns
`{instance, pid, action, status: done|started|waiting, detail}`. One tool with an action enum, not four tools: every action
shares the same selector, gate, transport and error codes, and the harness maps one setup step to one or two calls.

| action | where | what it does |
|---|---|---|
| `select_character {character}` | character select, any copy, before ready | presses that character's button (`NCharacterSelectButton.Select`, which calls `StartRunLobby.SetLocalCharacter`) and confirms the lobby took it |
| `ready` | character select, co-op client | `StartRunLobby.SetReady(true)`; idempotent |
| `start_run {character?, seed?}` | character select, host or solo | checks every client is ready (else `bridge_invalid_state` naming the unready ids), then selects, `SetSeed`, `SetReady(true)`; `started` = the lobby begins the run on every copy, `waiting` = a player is still connecting |
| `abandon_run` | in a run, host or solo | `RunManager.Abandon()`: game over screen; in co-op the host disconnects every client, so relaunch for the next run |

Harness mapping: `set_character{player:N}` = `select_character` on `host` (N=0) or `clientN`; `start_run{character,seed}` =
`ready` on every client, then `start_run` on `host`, then `wait_for screen == map`. `ascension` is not supported.

Safety: the bridge serves `POST /run` with `{"action","character"?,"seed"?}` (string values only, no other keys, 256 chars max,
values pattern-checked, characters checked against `ModelDb.AllCharacters` and the profile's locks) through the shared action-route
path: same host and token checks as `/state`, then the shared `ActionGate` (403 `actions_disabled`, tool code `bridge_actions_disabled`)
unless `STS2_BRIDGE_ALLOW_ACTIONS=1` AND the exe lives in the stamped mp-test mirror, so the Steam install and real saves are never touched. Every precondition is
checked before the first change, on the main thread, with the same timeout budget as `/state`; game exceptions are logged and
answered as `bridge_command_failed`, never thrown into the game. A timeout cancels work that has not started; work already
running finishes, so after `bridge_timeout` read `game_state` before retrying.

| code | meaning | harness exit |
|---|---|---|
| `bridge_actions_disabled` | gate closed: no `STS2_BRIDGE_ALLOW_ACTIONS=1` or not the mp-test mirror | 3 |
| `bridge_invalid_state` | bridge 409: wrong screen, role or lobby state; the message says what to do first | 1 |
| `bridge_command_failed` | bridge 500: a game API threw or the selection did not apply (game log has details) | 1 |
| `invalid_argument` | bad action, character, seed, selector or timeout (also an unknown character id) | 2 |
| shared codes | `bridge_unavailable` 3, `bridge_timeout` / `bridge_busy` / `bridge_unauthorized` 1, `bridge_ambiguous` 2, `bridge_invalid_response` 1 (also a bridge too old for `/run`) | as above |

Needs in-game verification: lobby state after `Select()` on each copy, `SetReady` on clients without the embark button
(the ui stays enabled; the run still begins when the host readies), the fastmp host reaching `map`, `SetSeed` taking effect,
`RunManager.Abandon` on the fastmp host, and `Environment.ProcessPath` pointing into the hardlinked mirror.
