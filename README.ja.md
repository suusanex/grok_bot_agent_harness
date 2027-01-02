[English](README.md) | 日本語

# grok_bot_agent_harness

Grok Bot や Business 版 Dot のチャット・定期実行・外部ツール連携（X 検索、Notion 連携、本人通知など）を生かしつつ、調査・思考・記憶管理・Git 公開の共通制御を外部のコーディングエージェント CLI または OpenClaw Gateway へ分離する共通ハーネスです。

Bot 固有の定義・ロール・記憶・運用履歴は利用側のプライベートリポジトリ等に残し、このリポジトリは公開・再利用可能な共通 Runtime（C# File-based apps）、汎用テンプレート、ツール契約、設計ガイド、単独実行可能なサンプルを提供します。

## 構成概要

```mermaid
flowchart TB
  subgraph Caller["起動元環境"]
    Bot["起動元 Bot (Grok Bot / Business Dot)"]
    Native["組み込み能力 (x-fetch, notion-fetch, notion-question, notion-append, native-reply)"]
    Bot <--> Native
  end

  subgraph Harness["公開ハーネス (本リポジトリ)"]
    Runtime["共通 Runtime (Run-BotRuntime.cs)"]
  end

  subgraph External["外部判断・記憶管理"]
    Agent["外部エージェント (Grok CLI / Grok Build / OpenClaw Gateway)"]
    Repo["利用側リポジトリ (catalog.json, role.md, state.md, history.md)"]
  end

  Bot -->|"1. 起動・結果返却 (Outreach / dot-exchange)"| Runtime
  Runtime -->|"2. 固定スナップショット"| Agent
  Agent -->|"3. decision.json と記憶差分"| Runtime
  Runtime -->|"4. 能力実行の委譲"| Bot
  Runtime <-->|"5. 設定読取・Git コミット公開"| Repo
```

## 特徴

- **Git バックエンドによる状態・記憶の保全**: 受付原文・判断出力・記憶ファイル差分・操作結果・配信記録を Git コミットとして追跡し、競合検出（`premise_changed`）と冪等な再公開（`publish` / `recover-publication`）を行います。
- **バックエンド主体の調査・判断**: 情報源・ツール・試行順は各バックエンドが選びます。カタログは起動元への代行依頼の契約であり、判断担当の手段を制限しません。
- **外部カタログ (`bots/catalog.json`) による分離**: 組み込み 5 能力の中から Bot ごとに許可する能力・記憶資源・参照ファイル・能力説明の上書きを宣言でき、共通 Runtime のコードを変更せずに個人運用の Bot を構成できます。
- **3 つの起動経路**:
  - **直接協働経路 (`bot` / `agent` + `Render-DotDirectApply.ps1`)**: 常駐監視や Gateway に依存せず、Bot が利用可能な接続 PC 上で都度起動し、[Agent Facade CLI](https://github.com/suusanex/codex_agent_facade) を介してバックエンド CLI を呼び出す経路。宣言的能力スキーマ、優先/代替実行設定（`primary` / `secondary`）、固有操作後も含む明示的な利用上限時の1回引き継ぎ、停止時の構造化報告、および 3 層分離・1役割=1独立 Plugin/Skill 生成（`-PluginOutDir` / `-PluginZipDir`、Scheduled 参照不可時のみの `-ProcedureDelivery pc-file` フォールバック）に対応。
  - **Outreach 経路 (`start` / `result` / `publish`)**: Grok CLI または OpenClaw Gateway を使った共通フロー。
  - **Dot ファイル交換経路 (`dot-exchange` + `Render-DotApply.ps1`)**: Business 版 Dot から接続 PC の独立ホストへ `request.json` / `result-<opId>.json` 経由で連携する常駐ホストと、設定プロンプト生成テンプレート。

## クイックスタート（公開リポジトリ単体での確認）

前提: `.NET 10 SDK` 以降（複数ファイル `#:include` を含む実行には `.NET 11 SDK` 以降を推奨）、`git`、`pwsh`（PowerShell 7.4 以降）。

### 1. サンプル Bot による X 検索往復デモ

架空の X 紹介 Bot（`sample-x-advisor`）を使い、`x-fetch` (`kind="search"`) の要求生成 → スタブ結果の返却 → Round 2 判断 → `native-reply` 通知と記憶更新の Git 公開までを一時ディレクトリ上で一巡します（本番環境・API キー・実 Grok Bot は不要）。

```powershell
dotnet run --file samples/Run-SampleXSearchDemo.cs
```

### 2. Dot 設定プロンプトの生成デモ

共通テンプレート [templates/dot-apply-in-chat.md](templates/dot-apply-in-chat.md) とパラメータ JSON を結合し、Business 版 Dot 向けの 4 指示文を生成します。

```powershell
pwsh -File scripts/Render-DotApply.ps1 -ParametersPath samples/dot-exchange-demo/sample-dot-params.json
```

### 3. 組み込み自己試験

```powershell
dotnet run --file scripts/Run-BotRuntime.cs -- --self-test
dotnet run --file scripts/Run-BotRuntime.cs -- --outreach-self-test
dotnet run --file scripts/Run-BotRuntime.cs -- --dot-exchange-self-test
dotnet run --file scripts/Run-BotRuntime.cs -- --collab-self-test
```

## 利用側リポジトリへの組み込み（Git submodule）

個人の Bot 運用リポジトリから本リポジトリを `harness` として参照する構成例です。

```powershell
git submodule add https://github.com/suusanex/grok_bot_agent_harness.git harness
```

利用側リポジトリでは次を用意します。

1. `bots/catalog.json` — 利用する Bot の `resources`・`bots`・組み込み能力の部分集合を定義（[docs/runtime.md](docs/runtime.md)）。
2. `bots/<bot-id>/role.md` および記憶ファイル（[templates/role.md](templates/role.md)、[templates/state.md](templates/state.md) を雛形に作成）。
3. 実行時は `--catalog bots/catalog.json` を渡すか、`bots/catalog.json` を持つリポジトリルートを作業ディレクトリとして `harness/scripts/Run-BotRuntime.cs` を実行します。
4. `dot-exchange` を常駐させる場合はホスト上で事前ビルドし、`bots/dot-exchange-params.json` から `harness/scripts/Render-DotApply.ps1` で Dot 側指示を生成します。

```powershell
dotnet publish harness/scripts/Run-BotRuntime.cs -p:PublishAot=false --no-self-contained -o scripts/bin/dot-runtime
dotnet publish harness/scripts/Run-BotRuntime.cs -c Release -r win-x64 --self-contained true -p:PublishAot=false -o scripts/bin/direct-runtime
dotnet publish harness/scripts/Run-BotRuntimeTray.cs -o scripts/bin/dot-runtime-tray
pwsh -File harness/scripts/Render-DotApply.ps1 -ParametersPath bots/dot-exchange-params.json
pwsh -File harness/scripts/Render-DotDirectApply.ps1 -ParametersPath bots/dot-direct-params.json
```

Windows のユーザーセッションでコンソールウィンドウを出さずに `dot-exchange` をタスクトレイ常駐させる場合（Windows 10/11 と Windows App Runtime 2.x が必要）は次のように起動します。

```powershell
scripts\bin\dot-runtime-tray\Run-BotRuntimeTray.exe -- dot-exchange --data-root C:\path\to\data --remote https://github.com/<owner>/<repo>.git --branch main --mode watch --fallback-seconds 0
```

## ディレクトリ構成

| パス | 内容 |
| --- | --- |
| `scripts/Run-BotRuntime.cs` | 共通 Runtime のエントリポイント（File-based app） |
| `scripts/Run-BotRuntimeTray.cs` | Windows タスクトレイランチャーのエントリポイント（`Microsoft.UI.Reactor`、File-based app） |
| `scripts/bot-runtime-tray/` | タスクトレイランチャー本体（`TrayOptions`, `BotRuntimeSupervisor`, `TrayUi`, `TraySelfTest`） |
| `scripts/bot-runtime/` | Runtime 本体（`Definitions`, `Outreach`, `DotExchange`, `Publisher`, `Host`, `AgentAdapter`, `MemoryDiff`, `SelfTest` 等） |
| `scripts/Invoke-DotRuntime.ps1` | 事前ビルド済み Runtime DLL を起動するホスト用ラッパー |
| `scripts/Render-DotApply.ps1` | `templates/dot-apply-in-chat.md` とパラメータ JSON から Dot 設定指示を生成 |
| `templates/` | Outreach / Dot 交換の正本手順・Bot ロール/状態テンプレート |
| `docs/` | Runtime 契約・ツール境界・Bot 設計ガイド・検証方針 |
| `samples/` | 単独実行可能な X 検索往復デモおよび Dot パラメータサンプル |

## ドキュメントとライセンス

- [共通 Runtime 仕様](docs/runtime.md)
- [ツール境界と調査・操作の責務](docs/tool-contracts.md)
- [Bot 設計ガイド](docs/bot-design-guide.md)
- [検証方針](docs/verification-policy.md)
- ライセンス: [MIT License](LICENSE)
