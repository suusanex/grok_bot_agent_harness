---
name: {{SKILL_NAME}}
description: {{SKILL_DESCRIPTION}}
---

# {{DISPLAY_NAME}}

このファイルは、この役割（`{{BOT_ID}}`）の実行手順の単一正本である。恒久指示および定期タスク（Scheduled）へこの本文や PowerShell コードを複製しない。設定や導入の依頼は業務受付から除く。

Bot は受付・登録済み固有操作の実行・確定済み返信の配信・未解消停止の報告だけを担当し、調査・判断・記憶編集・Git 反映はバックエンドエージェントに委ねる。実行権取得は行わない。

## 受付トリガー別の入力条件

- **通常チャット（`$trigger = 'chat'`）**: {{CHAT_INTRO}}
  - プラットフォームから安定したメッセージIDを得られる場合は `$eventId = "chat-<メッセージID>"` とし、得られない場合は最初の書込み前に1回だけ `$eventId = "chat-<単一GUIDリテラル>-<原文SHA256先頭16桁>"` をリテラルとして固定する。
  - `$inputText` には本人原文をそのまま入れる。
{{ROUTINE_TRIGGER_SECTION}}
- いずれのトリガーでも、この受付の全呼出しで `$eventId` を維持し、再接続時に `Get-Date` や `[guid]::NewGuid()` で再生成しない。

## 接続 PC での直接起動手順（単一入口）

利用可能な接続 PC（{{HOST_NAME}}）の pwsh（PowerShell 7.4 以上）で都度起動する。常駐監視・Gateway・交換ファイル監視には依存しない。

```powershell
# 呼び出し前に $trigger ('chat' または 'routine')、$eventId、$inputText（返信先操作IDがある通常チャットでは $replyToOperationId）を設定する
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
    [IO.File]::WriteAllText($inputPath, $inputText, $utf8)
}
$startArgs = @('bot','start','--catalog',$catalog,'--execution-config',$execConfig,'--data-root',$dataRoot,'--bot',$bot,'--event',$eventId,'--trigger',$trigger,'--text-file',$inputPath)
{{START_REPLY_TO_LINE}}
$rawOutput = & $runtimeExe @startArgs
```

## 応答 `status` の処理と逐次 `execute` ループ

終了コード 0 で返る JSON を `$resp = $rawOutput | ConvertFrom-Json` で読み、その `status` に従う（同じ受付の途中断絶や状態照会には `bot status` を使う）。

- **`finished`**: 終了。`outcome` が `quiet`・`uncertain` の場合は{{QUIET_LABEL}}を送らず静かに終える。`delivery_status` が `confirmed`（送達確認済み）か `prepared`（準備済み・実送達未確認）かを区別する。
- **`waiting`**: 手元の実結果を回収できる場合は `bot result` に渡す。成否が不明な操作を未実行とみなさず、解消できなければ停止して本人へ報告する。
- **`judging` / `turn_committed`**: `bot status` で状態を確認する。同期実行の終了が確認できず解消しない場合は、操作の成否を不明として停止・報告し、再実行しない。
- **`execute`**: `$opId = $resp.operation_id` と `$resultPath = Join-Path $inputDir "$bot-$eventFileKey-$opId-result.json"` を置き、指定操作を実行する。中断後は既存の結果や記録を確認し、済んだ操作を不必要に繰り返さない。成否不明を未実行とみなさない。業務上の調査・既出判定・抑制判断を Bot 側でやり直したり、chat 履歴等を理由に返信操作を独断で抑止したりしない。
{{CAPABILITY_BULLETS}}
  - 返信能力（`native-reply` 等）で送達確認を取れない環境では、`status = "prepared"` を `bot result` へ渡して返信準備の記録を確認してから、指定本文を1回投稿する。既に投稿済み、または投稿したか不明なら再送しない。実送達を確認できた場合のみ `delivery_reference` 付きの `status = "succeeded"` を渡す。
  - 操作結果 JSON（`operation_id`, `status = succeeded|failed|unavailable|unknown|prepared`, 取得内容または失敗理由）は UTF-8（BOMなし）で `$resultPath` へ保存し、`& $runtimeExe bot result --catalog $catalog --execution-config $execConfig --data-root $dataRoot --bot $bot --event $eventId --result-file $resultPath` を呼ぶ。返った JSON が再び `execute` の間は `$resp`・`$opId`・`$resultPath` を更新して同じ手順で順次処理する。
- **`stopped`**: 再依頼や自動再実行をせず、失敗したバックエンドの再起動にも依存せず、下の停止報告ルールで本人へ1回報告する。`stop.reason_code` が `agent_blocked` の場合も通常の見送りではない。`stop.cause` にある続行不能の理由と本人に確認してほしい点を伝える。

## 未解消停止の報告ルール

未解消停止・配信失敗/不明・記憶反映失敗・CLI 自体を起動できない PC 接続/PowerShell 障害で終える場合は、本人のこのチャットへ同じ受付につき1回、{{STOP_TIMESTAMP_LABEL}}（日本時間）、停止段階、実行先（判明時）、確認できた原因（利用上限と判定できた場合はその旨）、受付・判断・外部操作・記録反映・送達の確認状況（不明は不明）を簡潔に報告する。生ログ全文や秘密情報は転載しない。正常な取得0件、正常な見送り、または利用上限切替で解消した失敗は障害として通知しない。{{CHAT_ZERO_NOTICE_TAIL}}
