# 共通 Runtime 仕様

`scripts/Run-BotRuntime.cs`（`harness/scripts/Run-BotRuntime.cs`）は、起動元 Bot の種類や業務内容から独立して、受付保全・外部カタログによる権限制御・判断起動・記憶差分検査・Git 公開・障害回復を担当します。契約版は `issue23-runtime-1` です。

## 外部カタログ (`bots/catalog.json`)

共通 Runtime はコード内に固有の Bot 名やファイルパスを持たず、`BotCatalog.Resolve(flags)` により次の順序でカタログを解決します。

1. `--catalog <file>` が指定された場合はそのファイルを読む。
2. 省略時はカレントディレクトリの `./bots/catalog.json` を読む。
3. いずれも存在しない場合は `usage` エラーで終了する（既定 Bot への暗黙フォールバックは行わない）。

### スキーマ

利用可能な能力は共通 Runtime 固定の組み込み 6 能力（`notion-fetch`、`x-fetch`、`notion-question`、`notion-append`、`hatena-save`、`native-reply`）のみです。カタログのトップレベルに独自の `capabilities` 配列を定義することはできません。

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
- `resources[].merge_chat_updates`（任意、既定 `false`）: `true` の資源はチャット起因の `step == 1` `updated` 公開時に `Outreach` の競合耐性マージ（`MemoryMerge`）対象になります。
- `bots[].allow_dot_exchange`（任意、既定 `false`）: `true` の Bot だけを `dot-exchange` 入口が受理します。
- `bots[].capability_descriptions`（任意）: 指定した能力の `PromptDescription` を Bot 固有文言へ上書きできます（キーは `bots[].capabilities` の部分集合に限定）。
- `bots[].peer_bots`（任意）: `outreach == true` の通知・受領確認時に、共有する配信履歴（`bots/<peer>/history.md`、`outreach-attempts.jsonl`）の前提ハッシュ照合対象に加えます。

## 判断入力と任意のGit参照

カタログの参照資料は初期情報です。Gateway では任意の応答 `{"git_read":{"path":".","offset":0}}` で判断時のコミットを探索できます。ルートは `.`、下位のディレクトリやファイルはリポジトリ相対パス。返却は一覧または本文で、offset は UTF-16 位置（省略時0）、next は続きの位置。再読可。取得不能や位置不正は同じセッションに理由を返します。1判断256要求、個別メッセージ4 MiBの上限、本文の公開前提ハッシュ検証は維持します。一覧は通常は探索用です。一覧自体の内容や網羅性が公開の前提なら `git_read` 内に `"require_listing":true` を指定できます。直下の名前・種別を公開時に照合し、変化した場合は `premise_changed` で止めます。通常の再読では解除されません。別の手段にこの契約は適用しません。

Grok CLI のツール・権限・計画機能などは実行環境の設定に従います。実行前にその環境でタスクに必要な権限と非対話実行が成立することを確認してください。Runtime は権限の上書きをしません。

## 実行入口と状態遷移

### 1. Outreach 経路（`start` / `result` / `publish`）

1 イベントキーごとに決定的なイベント ID（`event-<sha256>`）を割り当て、`DATA/events/<eventId>/` で排他ロック・段階管理・Git 公開を行います。

- **`start`**: `phase` に応じて新規受付または中断再開（`preparing` → 再試行、`ready` → 次工程、`--recover-gateway true` → `judging` 回収、`--reuse-decision true` → `decision_invalid` 再検査）を実行し、`execute` または `finished` を返します。
- **`result`**: `waiting` 中の `operation_id` に対して実結果 JSON を保存・公開し、`native-reply` 以外なら Round 2 以降の再判断（`Think()`）へ進みます。
- **`publish`**: `publishing` で Git push に失敗した公開差分を再実行・単一再ベースラインします。

#### 判断の受け渡し

Grok と Gateway の最終判断は1行1項目で受け取り、C# が正式な `decision-N.json` を組み立てます。例の本文にある引用符や改行はエスケープ不要です。

```text
outcome: notify
reason: 前回からの変更を確認
memory_updates: {"resource_id":"progress","before":"残り2件","after":"残り1件","sources":["intake"]}
body:
「作業A」が完了しました。
残り1件です。
END_BODY
```

差分は1件1行で必要な数だけ指定します。`confirmation` は任意のJSONオブジェクトです。`notify` の本文は最後に置きます。`operation` では本文欄を使わず、`capability_id` と `arguments`（JSONオブジェクト）を各1行で指定します。`quiet`、`uncertain`、`updated` では操作を指定しません。

`DATA/events/<eventId>/agent/round-N/decision.json` は拡張子を維持した原文です。従来のJSONも読み、外側の `}` だけが欠けた場合は項目順を問わず補って検査します。本文の途中欠落、項目の重複、権限や差分の検査失敗は `decision_invalid` として残ります。候補なしや送達済みとは扱いません。

#### 外部への書込みと再判断

直接使う接続や手順の事前申告は不要です。エージェント自身が書き込んだ場合は、実行後に効果・対象・確認状態・根拠を報告します。最終判断では本文より前に1件1行で指定します（従来のJSONでは `external_effects` 配列）。

```text
external_effect: {"kind":"notion-append","arguments":{"body":"記録例"},"status":"succeeded","evidence":"保存先で該当行を確認"}
```

最終判断まで作業が続く場合は実行直後に報告できます。Gateway は `{"external_effect":報告オブジェクト}` だけを応答し、ホストが同じセッションを続ける前に `agent/round-N/effects.jsonl` に保存します。直接起動では同じファイルへ報告オブジェクトを1行ずつ追記します。これは操作依頼ではありません。秘密を含めず、`succeeded`（成功確認）、`unknown`（成否不明）、`failed`（失敗確認）、`unavailable`（実行不能）を区別します。

判断を受理すると、受付の `state.json` の `effects` に自己申告（agent）と代行結果（runtime）を区別して保持し、以降の判断に渡します。自己申告欄自体は公開する判断JSONから除きます。自己申告は独立した確認ではありません。代行と同じ効果には同じ種類と引数を使い、それ以外の種類も申告できます。

同一受付で `succeeded` または `unknown` の書込みを再度代行しません。追記は固定先への本文、質問は対象と質問文（改行を統一し前後の空白を除く）、記事保存は絶対URLで比較します。同義の別文や別URL、別受付は検出しないため、保存先でも重複を確認します。重複時は操作IDを発行せず、`result-N.json` に `not_dispatched` / `duplicate_effect` と元の状態を残し、元の操作IDまたは申告段階を示して判断を続けます。読取りや別対象の保存は妨げません。同じ重複が3回連続したら `duplicate_limit` で自動処理を止めます。

中断時は同じ受付の報告ファイル・判断原文・代行結果・保存先を照合します。最終判断の回収・再検査でも同じ段階の報告を使います。途中報告だけでは判断完了になりません。書込みから報告までの中断はホストから観測できず、記録がなくても未実行とは限りません。成否を確認できない場合は不明のまま止め、再送や別受付への入れ直しはしません。旧版にはこの記録がないため進行中の交換を終えてから更新します。

低レベルHostの再判断では、`results.md` に操作ID・種類（`capability_id`）・要求引数・状態・結果本文をまとめます。本文が空でも、どの要求が失敗したかをたどれます。

### 2. Dot 独立ホスト経路（`dot-exchange`）

Business 版 Dot 等から接続 PC サンドボックス経由で共有ディレクトリ（`DATA/dot-exchange/<sha256(bot|event)>/`）に置かれた `request.json` と `result-<opId>.json` を `--mode once` または `--mode watch`（`FileSystemWatcher` イベント駆動、`Error` 時自動再構築、保険の `--fallback-seconds`）で処理し、内部で `Outreach` へ委譲します。

- 排他マーカー: Dot 側は実行前に `started-<opId>.json` を `CreateNew` で排他確保し、完了時に `result-<opId>.json` を原子保存します。ホスト側は `started-<opId>.json` がない `result-<opId>.json` を `missing_started_marker` として拒否します。
- 重複通知防止: `native-reply` の `prepared` 公開後に投稿する場合も `delivered-<opId>.json` の `CreateNew` 排他で一度だけ投稿します。

#### 保存した判断からの再開

通常の監視はエラー応答を再実行しません。管理者が対象を確認し、監視を停止した上で同じホスト引数の `--mode watch` を `--mode once --recover-request <交換ディレクトリ名の小文字64桁>` に置き換えて実行します。他の依頼は走査しません。

対象は `response.json` が error で、同じ受付・段階が `decision_invalid` にあるものだけです。原文、版、読取ハッシュを維持してください。当該操作の開始・結果・配送マーカーがある場合は再開しません。元のエラーを `response-invalid-N.json` に残し、モデルを起動せず同じ公開条件で検査します。前提が変わっていれば公開を止めます。原文やマーカーを削除して再投入しないでください。

監視を再開し、元の会話で同じ交換先の `response.json` から続けます。既に終了した会話にホストが自動投稿することはありません。`execute` は操作待ちです。Dot に新規受付を作らせず、元の交換先の応答読取り以降の手順（開始マーカー、実結果、終了確認、投稿の排他）だけを依頼します。`finished` は再送せず、エラーなら失敗段階を確認します。

### 3. 低レベル Host 経路

個別検証・段階制御用に `accept` / `read-view` / `submit-decision` / `return-result` / `resume` / `recover-publication` / `record-delivery` / `judge` サブコマンドを提供します。外部書込み能力（`CapabilityEffect.Write`）は低レベル `RuntimeHost` では `capability_uninspected` で停止し、検査を伴う `Outreach` 経路のみで引き渡されます。

読取代行が失敗・利用不可・不明なら、未実行の旧計画を失効させ、結果を含む同じ受付の `decision_required` に戻します。新しい判断で補完でき、旧計画の後続書込みや返信は引き渡しません。

## 事前ビルドと常駐ランチャー

ホスト常駐等で起動時間を短縮する場合は `Run-BotRuntime.cs` を事前発行し、[scripts/Invoke-DotRuntime.ps1](../scripts/Invoke-DotRuntime.ps1) または直接バイナリから実行します。

```powershell
dotnet publish scripts/Run-BotRuntime.cs -p:PublishAot=false --no-self-contained -o scripts/bin/dot-runtime
```
