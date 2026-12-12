# ツール境界と調査・操作の責務

## 調査と操作の責務

バックエンド LLM（Grok CLI / OpenClaw Gateway）が、本人の目的・役割（`role.md`）・記憶に照らして何が不足しているかを判断し、調査・探索・既知照合・採否判断の主体になります。

- **バックエンド LLM が直接行うこと**: 利用可能な標準ツール、MCP、公開 Web 検索・読取、Git 上の記憶・履歴（および `git_read`）で完結する調査や照合。
- **起動元 Bot へ委譲すること**: 起動元 Bot 固有の認証・連携が必要な読取（自身の手段で補えない範囲や本人が取得元を明示指定した場合）、許可された外部書込み、および本人への返信・通知。
- **能力登録の位置づけ**: `bots/catalog.json` の `capabilities` は権限の上限であり、接続成功の証拠でも毎回呼ぶ必須工程でもありません。
- **取得不能時の扱い**: `unavailable` や `failed` は「検索済みの候補ゼロ」ではありません。再判断では既存結果を再利用し、条件変更や別情報源で結論を出せるか検討します。同一操作の機械的な再送や即座の失敗終了を調査方針にしません。

## 組み込み 6 能力の契約

| capability_id | Effect | 必須 `arguments` | 引数検証・境界 |
| --- | --- | --- | --- |
| `notion-fetch` | `Read` | `target` | `target`（非空文字列）が必須。自身の Notion 連携で読める場合は発行しない |
| `x-fetch` | `Read` | `kind` | `kind` は `"search"`・`"bookmarks"`・`"likes"` のいずれか。`"search"` は `query` 必須、`"bookmarks"` / `"likes"` は `range` 必須。読取専用 |
| `notion-question` | `Write` | `[]`（Outreach 検査で `target`, `question`） | 既存質問先への質問登録・更新。読取の代用にしない |
| `notion-append` | `Write` | `body` のみ | 許可した Bot の Outreach の `chat` に限る。空白だけの本文や保存先などの追加引数は受理しない |
| `hatena-save` | `Write` | `url` | `http` または `https` の絶対 URI 必須。本人の明示興味があり保存禁止でない対象に限る |
| `native-reply` | `Reply` | `body` | `outcome == "notify"` のとき最終操作としてのみ指定可能 |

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
