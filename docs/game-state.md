# game_state: reading a running game

`game_state` returns the live state of one Slay the Spire 2 copy for the verify harness (`../.claude/verify`).
It is read-only end to end: the bridge has no write route and the server never starts or ends a game.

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
  GET `/state` only, 8 KB request heads, 2 s read timeout, 4 concurrent connections, a 1.5 s main-thread budget (then 503).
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

| code | meaning | harness exit |
|---|---|---|
| `bridge_viewport_empty` | the viewport has no pixels (window minimized, still booting) | 1 (retryable) |
| `bridge_node_not_found` | `node` matched nothing usable on the current screen | 1 (retryable) |
| `bridge_too_large` | viewport or png over the caps; crop smaller or shrink the window | 2 |
| `screenshot_save_failed` | the screenshot folder is not writable | 1 |
| `bridge_invalid_response` | also: the running bridge has no `/screenshot` route (rebuild and redeploy it) | 1 |

All `game_state` codes above apply with the same exits.

Needs in-game verification: `GetStretchTransform` values under each aspect setting (16:9 window, letterboxed 16:10,
fullscreen 2560x1440) and that the viewport image size equals the window size; `Window.Mode == Minimized` and the
empty-image path; viewport image format (rgb8 vs rgba8) and `Image.Convert`/`GetData` on a worker thread; `FindChild`
cost on a big scene; node rects under canvas layers.
