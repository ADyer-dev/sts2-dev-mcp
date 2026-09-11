# sts2-dev-mcp

C# stdio MCP server (ModelContextProtocol 2.x, .NET 9) exposing Slay the Spire 2 mod-development helpers. Read `../planning/sts2-dev-mcp-plan.md` for the tool inventory and phases; this repo implements phase 1 and phase 2a (the `compendium_*` group).

## invariants

- tools wrap scripts and files in `../sts2-mod-boilerplate`; do not duplicate their logic here, call them
- no tool may write under the game folder, any Steam folder, or the Workshop folder; deploy tools (phase 2+) must take an explicit `deployToLiveGame: true` per call
- the decompiled repo at `../decompiled` is local-only; `Workspace.AssertDecompiledHasNoRemote` must stay in every ref tool
- every env/ref result includes `ReferenceStatus`; every ref result includes the copyright reminder
- child processes never inherit stdin (it is the protocol stream); `ProcessRunner` redirects and closes it
- throw `McpException` for user-facing errors so the message reaches the client; other exceptions are hidden by the SDK
- tool names are flat and prefixed by group: `env_`, `ref_`, `compendium_`, `scaffold_`, `build_`, `run_`, `knowledge_`
- the compendium returns facts (numbers, names, membership) and source-type citations, never prose summaries of algorithms; when an extractor cannot reduce a value it keeps the raw expression and adds a warning rather than dropping the record
- rendered text (`TextRenderer`) substitutes only values the extractor proved; an unknown placeholder stays in braces and is listed in `unrendered`, never guessed. monster `ai` is the literal state graph read from `GenerateMoveStateMachine`; conditions and weights that are code stay as compacted source text
- bump `CompendiumExtractor.Version` whenever the schema or extraction rules change so cached `*.compendium.json` files rebuild
- tool results that carry a `ContentRecord` must declare the field as `object`, or System.Text.Json drops every kind-specific property

## workflow

- build: `dotnet build -c Release`
- test: `python scripts/smoke-test.py` (all tools, real stdio) or `python scripts/call-tool.py <tool> '<json>'`
- install for Claude Code: `powershell -File scripts/install.ps1` once; sessions then fetch the newest `build-*` release through `scripts/launch.cmd`. while changing the server, `install.ps1 -Build` plus `STS2_DEV_MCP_LOCAL=1` runs `dist/local` instead
- never write to stdout from the launcher scripts; it is the protocol stream
- xml doc comments on every public type and tool; inline comments lowercase and brief
