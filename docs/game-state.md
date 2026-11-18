# game bridge: reading and driving a running game

Four tools talk to one Slay the Spire 2 copy through the `bridge/` mod for the verify harness (`../.claude/verify`):
`game_state` and `game_screenshot` only read; `game_console` and `game_run` change the game and are off unless
explicitly enabled (see "action routes"). The server never launches or closes a game.

## pieces and where they live

- `bridge/Sts2DevBridge.Core` (net9.0, no game refs): protocol constants, discovery files, `StateSerializer`
  (snapshot to contract), the loopback http listener. The server references it for the wire contract; tests cover it.
- `bridge/Sts2DevBridge` (code-only mod, single dll): compiles Core in, plus the only game-API code
  (`GameStateSource`, `NodeContributionReader`, `GodotMainThreadDispatcher`, `GodotScreenSource`, `DevConsoleRunner`,
  `RunControlGame`, `UnlockAllPatch`). That code is verified in game only.
- `src/Services/GameBridge` + `src/Tools/Game*Tools.cs` (state, screenshot, console, run): locate, fetch, validate,
  filter, map bridge errors to tool codes.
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
  one route table (`BridgeRequestHandler.Map`): GET `/state`, GET `/screenshot`, gated POST `/console` and `/run`;
  a known path with the wrong method is 405, an unknown path 404. 8 KB request heads, 2 s read timeout, 4 concurrent connections, a 1.5 s main-thread budget (then 503).
  The discovery file and every `/state` answer carry `protocol` (`BridgeProtocol.Version`, currently 3); the server
  refuses any other version with `bridge_invalid_response` (rebuild and redeploy the bridge).
  The response echoes the pid; the server rejects a mismatch (port reused by another process).
  Over the connection cap the bridge answers `429 busy`.
- Stale files: `started_utc` is the game process start time. The server ignores a file whose pid is dead,
  inaccessible, or whose process started more than 5 s away from `started_utc` (pid reuse). At startup the bridge
  deletes such files, only `<pid>.json` files in its own folder that parse as a discovery record for that pid.

## game_state

`game_state {instance: auto|host|client1..3|solo|<pid>, fields?: ["run.floor","players",...], timeoutMs: 100..10000 (default 2000)}`
returns `{instance, pid, capturedUtc, state, warnings}`; `timeoutMs` is also forwarded to the bridge
(`X-Sts2-Bridge-Timeout-Ms` = timeoutMs - 250, clamped to 100..10000 there) as its main-thread wait; `state` is the README contract.

The server validates strictly: vanilla fields are type-checked (first bad path named), unknown top-level keys,
control characters, strings over 256 chars, deep or oversized mod values (>3 levels, >1 MB body) are dropped or fail.

## mod ui values (`players[].drawing_color`, `cursor`, `ui.*`)

These belong to other mods, so the bridge cannot know them. A wrong type for `drawing_color` or `cursor`
(`{tint: string|null, tinted: bool}`, extra keys dropped) drops that field with a `warnings` entry; vanilla state is still returned. A mod publishes them with no dll dependency: add the
node to Godot group `sts2_verify` and set meta `verify_collection` (e.g. `player_panels`) or `verify_player` (index),
optional `verify_order`, and `verify_props` (Dictionary of primitives; dotted keys nest, `potion_slots.0.id`).
Colors become `#rrggbb`. A contribution can never override a vanilla player field.

## game_screenshot

`game_screenshot {instance, region?: {x,y,w,h}, space?: reference|pixels, node?, saveAs?, includeImage?: true, timeoutMs?: 4000}`
returns an mcp image block (png) plus a json text block
`{instance, pid, capturedUtc, viewportWidth, viewportHeight, region{x,y,w,h}, width, height, bytes, sha256, path}`.
`region` is the crop actually taken, in viewport pixels after scaling and clamping.

- Region: `space: reference` (default) is the harness format, 1920x1080 canvas units (`NGame.devResolution`), mapped
  to pixels by the window's stretch transform (scale + letterbox offset). `space: pixels` is raw viewport pixels.
  Edges snap outward to whole pixels and are clamped to the viewport; a region with no overlap is `invalid_argument`.
- `node`: a node name (first `FindChild` match) or an absolute `/root/...` path; the Control's global rect (canvas
  layers included) becomes the crop. Not together with `region`. Missing, non-Control or hidden nodes are `bridge_node_not_found`.
- Bridge route `GET /screenshot`, same token, Host check and connection cap as `/state`; parameters travel in headers
  (`X-Sts2-Bridge-Region: x,y,w,h`, `X-Sts2-Bridge-Space`, `X-Sts2-Bridge-Node`) so the request parser is unchanged.
  The frame is grabbed on the main thread (half of `timeoutMs`); the copy, crop and png encode (`PngEncoder`, plain .net)
  run on a worker thread. One capture at a time per game (429 otherwise). Body: json with `png_base64`.
- Caps: viewport and region edges at most 8192 px, png at most 32 MB, server reads at most ~42.7 MB. Over the cap is `bridge_too_large`.
- Files: `saveAs` (1-64 lowercase letters, digits, dashes) writes `<saveAs>.png` atomically into one folder:
  `%LOCALAPPDATA%\sts2-dev-mcp\screenshots`, or `STS2_DEV_SCREENSHOT_DIR` when set. A tool argument never picks the folder,
  so a prompt-injected call cannot write anywhere else. The harness sets `STS2_DEV_SCREENSHOT_DIR` per run and reads `path` back
  (`scripts/call-tool.py` prints only text blocks, so the file is how it gets the bytes).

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

## unlock-all in test copies

When the action gate is open (same decision, made once at bridge start), the bridge reports every unlock for the
local player: all characters, epochs, ancients, cards, relics and potions. The log says
`Sts2DevBridge unlock-all ENABLED (action gate open)` or `Sts2DevBridge unlock-all disabled: <reason>`; the Steam
install never qualifies.

- How: one Harmony postfix (`UnlockAllPatch`) on the `UnlockState(ProgressState)` constructor copies
  `UnlockState.all` into the new instance. That constructor is the one point every local-player path reaches:
  `ProgressSaveManager.GenerateUnlockState` (character select buttons, client lobby join via `JoinFlow`, compendium
  screens, single-player run start) and the host lobby's `AddLocalHostPlayer(new UnlockState(Progress))`, which skips
  GenerateUnlockState. Co-op unions every player's lobby unlock state, and every mirror copy reports all.
- It never writes the progress save; run saves made in the mirror carry the derived unlock state. With the gate
  closed nothing is patched. A failure inside the postfix is logged
  once and the game keeps its own unlock state.
- Not covered (they read the progress save directly, not `UnlockState`): ascension levels, compendium "discovered"
  entries, bestiary filters, and the unlock state stored in an existing run save.

## keep-drawing in test copies

Godot stops rendering a minimized window, so its screenshot is `bridge_viewport_empty`; an unfocused, covered or
off-screen window keeps drawing. When the action gate is open, the bridge keeps unattended mirror windows drawing.
The log says `Sts2DevBridge keep-drawing ENABLED: ...` or `Sts2DevBridge keep-drawing disabled: <reason>`; the
Steam install never qualifies.

- At startup (deferred one frame) it sets the root window's `MinimizeDisabled`, which removes the minimize button.
- If the window is minimized anyway (Win+M, Win+D), a screenshot request restores it with Win32
  `ShowWindow(SW_SHOWNOACTIVATE)` at its last position (a parked window stays off-screen) without taking focus, logs
  one line, and still answers `bridge_viewport_empty`; a retry a second later gets a fresh frame.
- Park windows off-screen with `mp-test.ps1 -Park` and move them with `mp-windows.ps1 -Show|-Park` (boilerplate scripts).

## game_console

`game_console {command, instance: auto|host|client1..3|solo|<pid>, timeoutMs: 100..10000 (default 2000)}` runs one
dev-console line as that copy's local player through `POST /console` `{"command": "..."}` and returns
`{instance, pid, command, output}` (`command` is the canonical line, `output` has bbcode tags removed).

- Deny-list (`ConsoleCommandPolicy`, applied by the server and again by the bridge). Every command the game
  registers runs except `sentry` (sends data to Mega Crit's crash server), `cloud` (deletes Steam Cloud saves),
  `leaderboard` (uploads scores) and `achievement` (grants Steam achievements); those four are `invalid_argument` in
  any letter case. The game reads only the first token as the command name and has no command separators.
  Commands added by a game patch run without a bridge update; an unknown name reaches the game, which answers
  "does not exist" (`bridge_command_rejected`).
- Strictly validated commands. Ids are upper snake case; the server checks only patterns and ranges, the bridge
  also checks each id against the game catalog for its kind (cached after the first non-empty read, skipped while
  the catalog is not loaded).

  | command | canonical line | catalog |
  |---|---|---|
  | `gold <-9999..9999>` | `gold 100` | |
  | `potion <POTION_ID>` | `potion FIRE_POTION` | `ModelDb.AllPotions` |
  | `fight <ENCOUNTER_ID>` | `fight AXEBOTS_NORMAL` | `ModelDb.AllEncounters` |
  | `power <POWER_ID> <-99..99> <target 0..15>` | `power STRENGTH_POWER 2 0` | `ModelDb.AllPowers` (same set ApplyPowerConsoleCmd builds) |
  | `block <0..999> [target 0..15]` | `block 10` or `block 10 1` | |
  | `card <CARD_ID> [Hand\|Draw\|Discard\|Exhaust]` | `card STRIKE_IRONCLAD` or `card STRIKE_IRONCLAD Hand` | `ModelDb.AllCards` |
  | `help [command]` | `help gold` | |

  Ids must match `^[A-Za-z][A-Za-z0-9_]*` (at most 64 chars), so mod content ids containing `-` (e.g.
  `MYMOD-FOO_BAR`) cannot be used. Integers are plain decimal with an optional sign (no hex, separators or
  decimals). Pile names match case-insensitively and are sent as the PileType enum name; None, Play and Deck are
  refused. The target index is global, not relative to the caller: it indexes `CombatState.Creatures` (the player
  side, players in lobby order, then enemies), and the game checks it against the real count.
- Every other command (generic rule): the name is letters, digits and underscores; at most 8 args, each 1..64
  characters of `A-Z a-z 0-9 _ . : + -` (no separators, quotes, slashes or shell characters). Args are sent as typed
  and the game command reports its own usage errors. Lines are at most 128 printable ascii chars. Argument formats
  read from the decompiled commands:

  | command | args | notes |
  |---|---|---|
  | `damage` | `<amount:int> [target-index:int]` | no target = every enemy; target indexes `CombatState.Creatures`; amount must be >= 0; checks the win condition after |
  | `heal` | `<amount:int> [ally-index:int]` | no index = the local player; index indexes `CombatState.Allies` (the player-side part of `Creatures`, so the same number as for `damage`) |
  | `relic` | `[add\|remove] <RELIC_ID>` | default `add`; id upper-cased, matched exactly, then by prefix, then by substring of `ModelDb.AllRelics`; needs a run |
  | `kill` | `[enemy-index:int\|all]` | no arg = the first enemy; index indexes `CombatState.Enemies` only |
  | `win` | `[run]` | no arg wins the combat; `run` wins the run |
  | `energy`, `stars` | `<amount:int>` | combat only (the game refuses cleanly) |
  | `draw` | `[count:int]` | default 1 |
  | `upgrade` | `[hand-index:int]` | default 0 |
  | `remove_card` | `<CARD_ID> [pile]` | |
  | `unlock`, `room`, `event`, `act`, `travel`, `godmode`, `die`, `instant`, ... | see `help <command>` | |

- The bridge calls the game's own `DevConsole.ProcessCommand`, so co-op behaves like typing it: networked commands
  are queued to every peer, reported as success at once, and land a moment later. `fight` needs a run in progress
  (the game refuses it cleanly otherwise). `card`, `power`, `block`, `draw`, `upgrade` and `heal` with an index need a
  combat in progress: outside combat the bridge refuses them before the game sees them (`bridge_command_rejected`,
  "<cmd> needs a combat in progress; enter one with fight <ENCOUNTER_ID>"), because those commands check only for a
  run and then read a combat pile or combat state, which throws on every peer. Confirm with `game_state`.
- A 503 / `bridge_timeout` means the command may or may not have run; read `game_state` before retrying.

## game_run

`game_run {action, instance, character?, seed?, timeoutMs: 100..10000 (default 2000)}` returns
`{instance, pid, action, status: done|started|waiting, detail}`. One tool with an action enum, not four tools: every action
shares the same selector, gate, transport and error codes, and the harness maps one setup step to one or two calls.

| action | where | what it does |
|---|---|---|
| `select_character {character}` | character select, any copy, before ready | presses that character's button (`NCharacterSelectButton.Select`, which calls `StartRunLobby.SetLocalCharacter`) and confirms the lobby took it |
| `ready` | character select, co-op client | `StartRunLobby.SetReady(true)`; idempotent |
| `start_run {character?, seed?}` | character select, host or solo | checks every client is ready (else `bridge_invalid_state` naming the unready ids), then selects, `SetSeed`, `SetReady(true)`; `started` = the lobby begins the run on every copy, `waiting` = a player is still connecting |
| `abandon_run` | in a run, host or solo | `RunManager.Abandon()`: game over screen; in co-op the host disconnects every client, so relaunch for the next run |
| `quit` | any screen, any copy (host or clientN) | answers `{"status":"quitting"}` first, then on the main thread (deferred about 250 ms so the reply flushes) calls `NGame.Quit()`, the same method the main menu quit button reaches after its confirm popup: it saves window settings, settings, prefs, progress and profile, then `GetTree().Quit()`. Never kills the process. A connection closed after the request counts as success |

The harness uses `quit` to reset between scenarios. After an `abandon_run` co-op clients are disconnected, so a fresh co-op run needs a relaunch of every copy; quit then relaunch is the reset path. `quit` is behind the same gate as every action, so it never works in the Steam install.

Harness mapping: `set_character{player:N}` = `select_character` on `host` (N=0) or `clientN`; `start_run{character,seed}` =
`ready` on every client, then `start_run` on `host`, then `wait_for screen == map`. `ascension` is not supported.

Safety: the bridge serves `POST /run` with `{"action","character"?,"seed"?}` (string values only, no other keys, 256 chars max,
values pattern-checked, characters checked against `ModelDb.AllCharacters` and the profile's locks) through the shared action-route
path: same host and token checks as `/state`, then the shared `ActionGate` (403 `actions_disabled`, tool code `bridge_actions_disabled`)
unless `STS2_BRIDGE_ALLOW_ACTIONS=1` AND the exe lives in the stamped mp-test mirror, so the Steam install and real saves are never touched. Every precondition is
checked before the first change, on the main thread, with the same timeout budget as `/state`; game exceptions are logged and
answered as `bridge_command_failed`, never thrown into the game. A timeout cancels work that has not started; work already
running finishes, so after `bridge_timeout` read `game_state` before retrying.

## error codes

Every tool error starts with a stable code. The SDK prefixes `An error occurred invoking '<tool>': `, so match the
code as a substring. One table for all four tools; the harness exit is the same whichever tool raised it.

| code | tools | meaning | harness exit |
|---|---|---|---|
| `bridge_unavailable` | all | no live discovery file, port refused (750 ms connect budget), or connection dropped | 3 |
| `bridge_actions_disabled` | console, run | gate closed: no `STS2_BRIDGE_ALLOW_ACTIONS=1` or the game is not in the mp-test mirror (message says which) | 3 |
| `invalid_argument` | all | bad selector, `timeoutMs`, region, `saveAs`, action, character or seed; denied or malformed console command; body too large | 2 |
| `bridge_ambiguous` | all | the selector matched several copies | 2 |
| `bridge_too_large` | screenshot | viewport or png over the caps; crop smaller or shrink the window | 2 |
| `bridge_timeout` | all | connected but no answer in time, or 503 from a busy main thread; for console/run read `game_state` before retrying | 1 (retryable) |
| `bridge_busy` | all | 4-connection cap full or a screenshot already running (429, or connection closed without an answer) | 1 (retryable) |
| `bridge_capture_failed` | state | bridge 500: a game API threw while reading state (boot, scene change) | 1 (retryable) |
| `bridge_viewport_empty` | screenshot | the viewport has no pixels (window minimized, still booting); in the gated mirror a minimized window is restored without focus, so a retry works | 1 (retryable) |
| `bridge_node_not_found` | screenshot | `node` matched nothing usable on the current screen | 1 (retryable) |
| `bridge_invalid_state` | run | bridge 409: wrong screen, role or lobby state; the message says what to do first | 1 |
| `bridge_command_rejected` | console | the game ran the command and refused it (no run in progress, potion belt full) | 1 |
| `bridge_command_failed` | console, run | bridge 500: the command threw in game or the selection did not apply; see the game log | 1 |
| `screenshot_save_failed` | screenshot | the screenshot folder is not writable | 1 |
| `bridge_unauthorized` | all | stale token; restart that game copy | 1 |
| `bridge_invalid_response` | all | payload outside the contract, a bridge protocol other than the server's, or a bridge without the route (404/405); rebuild and redeploy the bridge | 1 |

## install (the user deploys; building never does)

`dotnet build bridge/Sts2DevBridge/Sts2DevBridge.csproj -p:BridgeDeployDir="%LOCALAPPDATA%\sts2-mp-test\game\mods\"`
puts `Sts2DevBridge.dll` + `.json` in the mp-test mirror; the game log then shows `Sts2DevBridge serving ...`.

## needs in-game verification

- `game_state`: Main-thread dispatch via `Callable.CallDeferred`, `RunManager.DebugOnlyGetState`, `TotalFloor` vs the floor counter,
  screen names (`NMapScreen` -> `map`), `LocalContext.NetId` for `local`, group/meta reading, mod load with `has_pck: false`.
- `game_screenshot`: `GetStretchTransform` values under each aspect setting (16:9 window, letterboxed 16:10,
  fullscreen 2560x1440) and that the viewport image size equals the window size; `Window.Mode == Minimized` and the
  empty-image path; viewport image format (rgb8 vs rgba8) and `Image.Convert`/`GetData` on a worker thread; `FindChild`
  cost on a big scene; node rects under canvas layers.
- `game_console`: `NDevConsole._devConsole` reflection and `NDevConsole.Instance` timing, that debug commands
  are registered (the game enables them when modded), `ModelDb.AllPotions`/`AllEncounters`/`AllPowers`/`AllCards` ids,
  the co-op queueing of every networked command,
  and the gate's `Environment.ProcessPath` under the mirror.
- `game_run`: lobby state after `Select()` on each copy, `SetReady` on clients without the embark button
  (the ui stays enabled; the run still begins when the host readies), the fastmp host reaching `map`, `SetSeed` taking effect,
  `RunManager.Abandon` on the fastmp host, and `Environment.ProcessPath` pointing into the hardlinked mirror.
