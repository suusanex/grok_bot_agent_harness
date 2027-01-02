# 共通 Runtime 仕様

`scripts/Run-BotRuntime.cs`（`harness/scripts/Run-BotRuntime.cs`）は、起動元 Bot の種類や業務内容から独立して、受付保全・外部カタログによる権限制御・判断起動・記憶差分検査・Git 公開・障害回復を担当します。契約版は `issue23-runtime-1` です。

## 外部カタログ (`bots/catalog.json`)

共通 Runtime はコード内に固有の Bot 名やファイルパスを持たず、`BotCatalog.Resolve(flags)` により次の順序でカタログを解決します。

1. `--catalog <file>` が指定された場合はそのファイルを読む。
2. 省略時はカレントディレクトリの `./bots/catalog.json` を読む。
3. いずれも存在しない場合は `usage` エラーで終了する（既定 Bot への暗黙フォールバックは行わない）。

### スキーマ

利用可能な能力は、カタログのトップレベル `capabilities` 配列で宣言できます（省略時は後方互換のため組み込み 5 能力を既定として使います）。各要素は `capability_id`・`effect`（`read` / `write` / `reply`）・`description` を必須とし、任意で `required_arguments`・`allowed_arguments`・`enum_arguments`・`conditional_required_arguments`・`allowed_triggers` を指定できます。既存経路の重複抑止用に `dedup_arguments` も受理しますが、直接協働経路では使用しません。

```json
{
  "resources": [
    {
      "resource_id": "shared-profile",
      "path": "shared/profile.md",
      "writers": ["sample-x-advisor"],
      "merge_chat_updates": true
    }
  ],
  "bots": [
    {
      "bot_id": "sample-x-advisor",
      "outreach": true,
      "allow_dot_exchange": false,
      "resources": ["shared-profile", "sample-x-state"],
      "capabilities": ["x-fetch", "native-reply"],
      "capability_descriptions": {
        "x-fetch": "必要に応じてBot固有の補足を上書きする（任意）"
      },
      "peer_bots": [],
      "reference_files": ["bots/sample-x-advisor/introduction.md"],
      "reference_directories": [
        { "path": "shared/evidence", "extensions": [".md"] }
      ]
    }
  ]
}
```

- `resources[].path`、`reference_files[]`、`reference_directories[].path`: リポジトリルート基準の安全な相対 POSIX パスのみ許可（`..`・絶対パス・`\`・`:` は拒否）。
- `resources[].merge_chat_updates`（任意、既定 `false`）: `true` の資源は、`Outreach` 全ステップ・全 `outcome`（`updated`・`operation`・`notify` 等）において、`WorkspaceMemoryDiff` による非重複行ハンク単位の並行マージ対象になります。
- `bots[].allow_dot_exchange`（任意、既定 `false`）: `true` の Bot だけを `dot-exchange` 入口が受理します。
- `bots[].capability_descriptions`（任意）: 指定した能力の `PromptDescription` を Bot 固有文言へ上書きできます（キーは `bots[].capabilities` の部分集合に限定）。
- `bots[].peer_bots`（任意）: `outreach == true` の通知・受領確認時に、共有する配信履歴（`bots/<peer>/history.md`、`outreach-attempts.jsonl`）の前提ハッシュ照合対象に加えます。

## バックエンド作業領域と継続セッション

`Outreach` は各受付の作業用に、最新公開リビジョンをチェックアウトしたローカル Git worktree（`DATA/events/<eventId>/agent/workspace`）を用意します。OpenClaw Gateway も Grok CLI も、このワークスペースをカレントディレクトリとして通常のファイル読取・編集ツールや探索手段を直接使って調査・記憶更新を行います（旧版の本文スナップショットや `git_read` ポーリングループは使われません）。

- **イベント単位の継続セッション**: `start` 時に OpenClaw には固定の `gateway_session_key`（`agent:<agentId>:bot-runtime:<eventId>`）、Grok CLI には固定の `grok_session_id`（決定的 UUIDv4）を割り当て、`result` 後の継続ターンも同じセッションのまま再開します。
- **`openclaw-models.json` の形式**: 従来の `{"<bot-id>":"<model-id>"}` に加え、`{"default_agent":"<agent-id>","bots":{"<bot-id>":{"agent":"<agent-id>","model":"<model-id>"}}}` を解釈します。`--openclaw-agent` ＞ `BOT_OPENCLAW_AGENT` ＞ `openclaw-models.json` の `agent` ＞ `default_agent` ＞ `daily-chat` の順で解決します。
- **正本・編集境界・作業領域の分離**: この Git worktree（`DATA/events/<eventId>/agent/workspace`）が Bot の正式な役割（`role.md`）と永続的な業務記憶の正本です（OpenClaw 既定の個人ワークスペース `SOUL.md` / `MEMORY.md` 等を Bot の業務記憶・役割として代用しません）。一方、調査・情報収集・補助参照のための外部ツール、Skill、ローカル CLI、worktree 外の資料参照や作業用スクリプトの利用は制限せず、OpenClaw / 実行環境の権限に委ねます。Runtime が Git へ公開する変更は `workspace` 内のカタログで当該 Bot に書き込み権限（`writers`）が付与された資源への編集だけであり、`role.md`・他資源の変更や `workspace/` 内の一時ファイル・未追跡/無視ファイル残置は `request-operations` / `complete` 実行時に `git diff --name-status --no-renames -z <turn_revision>` と `git status --porcelain -z -uall --ignored` 検査で `memory_forbidden` を返してターン確定を拒否します（エージェントが `workspace` 内でローカル `git commit` した場合も `turn_revision` 基準で公開変更・禁止変更を検出します。正味変更・禁止変更ともになければ空コミット等で完了を妨げません）。Runtime CLI 用の入力や作業用一時ファイルは `DATA/events/<eventId>/scratch` に置きます。

Grok CLI / OpenClaw のツール・権限・計画機能などは実行環境の設定に従います。実行前にその環境でタスクに必要な権限と非対話実行が成立することを確認してください。Runtime は権限の上書きをしません。

## 実行入口と状態遷移

### 0. 直接協働経路（`bot` / `agent` + Agent Facade CLI）

常駐監視・HTTP サーバー・OpenClaw Gateway に依存せず、Bot が利用可能な接続 PC 上で都度起動する経路です。既存の `Outreach`・`dot-exchange`・`Host` はそのまま維持されます。

- **3層分離・1役割=1独立Pluginの適用生成（`Render-DotDirectApply.ps1`）**: 恒久指示と Scheduled タスクへの手順全文の重複貼付を避けるため、①役割ごとの独立した単一正本手順（既定は `-PluginOutDir <dir>` / `-PluginZipDir <dir>` で `<role_id>/`・`<role_id>.zip` として出力する独立 Plugin `.codex-plugin/plugin.json` + `assets/` + `skills/<role_id>/SKILL.md`。Scheduled からカスタム Plugin Skill が参照できないと実機確認された場合のみ `-ProcedureDelivery pc-file` で `<ProcedureRootPath>/<role_id>/SKILL.md` を参照）、②薄い恒久指示振り分け、③スケジュールと対象条件のみの薄い Scheduled トリガー、および必須／不要構成要素の対応表を生成します。`mode` は `direct-runtime`（既定、`templates/dot-direct-skill.md` から生成）と `skill-file`（既存 `SKILL.md` を同梱）を扱い、`-RoleIds` で選択した役割だけ出力しても他役割のディレクトリ・ZIP には触れません。

- **Bot 向け呼び口（`Run-BotRuntime bot`）**:
  - `bot start`: `--execution-config` と `--catalog` から対象 Bot の `primary` / `secondary` 設定を解決し、受付ID（`event-<sha256>`）の作業領域を準備して Agent Facade CLI を同期起動します。同じ受付では保存済み状態を使い、保留中の操作は `waiting`（操作IDと要求）を返し、新規実行として再払い出ししません。`judging` / `turn_committed` の再受付は保存済み状態の照会にとどまり、実行終了を推定して停止や再起動をしません。同期実行の待機が取り消された場合は終了未確認として停止し、外部操作も不明と報告します。
  - `bot status`: 再起動や状態変更を行わず、保存済み状態を返します。受付・セッション・操作IDは記録と結果の対応付けに使い、実行権として使いません。
  - `bot result`: 対応する `operation_id` の実結果を保存します。受理済みの同一結果の再提出には保存済み状態を返し、受理済み結果との矛盾は `result_conflict` とします（`prepared` から実送達の確認・失敗・不明への更新を除く）。この確認は結果の取り違えを防ぐためで、外部操作を一度きりに制限するものではありません。`Reply` 能力の結果では、`succeeded`（`delivery_reference` 必須）は `deliveries/<botId>.jsonl` に `confirmed`、`prepared` は未確認（`prepared`）として記録して再推論せず終了し、`failed` / `unavailable` / `unknown` は通知済み台帳へ書かず再送もせず `stopped`（`stage: "delivery"`）として返します。非 `Reply` のバッチ残りがある間は LLM を再起動せず次の `execute` を返し、消化後に現在の `selected_target`・`session_id`・`workspace` で継続します。
- **Agent 向け呼び口（`Run-BotRuntime agent`）**:
  - `agent record-effect`: 直接外部書込みの実結果を、Bot 代行結果と同じ `effects` 台帳へ記録します。引数の一致や同一バッチ内の重複を理由に実際の操作・結果を拒否しません。
  - `agent request-operations`: 宣言的能力・トリガー・引数・`Reply` 単独制約を検査し、`--record-status`（`synced` / `failed` / `not_applicable`）とともに確定します。Git の `push` 成功は操作引渡しの前提にしません。
  - `agent complete`: `quiet`（通常の見送り）/ `uncertain`（通常の材料不足）/ `updated`（正常な更新）/ `blocked`（続行不能で本人の確認が必要）と理由・`--record-status` で確定します。通常の返信は返信能力（例: `native-reply`）を単独で依頼します。停止報告は `--outcome blocked --reason "<停止理由と本人に確認してほしい点>"` を使い、返信操作は別途依頼しません。Runtime は既存の `stopped`（`stop.reason_code: agent_blocked`）を返し、起動元が `stop.cause` をもとに本人へ報告します。外部操作の確認状況は保守的に不明として返し、記録反映失敗が併存する場合は確認状況と保留記録にも残します。
- **実行先切替と確定優先・停止報告**:
  - Facade CLI の呼出し後に、最優先で `turn_committed` を確認します。確定済みであれば CLI 異常終了・タイムアウトでも確定判断を採用します。
  - 判断未確定で、優先先の実行終了を確認でき、Facade 応答が `status == "failed"` かつ `failure.kind == "usage_limit"`、かつ代替先が設定されている場合に限り、同じ受付で一度だけ代替先へ切り替えます。初回・固有操作後の継続を問いません。作業の着手状況・既存の外部効果・作業領域の変更は条件にしません。一般的な 429、認証・通信エラー、タイムアウト、終了不明、型付き利用上限を返さない Facade 応答では切り替えません。
  - 代替先は同じ `workspace` で新しいエージェントセッションを開始します。前任の CLI セッションIDを渡さず、元の依頼・役割・利用可能な操作・既存の要求や実結果・活動記録を参照させます。ファイル、Git、記録、および必要なら外部の反映状況を確認し、済んだ仕事を繰り返さず残りを進めます。成否不明を未実行扱いせず、重大な不利益があり得る状態を解消できなければ `blocked` で停止報告を返します。以後は代替先の同じセッションで継続します。セッションIDを確認できなければ新規起動せず停止し、次の独立した受付は優先先から始めます。
  - 代替先なし・代替先の失敗・その他未解消の異常では、Bot が原因と確認済み／不明の状況を本人へ報告します。切替で解消した失敗は報告しません。通常・定期とも操作・配信・停止報告に実行権取得手順はありません。記録失敗を理由に業務や外部操作を最初から自動再実行しません。
  - 最終完了時点（`complete` または最終 `Reply` 受領時）で `record_sync == "failed"` が未解消の場合は、確定済み判断・送達状態を保持しつつ `pending-records/<botId>.jsonl` へ記録し、`stopped`（`stage: "record_sync"`, `reason_code: "record_sync_failed"`）として返します（正常な見送り `quiet` に見せません）。
  - すべての応答に `execution`（`configured`, `selected`, `session_id`, `attempts`, `fallback`）を含め、`stopped` 応答には `stop`（`stage`, `reason_code`, `is_usage_limit`, `fallback_decision`, `selected_target`, 秘密除去済み短文 `cause`, `confirmation_status`）を含めます。
- **状態更新と Git の分担**: `bot` CLI と、起動されたエージェントが呼ぶ別プロセスの `agent` CLI が同じ受付状態を更新します。短い `state.lock` は、読み取り・変更・保存の間に操作結果・効果記録・確定済み判断を別の書き手が上書きしないために使い、Facade の実行全体や外部操作は囲みません。直接経路は `driver.lock` / `repo-worktree.lock` を使いません。`repository_path` 指定時は初回のみ `git worktree add --detach` で受付別の作業領域を作成します。Harness は作業領域の準備時に `origin` があれば対象ブランチを取得しますが、記録の最新化・競合解決・commit・push と反映確認はエージェントが担当します。

### 1. Outreach 経路（`start` / `result` / `publish` とターン確定 CLI）

1 イベントキーごとに決定的なイベント ID（`event-<sha256>`）を割り当て、`DATA/events/<eventId>/` で外側の `driver.lock` と短い `state.lock` を用いて排他制御・段階管理・Git 公開を行います。

- **`start`**: `phase` に応じて新規受付または中断再開（`turn_committed` → 公開完了、`preparing` → 再試行、`publishing` → 再公開、`ready` → 次工程）を実行し、`execute` または `finished` を返します。未確定のまま中断していた `judging` 状態に対してはセッション履歴をスクレイプせず、`interrupted_judgment` エラーとして返します。
- **`result`**: `waiting` 中の `operation_id` に対して実結果 JSON を保存します。完了した操作が `native-reply` の場合は、`status`（`succeeded` / `prepared` / `failed` / `unknown` / `unavailable`）を問わず即座にバッチ全体の未公開結果（および確認済みなら `history.md`）を Git 公開して `finished` で終了し、再判断を行いません。非返信操作で後続の `pending_operations` が残っていれば、Git 公開も LLM 再起動も行わず次の `execute` を即時払い出します。キューが空になったときのみ蓄積結果を1回の Git push で公開し、同一セッションの継続ターンへ進みます。
- **`publish`**: `publishing` で Git push に失敗した公開差分を再実行・単一再ベースラインします。

#### 判断確定コマンド（エージェントから呼び出す決定論的 CLI）

LLM はテキスト出力の代わりに、各ターンで渡された `--turn-token` を使って以下の C# CLI コマンドを呼び出し、`state.lock` 下で明示的に外部効果記録・ターン確定を行います。

- **`record-effect`**: エージェント自身が直接実行した外部書込み（確認済みなら `succeeded`、未確認なら `unknown`、`failed` / `unavailable`）を `state.json` の `effects` へ即座に追記します。同一効果の重複記録は `duplicate_effect` で拒否されます。
- **`request-operations`**: `--reason` と `--operations-file`（1件以上の `[{ "capability_id", "arguments" }]` 配列）を検査し、権限外変更や既存 `effects` との重複がなければ `pending_operations` と差分マージ情報を `turn_committed` 状態へ確定します。結果に依存しない複数の非返信操作（検索・取得・独立した記録）は 1 配列にまとめられますが、他の操作の結果によって実施要否や内容が変わる操作は実結果を受け取った次ターンで依頼します。特に `native-reply` は先行操作の成否を確認しないまま成功報告を確定できないよう **単独 1 件の配列でのみ指定可能**（他操作との同時バッチは `decision` エラー）としています。
- **`complete`**: さらなる代行なしで受付を完了するとき、`--outcome`（`quiet` / `uncertain` / `updated`）と `--reason`（任意で `--confirmation-file`）を指定して `turn_committed` 状態へ確定します。

エージェントプロセスが異常終了またはタイムアウトしても、終了前に `request-operations` / `complete` による `turn_committed` が成立していれば成果を破棄せずそのまま公開・継続します。確定前に終了コード非0またはタイムアウトした場合は `agent_failed`、確定せずに正常終了した場合は `decision_missing` として停止します。

#### 外部効果の重複抑止

直接実行の自己申告（`record-effect` -> `source: "agent"`）と Runtime 代行結果（`result` -> `source: "runtime"`）は同一の `state.json["effects"]` 台帳で管理します。書込み系操作（`notion-append`・`notion-question`・`hatena-save`・`native-reply` 等）について正規化キーが一致する `succeeded` または `unknown` 効果が既に記録されている場合、`record-effect` と `request-operations` の両入口で `duplicate_effect` エラーを返して重複実行を抑止します（同一バッチ内の重複も同様）。バッチ展開途中のキュー消化時にも重複が検出された場合は `not_dispatched` / `duplicate_effect` を記録してスキップします。

低レベルHostの再判断では、`results.md` に操作ID・種類（`capability_id`）・要求引数・状態・結果本文をまとめます。本文が空でも、どの要求が失敗したかをたどれます。

### 2. Dot 独立ホスト経路（`dot-exchange`）

Business 版 Dot 等から接続 PC サンドボックス経由で共有ディレクトリ（`DATA/dot-exchange/<sha256(bot|event)>/`）に置かれた `request.json` と `result-<opId>.json` を `--mode once` または `--mode watch`（`FileSystemWatcher` イベント駆動、`Error` 時自動再構築、保険の `--fallback-seconds`）で処理し、内部で `Outreach` へ委譲します。

- 排他マーカー: Dot 側は実行前に `started-<opId>.json` を `CreateNew` で排他確保し、完了時に `result-<opId>.json` を原子保存します。ホスト側は `started-<opId>.json` がない `result-<opId>.json` を `missing_started_marker` として拒否します。
- 重複通知防止: `native-reply` の `prepared` 公開後に投稿する場合も `delivered-<opId>.json` の `CreateNew` 排他で一度だけ投稿します。
- 中断・障害回復: `judging` で未確定のまま中断した場合は `interrupted_judgment` として停止し、自動再実行やチャット履歴スクレイプを行いません。`premise_changed` や `memory_forbidden`・`decision` 等の意味的停止・契約違反も `retryable: false` の終端 `error` として再スキャン対象から外します。一方、`publishing` / `turn_committed` / `ready` / `preparing` / `waiting` における一時的な Git / 公開障害（`publication_blocked` / `git`）は `retryable: true` とし、`--mode watch` では有界バックオフ再試行（`[2s, 5s, 15s, 30s, 60s]`）のあいだ `state: "processing"` のままタイマー再起床で保存済み `Outreach` 状態から再公開・継続し（`--fallback-seconds 0` でも有効。上限到達時は `watch_retries_exhausted: true` の `error` へ遷移）、`--mode once` 等でも `response.json` を手動削除せず再スキャンで自動回復できます。

### 3. 低レベル Host 経路

個別検証・段階制御用に `accept` / `read-view` / `submit-decision` / `return-result` / `resume` / `recover-publication` / `record-delivery` / `judge` サブコマンドを提供します。外部書込み能力（`CapabilityEffect.Write`）は低レベル `RuntimeHost` では `capability_uninspected` で停止し、検査を伴う `Outreach` 経路のみで引き渡されます。

読取代行が失敗・利用不可・不明なら、未実行の旧計画を失効させ、結果を含む同じ受付の `decision_required` に戻します。新しい判断で補完でき、旧計画の後続書込みや返信は引き渡しません。

## 事前ビルドと常駐ランチャー

ホスト常駐等で起動時間を短縮する場合は `Run-BotRuntime.cs` を事前発行し、[scripts/Invoke-DotRuntime.ps1](../scripts/Invoke-DotRuntime.ps1) または直接バイナリから実行します。

```powershell
dotnet publish scripts/Run-BotRuntime.cs -p:PublishAot=false --no-self-contained -o scripts/bin/dot-runtime
# .NET 未導入の接続 PC 向け自己完結発行
dotnet publish scripts/Run-BotRuntime.cs -c Release -r win-x64 --self-contained true -p:PublishAot=false -o scripts/bin/direct-runtime
```
