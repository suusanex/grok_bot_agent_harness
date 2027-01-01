# Bot 設計・導入ガイド

本ハーネスを使って新しい声かけ Bot・相談 Bot を設計し、利用側リポジトリへ組み込む手順のガイドです。

## 1. 責務を設計する

Bot 固有部（利用側リポジトリ）と共通機構（本ハーネス）を明確に分けます。

- **利用側リポジトリに置くもの**:
  - `bots/catalog.json`（Bot 定義・記憶資源・許可能力・参照資料一覧）
  - `bots/<bot-id>/role.md`（役割・価値判断基準・通知方針、[templates/role.md](../templates/role.md) 参照）
  - `bots/<bot-id>/state.md` / 共有記憶ファイル / 履歴ファイル（[templates/state.md](../templates/state.md) 参照）
  - リリース用設定プロンプトや `bots/dot-exchange-params.json`（ホスト名・交換ディレクトリ・URL・タグ等の環境固有値）
- **本ハーネス側に残すもの**:
  - `scripts/Run-BotRuntime.cs` および `scripts/bot-runtime/*.cs`
  - `scripts/Render-DotApply.ps1` および [templates/dot-apply-in-chat.md](../templates/dot-apply-in-chat.md)
  - [templates/outreach-operation.md](../templates/outreach-operation.md) などの汎用手順

## 2. カタログと記憶資源を定義する

1. 書き換え対象となる Markdown ファイルを `resources` に登録し、`writers` を最小権限に絞ります。チャットからの更新を複数 Bot で共有するファイルのみ `"merge_chat_updates": true` にします。
2. `bots/catalog.json` のトップレベル `capabilities` 配列に必要な能力を宣言するか、後方互換の既定 5 能力（[docs/tool-contracts.md](tool-contracts.md)）から必要な最小限を `bots[].capabilities` に選びます。公開 Web で取得できる情報を Bot 側へ委譲するカスタム読取能力を増やさないでください。
3. 能力説明にプロジェクトや連携先の補足が必要な場合は、Runtime コードを変更せず `bots[].capability_descriptions` に書きます。
4. 判断時の補足参照資料は `reference_files` / `reference_directories` に列挙します（`MemoryDiff` の変更対象にはなりません）。

## 3. ローカルで一巡を確認する

実モデルや実 Bot に接続する前に、まず利用側リポジトリ上で `Test-*.cs` のような File-based app を使い、以下の順で確認します。

1. `Outreach.RunAsync`（または `complete` / `request-operations` を呼び出すテスト用ランチ）にスタブ判断・スタブ結果を与え、`execute` → `result` → `finished` と記憶更新の Git 公開が通ること。
2. 未許可能力・引数欠落・競合更新（`premise_changed`）が安全に停止すること。
3. Business Dot 経路を使う場合は `pwsh -File harness/scripts/Render-DotApply.ps1 -ParametersPath bots/dot-exchange-params.json` が未解決プレースホルダなしで生成できること。
