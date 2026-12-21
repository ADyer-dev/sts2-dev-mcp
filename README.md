# sts2-dev-mcp

An MCP server for building Slay the Spire 2 mods with an agent. It makes the things a modder otherwise re-derives every session one tool call away: where the game is, whether the toolchain is complete, the decompiled source of any game or BaseLib type, the vanilla localization tables inside the game's pck, what changed between two game versions, a shared friction log, and, for a finished mod, packaging and publishing to the Steam Workshop.

Phases 1 and 2a of the plan in `../planning/sts2-dev-mcp-plan.md` (environment, reference, knowledge, the vanilla compendium) plus the `workshop_*` group and side-by-side references for the game's live and beta branches. Every tool wraps a script or a file that already exists in [sts2-mod-boilerplate](../sts2-mod-boilerplate) or a tool Mega Crit ships; the server adds no new build or scaffolding logic.

## Requirements

- .NET SDK 9
- The workspace layout this repo was designed for: `sts2-mod-boilerplate/`, `decompiled/` and this repo as siblings under one root
- `python` on PATH for the pck tools (the boilerplate's `pck-extract.py`)
- `git` and `ilspycmd` for `ref_refresh_decompiled` and `ref_diff_versions`
- For `scripts/fetch-branch.ps1` only: the Steam client, running and signed in to an account that owns the game
- For `workshop_deploy` only: Mega Crit's [ModUploader](https://github.com/megacrit/sts2-mod-uploader/releases) unzipped to `%LOCALAPPDATA%\Programs\ModUploader` (or pointed at by `STS2_MOD_UPLOADER`) and a running, logged-in Steam client

## Install

```
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/install.ps1
```

Runs once per machine. It registers `scripts/launch.cmd` with Claude Code at user scope, pinning the workspace root through `STS2MODS_ROOT`, and fetches the newest build. `claude mcp list` should then show `sts2-dev-mcp`.

Every push to `main` is built by the release workflow into a GitHub release tagged `build-<sha>`. At each session start the launcher asks GitHub for the newest tag, downloads it into `dist/<tag>/` when it is not there yet, and starts that copy. Each build has its own folder, so sessions that are already running never lock the file a new session needs, and a merge reaches the next session without re-running anything. Offline, the newest build on disk runs.

The build is chosen once, when the session starts, and a running stdio server cannot be swapped by the client. A merge to `main` therefore reaches the next session, not the current one: **after a merge, wait for the release workflow to finish, then restart Claude Code** to get newly added tools. A restart before the new release is published starts the previous build again. `env_check_prerequisites` reports this in `ServerBuild` (running build, newest release, `Relation`, `Stale`). `Stale` is true only when the newest release has commits the running build lacks; a build that is newer than the release or whose order cannot be determined is reported as `ahead` or `differs` and never advised to restart. Run it at session start or after a merge to see whether a restart is due.

Working on the server itself: `scripts/install.ps1 -Build` publishes the checkout to `dist/local`, and `STS2_DEV_MCP_LOCAL=1` in the environment makes the launcher prefer it over releases. `STS2_DEV_MCP_REPO` points the launcher at a fork.

### Startup

The server does not depend on the directory Claude Code was started in. The host's content root is pinned to the server's own folder (`AppContext.BaseDirectory`), so an `appsettings*.json` in your mod repo is never loaded. The workspace root comes from `STS2MODS_ROOT`, or from the first ancestor of the server binary or the cwd that holds `sts2-mod-boilerplate` and `decompiled`.

Before it starts the transport, the server runs a self check. The check needs a workspace root that contains `sts2-mod-boilerplate`. A missing `decompiled` does not fail it, so `ref_refresh_decompiled` can rebuild that folder. If the check fails, the server still connects but starts degraded: tools and resources stay listed, and every call returns an error that names the problem and the fix. The same message goes to stderr as one `sts2-dev-mcp: starting degraded: ...` line, which shows in `claude --debug` and the MCP server logs. Nothing goes to stdout.

## Tools

| Tool | What it returns |
|---|---|
| `env_detect_paths` | game folder, data folder, mods folder, Workshop folder, release info, reference status |
| `env_check_prerequisites` | the check-env table plus ilspycmd and git |
| `env_game_version` | release_info.json of every installed branch (Steam, `STS2_BRANCH_PATHS`, `game-branches/`) vs its decompiled reference, plus the default branch |
| `env_baselib_version` | installed BaseLib version; optionally whether a manifest's min_version is satisfied |
| `env_mp_test_plan` | read-only plan for a local co-op test with no second player. Returns the boilerplate `mp-test.ps1` command (the only place launch arguments live), the mirror, log and save paths, whether a mirror copy is running or UDP 33771 is taken, and which copies still need the mod-warning acceptance. Starts nothing |
| `game_state` | read-only live state of a running game copy (screen, run, players, gold, potions, mod ui values) through the `bridge/` mod on 127.0.0.1; select host, client1..3, solo or a pid. Errors start with a stable code (`bridge_unavailable` = no game or bridge). See `docs/game-state.md` |
| `game_screenshot` | read-only png of a game copy's viewport, optionally cropped to a `{x,y,w,h}` region (1920x1080 reference units or pixels) or a ui node; image content plus metadata, `saveAs` writes only into the screenshot folder. See `docs/game-state.md` |
| `game_console` | run any dev-console command except `sentry`, `cloud`, `leaderboard` and `achievement` in one game copy through the bridge. Off unless the game runs from the mp-test mirror with `STS2_BRIDGE_ALLOW_ACTIONS=1` (`bridge_actions_disabled` otherwise). See `docs/game-state.md` |
| `game_run` | run control for co-op verify tests: `select_character`, `ready` (client), `start_run` (host/solo), `abandon_run`. Refused (`bridge_actions_disabled`) unless the game runs from the mp-test mirror with `STS2_BRIDGE_ALLOW_ACTIONS=1`. See `docs/game-state.md` |
| `ref_get_type` | decompiled C# of one type from the local reference repo |
| `ref_inspect_pck` | file listing of the game's pck or a mod's pck |
| `ref_search_localization` | matching localization tables in the pck, optionally extracted |
| `ref_refresh_decompiled` | re-decompiles and tags one branch's installed version (`branch`, or `all`) |
| `ref_diff_versions` | diff between two decompiled versions or branches (`tagA`/`tagB`, or `branchA`/`branchB` for their newest tags) |
| `knowledge_record_friction` | appends an entry to `.claude/friction-log.jsonl` at the workspace root |
| `knowledge_list_friction` | lists entries, filterable |
| `knowledge_get_guide_section` | one section of a guide chapter |
| `knowledge_search_guides` | search across the guide |
| `compendium_overview` | one-call primer: characters, acts with encounter buckets, placement rules, pools, glossary |
| `compendium_get` | one vanilla record (card, relic, potion, power, monster, encounter, event, ancient, character, act, pool, orb, enchantment, affliction, modifier) with stats, vars, upgrades, text and its source type |
| `compendium_search` | full-text search with facet filters (rarity, type, cost, character, pool, act, keyword, tag, bucket...) |
| `compendium_list` | paged ids and one-line summaries of one kind, same filters |
| `compendium_act` | an act's weak / normal / elite / boss encounter pools with monsters, events, ancients, boss order, first-run order |
| `compendium_character` | HP, gold, energy, starting deck and relics as records, pools, card pool by rarity |
| `compendium_rules` | constants and switch tables per topic (map, acts, rewards, merchant, ascension, restsite, characters, cards, potions), cited to source types |
| `compendium_stats` | counts of one kind grouped by a facet |
| `compendium_refresh` | rebuild the compendium cache and re-extract localization |
| `workshop_check_prerequisites` | pass/fail table for a Workshop upload of one mod repo: committed listing, preview image, item id, ModUploader, Steam login, .NET SDK; writes the stamp the deploy hook reads |
| `workshop_package` | `dist/<Id>-<version>.zip` and the ModUploader workspace `dist/workshop/<Id>/` built from the committed `workshop/` listing; nothing uploaded |
| `workshop_deploy` | re-checks, packages, runs `ModUploader upload`; creates or updates the item and records a new id in `workshop/mod_id.txt`. Needs `confirmUpload: true`; `dryRun: true` rehearses |
| `patch_impact` | what a game update changed that matters to one mod: removed referenced types, harmony-patched methods on changed lines, new types in a namespace the mod lists (a new relic for a relic tracker), changed referenced types, patch note mentions. Defaults to the manifest's `min_game_version` vs the newest decompiled version of any branch; `branch` picks live (`main`) or beta |
| `patch_dismiss` | stops reporting findings, or single new types, that the developer decided need no work; `restore: true` undoes it |
| `patch_watch_status` | watcher config, last run, per-mod finding counts; `runNow: true` runs a pass immediately |
| `patch_file_issues` | one GitHub issue per finding in the mod's own repo; previews unless `confirmCreate: true`, skips findings already filed |

Every env and ref result carries `referenceStatus` (`current`, `stale`, `missing`, `game-not-found`) so an agent knows when a signature may have changed since the last decompile.

## Branches

Slay the Spire 2 ships a live branch and a beta branch, and a mod has to stay correct against both. The reference repo stores each branch in its own folder (`decompiled/main`, `decompiled/<beta>`) with tags `<branch>-<version>`, and every `ref_*` and `compendium_*` tool takes `branch`, defaulting to `main` (the live branch) whenever it is installed or decompiled. `env_game_version` lists every branch the machine knows with its install, version and reference freshness.

Steam keeps one branch installed. The other one is downloaded into its own folder by the running Steam client, with no SteamCMD, password or Steam Guard code:

```
powershell -File scripts/fetch-branch.ps1                       # live; -Beta public-beta for the beta
powershell -File scripts/refresh-branches.ps1 -Fetch            # fetch the branch Steam does not have, then decompile every stale one
powershell -File scripts/refresh-branches.ps1 -Fetch -Register  # keep doing that every 4 hours as a scheduled task
```

`fetch-branch.ps1` downloads into `<root>/game-branches/<branch>/` (self-ignored by a `.gitignore` it writes) and records the branch and manifest id in `branch.json`, so a run with nothing new exits at once. A branch installed elsewhere can be listed in `STS2_BRANCH_PATHS` (semicolon-separated game folders). An install is `main` when Steam's own records say `public`: live and beta builds both write their version tag as the branch in release_info.json, so that file only decides when Steam has no record. Localization is extracted per branch into `.cache/pck/SlayTheSpire2[-<branch>]`, and the compendium cache is per branch and version, so a session can ask about both without rebuilding either. The Steam client's own install is only ever read.

## Compendium

`compendium_*` tools answer "what is in the game" without opening decompiled files: every model under `MegaCrit.Sts2.Core.Models.*` is read once with Roslyn (syntax only) and joined to the English localization tables from the pck. The result is cached at `decompiled/<branch>/<version>.compendium.json` (one per branch, all loaded ones kept in memory) and rebuilt when the extractor version changes, when `compendium_refresh` is called, or after `ref_refresh_decompiled` produces a new version. Every `compendium_*` tool takes `branch`; the source block of each answer names the branch and version it came from. The build takes about two seconds.

What is extracted: card cost/type/rarity/target/keywords/vars/upgrades, relic and potion rarity and pools, power type, monster HP and moves with intent damage (both the normal and the ascension value), encounter buckets and monsters, act encounter pools and events, characters' starting state, pool membership, orbs/enchantments/afflictions/modifiers, and rule constants from the map generator, reward odds, merchant prices, ascension helper and rest site. Description templates are rendered to plain text (`rendered`, and for cards `renderedUpgraded` after one upgrade) by substituting the extracted var values into the game's SmartFormat placeholders and stripping bbcode; placeholders only the running game can fill (calculated damage, power stacks) stay in braces and are listed in `unrendered`. Empty vanilla curse and status descriptions become their keyword names. Monsters carry `ai`: the move-selection state machine from `GenerateMoveStateMachine` as states (move, random with weights/repeat rules/cooldowns, conditional with predicates), follow-up edges, spawn-time initial-state choices and hook overrides such as `SetMoveImmediate`, plus a one-line `summary`. The glossary holds keywords, concepts (the game's hover tips: Block, Channel, Stun, room types...), intents and ascension levels. Anything else algorithmic (how the map walks, event branches) is cited by type for `ref_get_type`; the compendium never paraphrases code. Every record carries `sourceType` and `sourceFile`. Extraction failures are per record and listed by `compendium_refresh`.

The same primer is exposed as the MCP resource `compendium://overview` for clients that can pin resources.

## Steam Workshop

`workshop_*` publishes a mod with Mega Crit's ModUploader without leaving the agent session. The mod repo owns its listing in a committed `workshop/` folder: `workshop/workshop.json` (title, BBCode description, visibility, tags, `dependencies` as numeric Workshop item ids, `contentDescriptors`; template in `sts2-mod-boilerplate/workshop/`) and `workshop/mod_id.txt` (the published item id; absent until the first upload, written by `workshop_deploy` afterwards). The boilerplate's `package-release.ps1 -RepoRoot <repo>` copies both into the uploader workspace, so nothing under `dist/` needs to be kept.

The flow is three calls. `workshop_check_prerequisites` validates the listing against what the uploader accepts, checks the preview image size, finds ModUploader, and reads the Steam client's login state from the registry; it writes `dist/workshop-prerequisites.json`. `workshop_package` stages the zip and workspace and returns the exact listing that would be sent. `workshop_deploy` runs the check again, packages, and uploads; it refuses without `confirmUpload: true`, classifies uploader failures (Steam not logged in, stale item id, timeout on a Steam Guard prompt), and returns the item URL and the persona the upload was made as. `dryRun: true` does everything but the upload.

The upload is the only tool whose effect leaves the machine, so the server ships a client-side gate as well: `hooks/workshop-guard.js` is a Claude Code `PreToolUse` hook that blocks `workshop_deploy` unless `confirmUpload` is true, the change note is non-empty, and the repo's prerequisites stamp passed within the last 30 minutes, and then returns an `ask` decision so the owner sees exactly which item is about to be updated and approves it in the permission prompt. Register it in the project or user `settings.json` (the `|| exit 2` keeps it fail-closed when node or the file is missing):

```json
"hooks": { "PreToolUse": [ { "matcher": "mcp__sts2-dev-mcp__workshop_deploy",
  "hooks": [ { "type": "command", "command": "node \"<path to sts2-dev-mcp>/hooks/workshop-guard.js\" || exit 2", "timeout": 10 } ] } ] }
```

Adding `mcp__sts2-dev-mcp__workshop_deploy` to `permissions.ask` as well keeps the prompt even where the hook is not registered. What the uploader can and cannot do (no headless Steam login, the legal agreement, visibility) is documented in the boilerplate's chapter 11.

## Patch watch

Every server process runs a background check 20 seconds after startup and then every 30 minutes; one process at a time does the work (`.cache/patch-watch/watch.lock`). A pass:

1. checks every installed branch (the Steam install and copies under `game-branches/`) and re-decompiles one only when its install is newer than its reference (`ref_refresh_decompiled`),
2. reads the game's Steam announcements (public news API, no key),
3. analyzes every mod repo in the workspace against the newest version of each branch, starting from its `min_game_version` (the version it was last ported to, live or beta),
4. writes `.cache/patch-watch/report.json`, and files issues when `autoFileIssues` is on.

A finding exists only when a change touches something the mod references. References are read from the mod's source: types it names through its `using` directives or fully qualified, and its harmony targets. A namespace from which one file references at least 10 types counts as a curated list, so a type added to that namespace is flagged for that file. New types are ranked by the game commands (`PowerCmd.Apply`, `CreatureCmd.GainBlock`) they share with the list's existing entries. Severities: removed types and patched methods on changed lines are high, new types in a list are medium, everything else is one low finding per mod.

Raising `min_game_version` does not close a finding. A new type stays open until one of the mod's lists has it, counted from the first `min_game_version` in the manifest's git history. A changed harmony target stays open until its patch file is edited after the finding was first seen. `patch_dismiss` closes either by decision. Remembered and dismissed findings live in `.cache/patch-watch/`, so deleting that folder forgets them.

`hooks/patch-alert.js` brings the report into the session. Register it for `SessionStart` and `UserPromptSubmit`. It speaks only when the session's folder is a mod repo with findings at or above `minSeverity`, or the workspace root, and it names the game branch, and it speaks again in a session only when a finding is new:

```json
"hooks": {
  "SessionStart": [ { "hooks": [ { "type": "command", "command": "node \"<path to sts2-dev-mcp>/hooks/patch-alert.js\"", "timeout": 10 } ] } ],
  "UserPromptSubmit": [ { "hooks": [ { "type": "command", "command": "node \"<path to sts2-dev-mcp>/hooks/patch-alert.js\"", "timeout": 10 } ] } ] }
```

Settings live in `patch-watch.json` next to this README (gitignored; copy `patch-watch.example.json`). `autoFileIssues: true` is the standing approval for the watcher to file every new finding at or above `minSeverity` in each mod repo the logged-in gh account owns. Without it, issues are filed only through `patch_file_issues` with `confirmCreate: true`. `STS2_PATCH_WATCH=0` turns the watcher off for one process.

## Safety rules

- Nothing writes under the game folder, Steam, or the Workshop content folder. Two tools have effects that leave the machine. `workshop_deploy` needs `confirmUpload: true` per call, re-runs the prerequisites itself, and is gated client-side by `hooks/workshop-guard.js`. `patch_file_issues` needs `confirmCreate: true` per call. The watcher files issues only when `autoFileIssues` is set in the config. Issues go only to repos owned by the account gh is already logged in as; the server never logs in or switches accounts.
- `env_mp_test_plan` only plans a local co-op test; the server never starts or ends a game process. The user runs the boilerplate's `scripts/mp-test.ps1`.
- `game_state` and `game_screenshot` only read (GET `/state`, GET `/screenshot`); the bridge binds 127.0.0.1 only and checks a per-process token and the Host header. Building the bridge never deploys it; the user copies it into a mods folder.
- `game_console` and `game_run` are the only tools that change a game: POST only, same token and host checks, and the bridge refuses them unless that copy runs from `%LOCALAPPDATA%\sts2-mp-test\game` with `STS2_BRIDGE_ALLOW_ACTIONS=1` (`ActionGate`). `game_console` refuses the four commands whose effect leaves the machine (`sentry`, `cloud`, `leaderboard`, `achievement`).
- Reference tools refuse to run if the decompiled repo ever gains a git remote; that repo is local-only by design.
- Every reference result carries a reminder that the decompiled code is Mega Crit's and is not to be copied into a mod.

## Development

```
dotnet build -c Release
dotnet test tests/Sts2DevMcp.Tests          # unit + loopback tests, no game needed
python scripts/smoke-test.py                # every tool once, over real stdio
python scripts/call-tool.py ref_get_type '{"fullTypeName":"NMapDrawings"}'
# call-tool runs the newer of bin/Debug and bin/Release (--dll overrides) and warns on stderr if it is older than the sources
python scripts/test_call_tool.py            # call-tool unit tests
```

Layout: `Program.cs` hosts the stdio server; `src/Services` holds path discovery (including branch folders), reference status, process running, the Steam client probe and the ModUploader wrapper; `src/Tools` holds one static class per tool group; `src/Compendium` holds the Roslyn extractor, schema, localization loader and the per-branch cache store; `hooks/` holds the client-side deploy gate; `scripts/` holds the installer, the self-updating launcher, the branch fetch and refresh scripts, and the two test drivers. Rehearse the upload path with `python scripts/call-tool.py workshop_deploy '{"repoPath":"...","changeNote":"...","dryRun":true}'`; no test ever performs a real upload.
