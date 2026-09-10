# sts2-dev-mcp

An MCP server for building Slay the Spire 2 mods with an agent. It makes the things a modder otherwise re-derives every session one tool call away: where the game is, whether the toolchain is complete, the decompiled source of any game or BaseLib type, the vanilla localization tables inside the game's pck, what changed between two game versions, and a shared friction log.

Phase 1 of the plan in `../planning/sts2-dev-mcp-plan.md`. Every tool wraps a script or a file that already exists in [sts2-mod-boilerplate](../sts2-mod-boilerplate); the server adds no new build or scaffolding logic.

## Requirements

- .NET SDK 9
- The workspace layout this repo was designed for: `sts2-mod-boilerplate/`, `decompiled/` and this repo as siblings under one root
- `python` on PATH for the pck tools (the boilerplate's `pck-extract.py`)
- `git` and `ilspycmd` for `ref_refresh_decompiled` and `ref_diff_versions`

## Install

```
pwsh scripts/install.ps1
```

Publishes to `dist/` and registers the server with Claude Code at user scope, pinning the workspace root through `STS2MODS_ROOT`. Re-run after pulling changes. `claude mcp list` should then show `sts2-dev-mcp`.

## Tools

| Tool | What it returns |
|---|---|
| `env_detect_paths` | game folder, data folder, mods folder, Workshop folder, release info, reference status |
| `env_check_prerequisites` | the check-env table plus ilspycmd and git |
| `env_game_version` | release_info.json of the installed game vs the decompiled reference |
| `env_baselib_version` | installed BaseLib version; optionally whether a manifest's min_version is satisfied |
| `ref_get_type` | decompiled C# of one type from the local reference repo |
| `ref_inspect_pck` | file listing of the game's pck or a mod's pck |
| `ref_search_localization` | matching localization tables in the pck, optionally extracted |
| `ref_refresh_decompiled` | re-decompiles and tags the current game version |
| `ref_diff_versions` | diff between two decompiled versions |
| `knowledge_record_friction` | appends an entry to `.claude/friction-log.jsonl` at the workspace root |
| `knowledge_list_friction` | lists entries, filterable |
| `knowledge_get_guide_section` | one section of a guide chapter |
| `knowledge_search_guides` | search across the guide |

Every env and ref result carries `referenceStatus` (`current`, `stale`, `missing`, `game-not-found`) so an agent knows when a signature may have changed since the last decompile.

## Safety rules

- Nothing writes under the game folder, Steam, or the Workshop content folder. Phase 1 has no deploy tool at all.
- Reference tools refuse to run if the decompiled repo ever gains a git remote; that repo is local-only by design.
- Every reference result carries a reminder that the decompiled code is Mega Crit's and is not to be copied into a mod.

## Development

```
dotnet build -c Release
python scripts/smoke-test.py                # every tool once, over real stdio
python scripts/call-tool.py ref_get_type '{"fullTypeName":"NMapDrawings"}'
```

Layout: `Program.cs` hosts the stdio server; `src/Services` holds path discovery, reference status and process running; `src/Tools` holds one static class per tool group.
