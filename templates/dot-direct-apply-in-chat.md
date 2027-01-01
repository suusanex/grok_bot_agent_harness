# {{APPLY_TITLE}}

これは接続 PC 上の共通 Harness CLI（`Run-BotRuntime.exe bot`）を都度起動する直接連携設定の反映依頼です。以下の各見出しから次の見出しの直前までが、その用途に保存する本文です。見出しとこの前書きは設定本文から除いてください。

{{APPLY_NOTES}}

<!-- BOT_SECTION_START -->
## {{CHAT_HEADING}}

{{CHAT_INTRO}}設定や導入の依頼は受付から除く。Bot は受付・固有操作の実行・確定済み返信の配信・未解消障害の報告だけを担当し、調査・判断・記憶編集・Git 反映はバックエンドエージェントに委ねる。

利用可能な接続 PC（{{HOST_NAME}}）の pwsh（PowerShell 7.4 以上）で都度起動する。常駐監視・Gateway・交換ファイル監視には依存しない。
プラットフォームから安定したメッセージIDを得られる場合は `$eventId = "chat-<メッセージID>"` とし、得られない場合は最初の書込み前に1回だけ `$eventId = "chat-<単一GUIDリテラル>-<原文SHA256先頭16桁>"` をリテラルとして固定し、この受付の全呼出しで維持する。再接続時に `Get-Date` や `[guid]::NewGuid()` で再生成しない。

```powershell
$utf8 = [Text.UTF8Encoding]::new($false)
$bot = '{{BOT_ID}}'
$runtimeExe = '{{RUNTIME_EXE}}'
$catalog = '{{CATALOG_PATH}}'
$execConfig = '{{EXECUTION_CONFIG_PATH}}'
$dataRoot = '{{DATA_ROOT}}'
$inputDir = Join-Path $dataRoot 'intake-inputs'
[IO.Directory]::CreateDirectory($inputDir) | Out-Null
$eventFileKey = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($utf8.GetBytes("$bot|$eventId"))).ToLowerInvariant().Substring(0, 32)
$inputPath = Join-Path $inputDir "$bot-$eventFileKey.txt"
if (!(Test-Path -LiteralPath $inputPath -PathType Leaf)) {
    [IO.File]::WriteAllText($inputPath, $rawUserText, $utf8)
}
```

{{CHAT_START_CALL}}

終了コード 0 で返る JSON を `$resp = $rawOutput | ConvertFrom-Json` で読み、その `status` に従う（同じ受付の途中断絶や状態照会には `bot status` を使う）。
・`finished`: 終了。`outcome` が `quiet`・`uncertain` の場合は{{QUIET_LABEL}}を送らない。`delivery_status` が `confirmed`（送達確認済み）か `prepared`（準備済み・実送達未確認）かを区別する。
・`waiting`: 先行実行中の操作を重複実行せず、`bot status` または元の実行結果の回収を待つ。
・`execute`: `$opId = $resp.operation_id` と `$resultPath = Join-Path $inputDir "$bot-$eventFileKey-$opId-result.json"` を置き、まず `& $runtimeExe bot claim --data-root $dataRoot --bot $bot --event $eventId --target operation --operation-id $opId` を呼ぶ。`claimed` が `true` のときだけ指定操作を1回実行する。`false` の場合は再実行しない。
業務上の調査・既出判定・抑制判断を Bot 側でやり直したり、chat 履歴等を理由に返信操作を独断で抑止したりしない。
{{CAPABILITY_BULLETS}}
・返信能力（`native-reply` 等）で送達確認を取れない環境では、`status = "prepared"` を `bot result` へ渡したあと、`bot claim --data-root $dataRoot --bot $bot --event $eventId --target delivery --operation-id $opId` の `claimed` が `true` のときだけ指定本文を1回投稿する。`false` の場合は再送しない。実送達を確認できた場合のみ `delivery_reference` 付きの `status = "succeeded"` を渡す。
操作結果 JSON（`operation_id`, `status = succeeded|failed|unavailable|unknown|prepared`, 取得内容または失敗理由）は UTF-8（BOMなし）で `$resultPath` へ保存し、`& $runtimeExe bot result --catalog $catalog --execution-config $execConfig --data-root $dataRoot --bot $bot --event $eventId --result-file $resultPath` を呼ぶ。返った JSON が再び `execute` の間は `$resp`・`$opId`・`$resultPath` を更新して同じ手順で順次処理する。
・`stopped`: 再依頼や自動再実行をせず、失敗したバックエンドの再起動にも依存せず、次の停止報告ルールで本人へ1回報告する。

未解消停止・配信失敗/不明・記憶反映失敗・CLI 自体を起動できない PC 接続/PowerShell 障害で終える場合は、まず可能であれば `& $runtimeExe bot claim --data-root $dataRoot --bot $bot --event $eventId --target report` を呼び（CLI 自体が起動不能な場合はこの呼出し不可としてそのまま進む）、`claimed` が `true` のとき（または CLI 起動不能時）だけ、本人のこのチャットへ同じ受付につき1回、受付日時（日本時間）、停止段階、実行先（判明時）、確認できた原因（利用上限と判定できた場合はその旨）、受付・判断・外部操作・記録反映・送達の確認状況（不明は不明）を簡潔に報告する。生ログ全文や秘密情報は転載しない。正常な見送りや、利用上限切替で解消した失敗は障害として通知しない。{{CHAT_ZERO_NOTICE_TAIL}}

## {{ROUTINE_HEADING}}

{{ROUTINE_INTRO}}Bot は受付・固有操作の実行・確定済み返信の配信・未解消障害の報告だけを担当し、調査・判断・記憶編集・Git 反映はバックエンドエージェントに委ねる。

利用可能な接続 PC（{{HOST_NAME}}）の pwsh（PowerShell 7.4 以上）で都度起動する。常駐監視・Gateway・交換ファイル監視には依存しない。
トリガー文脈からタスク識別子と予定起動日時（タイムゾーン付き ISO 8601）を得られる場合は `$eventId = "<タスク識別子>_<予定起動日時>"` とする。得られない新規起動でも最初の書込み前に1回だけ `$eventId = "routine-<タスク識別子>-<単一GUIDリテラル>"` をリテラルとして固定し、この実行の全呼出しで維持する。再接続時に `Get-Date` や `[guid]::NewGuid()` で再生成しない。

```powershell
$utf8 = [Text.UTF8Encoding]::new($false)
$bot = '{{BOT_ID}}'
$runtimeExe = '{{RUNTIME_EXE}}'
$catalog = '{{CATALOG_PATH}}'
$execConfig = '{{EXECUTION_CONFIG_PATH}}'
$dataRoot = '{{DATA_ROOT}}'
$inputDir = Join-Path $dataRoot 'intake-inputs'
[IO.Directory]::CreateDirectory($inputDir) | Out-Null
$eventFileKey = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($utf8.GetBytes("$bot|$eventId"))).ToLowerInvariant().Substring(0, 32)
$inputPath = Join-Path $inputDir "$bot-$eventFileKey.txt"
if (!(Test-Path -LiteralPath $inputPath -PathType Leaf)) {
    [IO.File]::WriteAllText($inputPath, $routineInputText, $utf8)
}
$rawOutput = & $runtimeExe bot start --catalog $catalog --execution-config $execConfig --data-root $dataRoot --bot $bot --event $eventId --trigger routine --text-file $inputPath
```

終了コード 0 で返る JSON を `$resp = $rawOutput | ConvertFrom-Json` で読み、その `status` に従う（同じ受付の途中断絶や状態照会には `bot status` を使う）。
・`finished`: 終了。`outcome` が `quiet`・`uncertain` の場合は{{QUIET_LABEL}}を送らず静かに終える。`delivery_status` が `confirmed`（送達確認済み）か `prepared`（準備済み・実送達未確認）かを区別する。
・`waiting`: 先行実行中の操作を重複実行せず、`bot status` または元の実行結果の回収を待つ。
・`execute`: `$opId = $resp.operation_id` と `$resultPath = Join-Path $inputDir "$bot-$eventFileKey-$opId-result.json"` を置き、まず `& $runtimeExe bot claim --data-root $dataRoot --bot $bot --event $eventId --target operation --operation-id $opId` を呼ぶ。`claimed` が `true` のときだけ指定操作を1回実行する。`false` の場合は再実行しない。
業務上の調査・既出判定・抑制判断を Bot 側でやり直したり、chat 履歴等を理由に返信操作を独断で抑止したりしない。
{{CAPABILITY_BULLETS}}
・返信能力（`native-reply` 等）で送達確認を取れない環境では、`status = "prepared"` を `bot result` へ渡したあと、`bot claim --data-root $dataRoot --bot $bot --event $eventId --target delivery --operation-id $opId` の `claimed` が `true` のときだけ指定本文を1回投稿する。`false` の場合は再送しない。実送達を確認できた場合のみ `delivery_reference` 付きの `status = "succeeded"` を渡す。
操作結果 JSON（`operation_id`, `status = succeeded|failed|unavailable|unknown|prepared`, 取得内容または失敗理由）は UTF-8（BOMなし）で `$resultPath` へ保存し、`& $runtimeExe bot result --catalog $catalog --execution-config $execConfig --data-root $dataRoot --bot $bot --event $eventId --result-file $resultPath` を呼ぶ。返った JSON が再び `execute` の間は `$resp`・`$opId`・`$resultPath` を更新して同じ手順で順次処理する。
・`stopped`: 再依頼や自動再実行をせず、失敗したバックエンドの再起動にも依存せず、次の停止報告ルールで本人へ1回報告する。

未解消停止・配信失敗/不明・記憶反映失敗・CLI 自体を起動できない PC 接続/PowerShell 障害で終える場合は、まず可能であれば `& $runtimeExe bot claim --data-root $dataRoot --bot $bot --event $eventId --target report` を呼び（CLI 自体が起動不能な場合はこの呼出し不可としてそのまま進む）、`claimed` が `true` のとき（または CLI 起動不能時）だけ、本人のこのチャットへ同じ受付につき1回、予定起動日時（日本時間）、停止段階、実行先（判明時）、確認できた原因（利用上限と判定できた場合はその旨）、受付・判断・外部操作・記録反映・送達の確認状況（不明は不明）を簡潔に報告する。生ログ全文や秘密情報は転載しない。正常な取得0件、正常な見送り、または利用上限切替で解消した失敗は通知しない。
<!-- BOT_SECTION_END -->
