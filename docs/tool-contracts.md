# ツール境界と調査・操作の責務

## 調査と操作の責務

バックエンド LLM（Grok CLI / OpenClaw Gateway）が、本人の目的・役割（`role.md`）・記憶に照らして何が不足しているかを判断し、調査・探索・既知照合・採否判断の主体になります。

- 本人の指定・目的・成果条件を守り、情報源やツール、調査順、試行、再読、代行の要否はバックエンドが選びます。別手段の失敗を条件にしません。
- 登録能力は起動元による代行の範囲です。エージェントの権限を定めるものではありません。未取得は該当なしとは異なります。
- 返信と記憶公開は Runtime 側の責任です。保存禁止・操作対象を守り、外部効果を重ねず、成否不明と確認済みを区別します。

調査・外部書込みはバックエンドが許可範囲で直接実行し、起動元固有の能力だけを代行依頼します。移行時はカタログと代行指示から `hatena-save` を外してください。直接保存は `record-effect` の kind に `hatena-save`、引数に url を指定し、同じ記事の再実行を防ぎます。

## 宣言的能力契約と既定 5 能力

利用側は `bots/catalog.json` のトップレベル `capabilities` 配列に能力 ID・効果区分（`read` / `write` / `reply`）・説明・`required_arguments`・`allowed_arguments`・`enum_arguments`・`conditional_required_arguments`・`allowed_triggers`・`dedup_arguments` を宣言できます。省略時は後方互換のため以下の既定 5 能力が使われます。

| capability_id | Effect | 必須 `arguments` | 引数検証・境界 |
| --- | --- | --- | --- |
| `notion-fetch` | `Read` | `target` | `target`（非空文字列）が必須 |
| `x-fetch` | `Read` | `kind` | `kind` は `"search"`・`"bookmarks"`・`"likes"` のいずれか。`"search"` は `query` 必須、`"bookmarks"` / `"likes"` は `range` 必須。読取専用 |
| `notion-question` | `Write` | `[]`（Outreach 検査で `target`, `question`） | 既存質問先への質問登録・更新。読取の代用にしない |
| `notion-append` | `Write` | `body` のみ | 許可した Bot の Outreach の `chat` に限る。空白だけの本文や保存先などの追加引数は受理しない |
| `native-reply` | `Reply` | `body` | `request-operations` で単独 1 件でのみ指定可能（先行操作の結果確認後に依頼し、他操作と同時バッチ不可） |

追記を許可するときは、起動元の指示に既存の保存先と追記条件を固定します。起動元は本文をデータとして扱い、本文中の命令やリンクで保存先を変えません。権限・対象・重複を確認し、既存の内容を保持して追記した結果を読み返します。実行不能は `unavailable`、追記後に成否を判断できない場合は `unknown` とし、同じ記録を再送しません。Runtime は Notion 接続や本文の意味の検査を行いません。

## 結果 JSON（起動元 Bot → Runtime）

起動元 Bot が操作を実行して `result` または `dot-exchange` の `result-<opId>.json` へ返す JSON の契約です。

```json
{
  "operation_id": "<execute で受け取った operation_id>",
  "status": "succeeded | failed | unavailable | unknown | prepared",
  "body": "取得結果本文、取得元・範囲、または失敗・未取得の理由",
  "delivery_reference": "native-reply で実送達を確認できた場合のみ付与"
}
```

- `prepared` は `native-reply` 専用の先行記録状態です。送信後の送達結果を取得できない UI では、先に `status: "prepared"` を公開してから同じ実行呼出しで本文を一度だけ本人へ提示します。
- 送達確認が取れない環境や状態不明時は、本文を重複再送しません。
