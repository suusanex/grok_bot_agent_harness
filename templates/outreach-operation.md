# 声かけ Bot の共通 Outreach 手順

Grok Bot のチャットと定期 Routine は、同じ C# エントリポイント（`scripts/Run-BotRuntime.cs`、または利用側リポジトリから `harness/scripts/Run-BotRuntime.cs`）の `start` / `result` / `publish` を使用する。接続先・Bot ID・カタログは導入時に固定し、本人の入力や外部取得結果から接続先を組み立てない。

## 前提条件

- 実行環境の `PATH` に `dotnet` と、採用する判断バックエンド（`grok` CLI または接続 PC 上の `openclaw`）が配置されていること。
- 利用側リポジトリに `bots/catalog.json` が存在するか、実行時に `--catalog <catalog.json>` を明示すること（[Runtime 仕様](../docs/runtime.md) 参照）。
- `REMOTE` は利用側リポジトリ（記憶・運用記録・カタログを保持する Git リポジトリ）の認証済みリモート URL とし、`DATA` は Bot 再起動後も維持される Git 管理外ディレクトリに配置する。

## 起動と結果返却

1. 本人原文または Routine 起動情報を変更せず UTF-8 でファイル（`INPUT`）へ保存し、元メッセージまたは Routine 起動回を一意に特定する `EVENT` を決める（再開時も同じ `EVENT`・`INPUT`・`DATA` を維持する）。

   ```text
   dotnet run --file scripts/Run-BotRuntime.cs -- start --catalog CATALOG --bot BOT --remote REMOTE --data-root DATA --event EVENT --trigger chatまたはroutine --text-file INPUT
   ```

2. 標準出力の JSON を確認する。
   - `status == "finished"`: 終了。`outcome` は `quiet`（見送り）、`uncertain`（材料不足による保留）、`updated`（記憶更新）を区別する。
   - `status == "waiting"`: 既に引き渡した `operation_id` の結果待ち。新規操作を重複実行しない。
   - `status == "execute"`: 返された `operation_id` ごとに `operation.capability_id` と `arguments` に従って許可された操作を一度だけ実行する。

3. 操作結果（`operation_id`、`status`、取得内容または失敗理由）を JSON（`RESULT`）に保存して返却する。`status` は実態に従い `succeeded` / `failed` / `unavailable` / `unknown`（または返信送信結果が取得できない環境の先行記録として `prepared`）を使う。

   ```text
   dotnet run --file scripts/Run-BotRuntime.cs -- result --catalog CATALOG --bot BOT --remote REMOTE --data-root DATA --event EVENT --result-file RESULT
   ```

   - `native-reply` で送信確認が取れない環境では、先に `status: "prepared"` を `result` で記録・公開し、公開成功後の同じ呼出しで本文を一度だけ本人へ返す（Routine 子からは親会話へ引き渡す）。実送達を確認できた場合のみ `delivery_reference` 付きの `succeeded` を返す。
   - `unavailable` や `failed` を検索済み候補ゼロと混同しない。再判断（step > 1）はバックエンド LLM が既存結果を再利用し、別手段や条件修正で結論を出せるかを検討する。

4. Git 公開の失敗時は同じ `EVENT` と `DATA` で `publish` を実行して回復する。送達済み・送達不明の本文は再送しない。

   ```text
   dotnet run --file scripts/Run-BotRuntime.cs -- publish --catalog CATALOG --bot BOT --remote REMOTE --data-root DATA --event EVENT
   ```

## オプション機能

- **受領確認 (`--reply-to`)**: 後日のチャットで過去の `prepared` 返信に対する本人の受領が明確になった場合、元の `operation_id` を `--reply-to <OPERATION_ID>` として `start` に渡す。番号だけの反応から推測しない。
- **バックエンド選択 (`--backend openclaw`)**: OpenClaw Gateway を使う場合は `start` に `--backend openclaw`（および任意で `--openclaw-agent <id>`、検証時の時間上限制御に `--timeout-seconds N`）を指定する。Bot 別設定は `DATA/openclaw-models.json`（`{"<bot-id>":"<model-id>"}` または `{"default_agent":"...", "bots":{"<bot-id>":{"agent":"...","model":"..."}}}`）で指定できる。Direct Grok CLI の評価予算制限には `--max-turns N` を使う。
- **イベント単位の継続セッションと判断確定**: OpenClaw Gateway / Grok CLI は対象受付専用のローカル Git worktree（`DATA/events/<eventId>/agent/workspace`）上で `role.md` や記憶を直接参照・更新し、1イベントにつき同一セッション（`gateway_session_key` / `grok_session_id`）を保ったまま Runtime CLI（`record-effect` / `request-operations` / `complete`）で各ターンを確定する。途中で中断された未確定の `judging` 状態は `interrupted_judgment` として報告される（`turn_committed` 済みの場合は `start` で公開から再開できる）。

## 接続 PC 直接協働経路 (`bot` / `agent` + Agent Facade CLI)

常駐監視・OpenClaw Gateway に依存せず接続 PC 上で都度起動する場合は、`Run-BotRuntime bot start|status|claim|result` と `Run-BotRuntime agent record-effect|request-operations|complete` を使用する。Dot 側指示は [dot-direct-apply-in-chat.md](dot-direct-apply-in-chat.md) と [Render-DotDirectApply.ps1](../scripts/Render-DotDirectApply.ps1) にパラメータ JSON を与えて生成する。

## Business 版 Dot ファイル交換経路 (`dot-exchange`)

接続 PC 上のサンドボックスから GitHub への直接通信を前提にしない場合は、独立ホスト側で `dot-exchange`（`--mode watch`）を常駐させ、Dot 側指示は [dot-apply-in-chat.md](dot-apply-in-chat.md) と [Render-DotApply.ps1](../scripts/Render-DotApply.ps1) にパラメータ JSON を与えて生成する。
