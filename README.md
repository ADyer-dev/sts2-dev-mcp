# sts2-dev-mcp

[![test](https://github.com/ADyer-dev/sts2-dev-mcp/actions/workflows/test.yml/badge.svg)](https://github.com/ADyer-dev/sts2-dev-mcp/actions/workflows/test.yml)

An MCP server that lets an AI coding agent work on Slay the Spire 2 mods with real information instead of guesses. The agent can look up any game type, query every card, relic and monster, see what a game update changed, and drive a running copy of the game to check that a mod works.

[MCP](https://modelcontextprotocol.io) (Model Context Protocol) is the open standard that lets AI agents call external tools. This server exposes 34 of them.

> Unofficial fan project. Not affiliated with or endorsed by Mega Crit. It needs your own installed copy of the game, and this repository contains no game code, text or art.

## What an agent can do with it

| Group | Tools | Answers |
|---|---|---|
| `env_*` | 5 | Where is the game, which version is it, is the toolchain complete? |
| `ref_*` | 5 | What does this game class look like, and what changed between two versions? |
| `compendium_*` | 9 | What does this card do, what can spawn in act 2, how are rewards rolled? |
| `game_*` | 4 | What is on screen right now? Run this console command and show me the result. |
| `knowledge_*` | 4 | What does the modding guide say, and has this problem come up before? |
| `patch_*` | 4 | Did the last game update touch anything this mod uses? File an issue for it. |
| `workshop_*` | 3 | Is this mod ready to publish? Package it and upload it to Steam. |

Every tool is documented in [docs/reference.md](docs/reference.md).

## How it works

```mermaid
flowchart LR
  agent[AI agent] -->|stdio| server[sts2-dev-mcp<br/>.NET 9]
  server -->|Roslyn, syntax only| ref[(Local decompiled<br/>reference)]
  server -->|HTTP on 127.0.0.1<br/>per-process token| bridge[Bridge mod<br/>inside the game]
  bridge --> game[Slay the Spire 2]
  server -->|ModUploader| steam[Steam Workshop]
```

- **Compendium:** Roslyn parses the locally decompiled source once, joins it to the game's own text tables, and caches a searchable database. Building it takes about two seconds.
- **Live game:** a small bridge mod runs inside the game and serves state, screenshots and console access to the server over loopback HTTP.
- **Patch watch:** a background check decompiles new game versions and reports only the changes that touch something a mod uses. A finding stays open until it is handled or dismissed.
- **Two game branches:** the live and beta versions are kept side by side, so an agent can compare them and keep a mod working on both.

## Design decisions

| Decision | Why |
|---|---|
| Loopback only, with a per-process token and a Host header check | Any web page can send requests to localhost. The token, compared in constant time, and the Host check stop a page from controlling the game. |
| Changing the game is off by default | `game_console` and `game_run` work only in a separate test copy started with an explicit opt-in, so an agent cannot touch a real save. |
| Console commands that reach outside the machine are blocked | Leaderboards, achievements, cloud saves and crash reports affect other people or the player's account. |
| Publishing is gated twice | An upload is public and hard to take back. The server needs an explicit flag and a passing prerequisite check, and the included hook makes the agent stop and ask the owner to approve. |
| Starts degraded instead of crashing | If setup is incomplete, the tools stay listed and each call says what is wrong and how to fix it. A crashed server tells the agent nothing. |
| The decompiled reference can never be pushed | The code belongs to Mega Crit. Reference tools refuse to run if that local repository ever gains a remote. |
| Every answer says how fresh it is | Results carry a reference status, so an agent knows when a signature may be out of date after a game update. |

## Tests

```
dotnet test tests/Sts2DevMcp.Tests
```

More than 700 unit and loopback tests run in a few seconds and need neither the game nor Steam. They run on GitHub for every pull request.

## Setup

Built for Windows with .NET SDK 9 and an installed copy of the game. It expects a workspace that holds a mod boilerplate and the local decompiled reference as sibling folders. The full requirements, install steps and workspace layout are in [docs/reference.md](docs/reference.md#requirements).

## Project layout

```
Program.cs         stdio server host
src/Tools          one class per tool group
src/Services       path discovery, game branches, Steam and uploader wrappers
src/Compendium     Roslyn extractor, schema, text loader, cache
bridge/            the in-game bridge mod and its shared wire contract
hooks/             approval gate for Workshop uploads, alert for game patches
tests/             unit and loopback tests
```

## License

[MIT](LICENSE). Slay the Spire 2 and its content belong to Mega Crit.
