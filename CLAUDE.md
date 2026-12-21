# sts2-dev-mcp

C# stdio MCP server (ModelContextProtocol 2.x, .NET 9) exposing Slay the Spire 2 mod-development helpers. Read `../planning/sts2-dev-mcp-plan.md` for the tool inventory and phases; this repo implements phase 1, phase 2a (the `compendium_*` group) and the `workshop_*` group (steam workshop publishing through mega crit's ModUploader).

## invariants

- tools wrap scripts and files in `../sts2-mod-boilerplate`; do not duplicate their logic here, call them
- no tool may write under the game folder, any Steam folder, or the Workshop folder; deploy tools (phase 2+) must take an explicit `deployToLiveGame: true` per call
- `workshop_deploy` is the only tool that publishes a mod: it requires `confirmUpload: true` per call, re-runs `workshop_check_prerequisites` itself, and never uploads from a test (`dryRun: true` rehearses). `hooks/workshop-guard.js` is the client-side gate; it must keep failing closed and must keep returning an `ask` decision rather than `allow`
- the mod repo owns its listing: `workshop/workshop.json` and `workshop/mod_id.txt` are read from the repo and copied into `dist/`; the server never treats anything under `dist/` as the source of truth
- the decompiled repo at `../decompiled` is local-only; `Workspace.AssertDecompiledHasNoRemote` must stay in every ref tool
- every env/ref result includes `ReferenceStatus`; every ref result includes the copyright reminder
- child processes never inherit stdin (it is the protocol stream); `ProcessRunner` redirects and closes it
- throw `McpException` for user-facing errors so the message reaches the client; other exceptions are hidden by the SDK
- startup never exits on a bad workspace: an exit before the handshake shows only as CONNECTION_CLOSED. `StartupCheck` (only `sts2-mod-boilerplate` is required; `decompiled` stays optional so `ref_refresh_decompiled` can rebuild it) writes one stderr line, and on failure the server starts degraded, with call-tool and read-resource filters that throw `McpException(problem)`. the host content root stays pinned to `AppContext.BaseDirectory`, never the cwd
- tool names are flat and prefixed by group: `env_`, `ref_`, `compendium_`, `scaffold_`, `build_`, `run_`, `knowledge_`, `workshop_`, `game_`, `patch_`
- patch watch (`src/Services/PatchWatch`) reports a finding only when a change touches something the mod references; keep the rules in `ImpactAnalyzer` pure and unit-tested, git and network access in `PatchImpactService` / `PatchWatchRunner`. `RealWorkspaceImpactTests` (qol v0.111.0 -> v0.113.0 must flag WhittlingKnife, at most 15 medium+ findings) is the relevance regression check
- live (`main`) and beta share one version sequence but not one folder, and a renamed tag keeps its old folder: patch watch diffs `<tag>:<folder>` trees and finds the folder by its release_info.json version (`FolderAtAsync`), never by the tag's name. it decompiles only an install newer than its reference
- raising a mod's `min_game_version` must never hide a skipped finding (`OpenFindingsTests`). a new type's finding id uses the version that added the type, so later patches neither re-alert nor re-file it
- GitHub issues leave the machine: `patch_file_issues` creates only with `confirmCreate: true`, the watcher only with `autoFileIssues: true` in `patch-watch.json` (default false), and both go through `IssueFiler`, which refuses repos the logged-in gh account does not own and never logs in or switches accounts. the watcher never deploys, bumps versions or uploads
- `hooks/patch-alert.js` is informational and fails open (prints nothing); it must stay silent unless the cwd's mod has findings at or above `minSeverity`
- `game_*` tools reach a running game only through the `bridge/` mod: it binds 127.0.0.1, checks the discovery-file token, and its build never deploys (opt-in `-p:BridgeDeployDir`). game-api access lives only in `bridge/Sts2DevBridge/src`; everything else stays in `bridge/Sts2DevBridge.Core` so it is unit-tested. bump `BridgeProtocol.Version` on any wire change. every state-mutating route goes through `ActionGate` (env `STS2_BRIDGE_ALLOW_ACTIONS=1` + mp-test mirror only) and a command policy (`game_console` denies only `sentry`, `cloud`, `leaderboard` and `achievement`, which reach outside the test copy); the unlock-all harmony patch (`UnlockAllPatch`) is applied only when the same gate decision is open and never writes the progress save; run saves made in the mirror carry the derived unlock state
- the compendium returns facts (numbers, names, membership) and source-type citations, never prose summaries of algorithms; when an extractor cannot reduce a value it keeps the raw expression and adds a warning rather than dropping the record
- rendered text (`TextRenderer`) substitutes only values the extractor proved; an unknown placeholder stays in braces and is listed in `unrendered`, never guessed. monster `ai` is the literal state graph read from `GenerateMoveStateMachine`; conditions and weights that are code stay as compacted source text
- bump `CompendiumExtractor.Version` whenever the schema or extraction rules change so cached `*.compendium.json` files rebuild
- tool results that carry a `ContentRecord` must declare the field as `object`, or System.Text.Json drops every kind-specific property

## workflow

- build: `dotnet build -c Release`
- test: `dotnet test tests/Sts2DevMcp.Tests` (unit + loopback, no game), `python scripts/smoke-test.py` (all tools, real stdio) or `python scripts/call-tool.py <tool> '<json>'`
- install for Claude Code: `powershell -File scripts/install.ps1` once; sessions then fetch the newest `build-*` release through `scripts/launch.cmd`. while changing the server, `install.ps1 -Build` plus `STS2_DEV_MCP_LOCAL=1` runs `dist/local` instead
- a running session keeps the build it started with: after a merge to main, restart Claude Code once the release workflow has finished to get new tools. `env_check_prerequisites` returns `ServerBuild.Stale` only when the newest release has commits the running build lacks (github compare), never on a bare tag mismatch
- never write to stdout from the launcher scripts; it is the protocol stream
- xml doc comments on every public type and tool; inline comments lowercase and brief
