# Development Guidelines

## 検証方針

検証の計画・実行・受入判断では [検証方針](docs/verification-policy.md) を適用する。起動元 Bot（Grok Bot / Business Dot）を CI・回帰試験・開発側デバッグの実行役にしない。機械処理はローカル確認と保存結果・スタブ応答を優先し、実モデルや実 Bot の利用は最小限にとどめる。

## 実装形式（.NET File-based apps）

- 共通 Runtime およびサンプルは `.NET 10+` の File-based apps（`scripts/Run-BotRuntime.cs` と `#:include` 群）で実装する。`.csproj` ファイルは作成しない。
- 新しい Bot や通常処理を追加・拡張する場合は、共通 Runtime の能力契約・`bots/catalog.json`・テンプレートで表現できるかを先に確認し、受付・判断起動・記憶差分・Git 公開・再開の共通機構を個別 Bot 側へ複製しない。

## 調査と操作の責務

- バックエンド LLM を調査・探索・既知照合・判断の主体とする。
- 登録能力（`notion-fetch`、`x-fetch`、`notion-question`、`notion-append`、`hatena-save`、`native-reply`）は起動元 Bot 固有の接続や本人向け書込み・通知を担う権限境界であり、毎回必ず呼ぶ必須工程ではない。詳細契約は [docs/runtime.md](docs/runtime.md) および [docs/tool-contracts.md](docs/tool-contracts.md) を参照する。

## 公開リポジトリ衛生規則

- 本リポジトリは公開前提の共通ハーネスであり、個人運用データ、本番 Bot ID、個人向けプロンプト・記憶・履歴、実 URL、接続先ホスト名・ローカル絶対パス、認証情報は一切コミットしない。
- 運用固有の Bot 定義・権限・参照資料は利用側リポジトリの `bots/catalog.json`、Dot 設定反映用パラメータは利用側リポジトリの `bots/dot-exchange-params.json` に分離して管理する。
