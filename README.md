English | [日本語](README.ja.md)

# Grok Bot Agent Harness

**An open-source harness for extending Grok Bot with external AI agents, persistent memory, and native tool integration.**

Originally developed for real-world personal AI automation, this project separates reusable agent infrastructure from private user data.

- Native Grok Bot capabilities, including X search
- External reasoning through Grok Build and OpenClaw
- Git-backed persistent memory and state management
- Configurable tools and agent roles
- Standalone demos and built-in self-tests

MIT License · C# · .NET · PowerShell

---

## Architecture Overview

While leveraging Grok Bot or Business Dot for chat, scheduled runs, and authenticated native tools (X search, Notion integration, user notifications), this harness offloads investigation, reasoning, memory management, and Git publication to external coding agent CLIs or OpenClaw Gateway.

```mermaid
flowchart TB
  subgraph Caller["Caller Environment"]
    Bot["Caller Bot (Grok Bot / Business Dot)"]
    Native["Native Capabilities (x-fetch, notion-fetch, notion-question, notion-append, native-reply)"]
    Bot <--> Native
  end

  subgraph Harness["Public Harness (This Repository)"]
    Runtime["Shared Runtime (Run-BotRuntime.cs)"]
  end

  subgraph External["External Reasoning & Storage"]
    Agent["External Agent (Grok CLI / Grok Build / OpenClaw Gateway)"]
    Repo["Private Consumer Repo (catalog.json, role.md, state.md, history.md)"]
  end

  Bot -->|"1. Event or Result (Outreach / dot-exchange)"| Runtime
  Runtime -->|"2. Isolated Snapshot"| Agent
  Agent -->|"3. decision.json & Memory Diffs"| Runtime
  Runtime -->|"4. Capability Call"| Bot
  Runtime <-->|"5. Config & Git Commits"| Repo
```

Bot-specific definitions, roles, memory, and operational history stay in your private consumer repository. This public repository provides the reusable shared runtime (C# file-based apps), generic templates, tool contracts, design guides, and standalone demos.

## Key Features

- **Git-backed state and memory persistence**: Tracks raw intake payloads, agent decisions, memory file diffs, operation results, and delivery records as Git commits, with conflict detection (`premise_changed`) and idempotent re-publication (`publish` / `recover-publication`).
- **Agent-led investigation and reasoning**: The backend chooses sources, tools and attempts under its own permissions. The catalog defines operations the caller can perform, not an allowlist for the agent.
- **Separation via external catalog (`bots/catalog.json`)**: Declare per-bot subsets of the 5 built-in capabilities, memory resources, reference files, and capability description overrides without modifying the shared runtime.
- **Three integration paths**:
  - **Direct collaboration path (`bot` / `agent` + `Render-DotDirectApply.ps1`)**: On-demand CLI invoked from a connected PC via [Agent Facade CLI](https://github.com/suusanex/codex_agent_facade) without resident polling or gateway dependency; supports declarative capabilities, execution config (`primary` / `secondary`), one-time handoff on an explicit usage-limit failure, including after operations, structured stop reporting, and 3-layer per-role independent Plugin/Skill generation (`-PluginOutDir` / `-PluginZipDir`, with `-ProcedureDelivery pc-file` fallback when Scheduled runs cannot load custom Plugin skills).
  - **Outreach path (`start` / `result` / `publish`)**: Standard CLI flow via Grok CLI / Grok Build or OpenClaw Gateway.
  - **Dot file-exchange path (`dot-exchange` + `Render-DotApply.ps1`)**: A resident host for Business Dot communicating over shared `request.json` / `result-<opId>.json` files, paired with a setup prompt renderer.

## Quick Start (Standalone Verification)

Prerequisites: `.NET 10 SDK` or later (`.NET 11 SDK` or later recommended for multi-file `#:include` execution), `git`, and `pwsh` (PowerShell 7.4+).

### 1. Sample Bot X Search Round-Trip Demo

Runs a full cycle in a temporary directory using a fictional X advisor bot (`sample-x-advisor`): generating an `x-fetch` (`kind="search"`) request, returning a stub result, running Round 2 reasoning, and committing `native-reply` notification and memory updates to Git—no production environment, API keys, or live Grok Bot required.

```powershell
dotnet run --file samples/Run-SampleXSearchDemo.cs
```

### 2. Dot Setup Prompt Generation Demo

Combines the shared template [templates/dot-apply-in-chat.md](templates/dot-apply-in-chat.md) with parameter JSON to generate the 4 setup instructions for Business Dot.

```powershell
pwsh -File scripts/Render-DotApply.ps1 -ParametersPath samples/dot-exchange-demo/sample-dot-params.json
```

### 3. Built-in Self-Tests

```powershell
dotnet run --file scripts/Run-BotRuntime.cs -- --self-test
dotnet run --file scripts/Run-BotRuntime.cs -- --outreach-self-test
dotnet run --file scripts/Run-BotRuntime.cs -- --dot-exchange-self-test
dotnet run --file scripts/Run-BotRuntime.cs -- --collab-self-test
```

## Integrating into a Private Consumer Repo (Git Submodule)

Example layout referencing this repository as `harness` from a personal bot operations repository:

```powershell
git submodule add https://github.com/suusanex/grok_bot_agent_harness.git harness
```

In your consumer repository, prepare:

1. `bots/catalog.json` — Define `resources`, `bots`, and allowed capability subsets ([docs/runtime.md](docs/runtime.md)).
2. `bots/<bot-id>/role.md` and memory files (using [templates/role.md](templates/role.md) and [templates/state.md](templates/state.md) as starting templates).
3. Run `harness/scripts/Run-BotRuntime.cs` with `--catalog bots/catalog.json`, or from the repository root containing `bots/catalog.json`.
4. To run `dot-exchange` as a resident host, pre-publish the runtime and generate Dot setup instructions from `bots/dot-exchange-params.json`:

```powershell
dotnet publish harness/scripts/Run-BotRuntime.cs -p:PublishAot=false --no-self-contained -o scripts/bin/dot-runtime
dotnet publish harness/scripts/Run-BotRuntime.cs -c Release -r win-x64 --self-contained true -p:PublishAot=false -o scripts/bin/direct-runtime
dotnet publish harness/scripts/Run-BotRuntimeTray.cs -o scripts/bin/dot-runtime-tray
pwsh -File harness/scripts/Render-DotApply.ps1 -ParametersPath bots/dot-exchange-params.json
pwsh -File harness/scripts/Render-DotDirectApply.ps1 -ParametersPath bots/dot-direct-params.json
```

To run `dot-exchange` from the Windows system tray without a console window (requires Windows 10/11 with Windows App Runtime 2.x):

```powershell
scripts\bin\dot-runtime-tray\Run-BotRuntimeTray.exe -- dot-exchange --data-root C:\path\to\data --remote https://github.com/<owner>/<repo>.git --branch main --mode watch --fallback-seconds 0
```

## Directory Structure

| Path | Description |
| --- | --- |
| `scripts/Run-BotRuntime.cs` | Entry point for the shared runtime (C# file-based app) |
| `scripts/Run-BotRuntimeTray.cs` | Entry point for the Windows system-tray launcher (`Microsoft.UI.Reactor`, file-based app) |
| `scripts/bot-runtime-tray/` | Tray launcher modules (`TrayOptions`, `BotRuntimeSupervisor`, `TrayUi`, `TraySelfTest`) |
| `scripts/bot-runtime/` | Core runtime modules (`Definitions`, `Outreach`, `DotExchange`, `Publisher`, `Host`, `AgentAdapter`, `MemoryDiff`, `SelfTest`, etc.) |
| `scripts/Invoke-DotRuntime.ps1` | Host wrapper script for launching the pre-published runtime DLL |
| `scripts/Render-DotApply.ps1` | Generates Dot setup instructions from `templates/dot-apply-in-chat.md` and parameter JSON |
| `templates/` | Canonical Outreach / Dot exchange operation instructions and bot role/state templates |
| `docs/` | Runtime specifications, tool contracts, bot design guide, and verification policy |
| `samples/` | Standalone X search round-trip demo and Dot parameter samples |

## Documentation & License

*(Detailed design docs in `docs/` are currently written in Japanese.)*

- [Shared Runtime Specification](docs/runtime.md)
- [Tool Boundaries & Responsibilities](docs/tool-contracts.md)
- [Bot Design Guide](docs/bot-design-guide.md)
- [Verification Policy](docs/verification-policy.md)
- License: [MIT License](LICENSE)
