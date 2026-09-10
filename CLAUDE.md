# sts2-dev-mcp

C# stdio MCP server (ModelContextProtocol 2.x, .NET 9) exposing Slay the Spire 2 mod-development helpers. Read `../planning/sts2-dev-mcp-plan.md` for the tool inventory and phases; this repo implements phase 1.

## invariants

- tools wrap scripts and files in `../sts2-mod-boilerplate`; do not duplicate their logic here, call them
- no tool may write under the game folder, any Steam folder, or the Workshop folder; deploy tools (phase 2+) must take an explicit `deployToLiveGame: true` per call
- the decompiled repo at `../decompiled` is local-only; `Workspace.AssertDecompiledHasNoRemote` must stay in every ref tool
- every env/ref result includes `ReferenceStatus`; every ref result includes the copyright reminder
- child processes never inherit stdin (it is the protocol stream); `ProcessRunner` redirects and closes it
- throw `McpException` for user-facing errors so the message reaches the client; other exceptions are hidden by the SDK
- tool names are flat and prefixed by group: `env_`, `ref_`, `scaffold_`, `build_`, `run_`, `knowledge_`

## workflow

- build: `dotnet build -c Release`
- test: `python scripts/smoke-test.py` (all tools, real stdio) or `python scripts/call-tool.py <tool> '<json>'`
- install for Claude Code: `pwsh scripts/install.ps1`
- xml doc comments on every public type and tool; inline comments lowercase and brief
