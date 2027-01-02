# windows-autonomous-agent

Windows向け従業員型 自律エージェント（開発中）

長期ゴールを与えると、エージェント自身が短期ゴールを立てて実行・方向確認し、次の短期ゴールを考えて回し続ける、トレイ常駐型のデスクトップアプリです。人間は「上司役」として長期ゴールと制約を与え、報告を受け、重要な判断だけを行います。

設計文書: [yui-yuyu/windows-agent-docs](https://github.com/yui-yuyu/windows-agent-docs)（設計の正本。案内は [docs/design.md](docs/design.md)）

## 技術構成

- .NET 10（LTS）/ WPF、トレイ常駐
- エージェント基盤: Microsoft Agent Framework（接続予定）
- モデル: Azure GPT-6 Luna（既定）／ Meta Model API（モデル名は設定で明示指定）
- ツール: 登録済み CLI 実行ファイルの呼び出し＋ファイル基本ツール（ネイティブ実装）
- スキル: Agent Skills（SKILL.md）。1スキル = 1つの作業手順

## ファイル移動・コピー

`file_move` は同一ボリューム内でのみ単一ファイルを移動・リネームします。既存の移動先は上書きせず、読み取り専用の場所を移動元・移動先に指定すると拒否します。

両ツールとも、元と先が自分の専用成果物フォルダ内にある場合だけ承認不要です。それ以外の許可された操作では、実際の元と先の絶対パスを表示して承認を求めます。範囲外の操作は承認できません。承認待ちの間はハンドルを解放し、実行直前に元と先の存在、ファイル識別子、更新日時、サイズ、内容（SHA-256）を照合します。変更があれば中断します。

`file_copy` は単一ファイルの内容をコピーし、実際の保存先の絶対パスを返します。読み取り専用フォルダからのコピーは可能ですが、そこへの書き込みは拒否します。主フォルダが読み取り専用の場合、相対指定のコピー先は専用フォルダへ振り替えます。保存先の親フォルダがなければ作成し、既存ファイルは上書きします。コピー元の更新日時やファイル属性などのメタデータが保持される保証はありません。

## ロードマップ

### Phase 0: 設計と土台 ✅ 完了（2026-12-09）

- [x] 設計メモの策定（ゴールサイクル、統治・報告ルール、ツール／スキル方針）
- [x] ソリューション骨格（Agent.Core / Agent.App）
- [x] ゴールサイクルエンジン、ツール台帳・CLIランナー、スキルローダ、状態ストアの土台
- [x] GitHub Actions による Windows ビルド（成果物 `Agent.App-win-x64`）
- [x] ファイル置換ツール・行範囲読み込み（Issue #1）

### Phase 1: 仕組みの実働化 ✅ 完了（2026-12-09）

- [x] 状態の自動保存・復元の配線（起動時に前回の状態から再開できるようにする）
- [x] Microsoft Agent Framework の実接続（Factory によるランナーの切り替え、Harness 採用判断）
- [x] Azure OpenAI への接続（エンドポイント・認証方式の確定、GPT-6 Luna でツール呼び出し確認）

### Phase 2: 最初のスキルを動かす

- [ ] スキル「文書抽出→要約レポート」の実働化（xleak 等の抽出ツール登録、実モデルでの要約）
- [x] サイクル報告の画面表示の充実（証拠・進捗・次案・確認待ちの見せ方）
- [x] 確認型事項で止まる／通知する挙動の実装

### Phase 3: 試用と配布

- [x] GitHub Releases で試用版を配布（ダウンロードして起動できる形に）— v0.1.0 公開済み（ランタイム同梱）
- [ ] 実際の長期ゴールでの試運転とフィードバック反映
- [ ] ログオン時自動起動の設定

### Phase 4: 拡張

- [ ] ファイルツールの残り（削除・検索、承認フロー付き）
- [ ] スキルの追加（2 本目以降）
- [ ] 文脈圧縮（長い履歴の要約・再構築）
- [ ] 予算管理（ステップ数・時間・トークンの上限と超過時の扱い）

## 開発の進め方

- 直近の TODO は GitHub Issues で管理します
- 不具合・要望・レビュー結果も Issue に集約します
- Issue は定期確認で拾い、明確で小さいものは実装まで進め、設計判断が要るものは提案として報告します

## モデル接続の設定

接続先は環境変数（または exe と同じフォルダ・`%AppData%\WindowsAutonomousAgent\` の `.env`。exe 側が優先で、カレントディレクトリは見ません）で切り替えます。実環境変数が `.env` より優先されます。

- Azure OpenAI（既定）: `AZURE_OPENAI_ENDPOINT`（Responses API 用に `/openai/v1/` まで含める）/ `AZURE_OPENAI_DEPLOYMENT` / `AZURE_OPENAI_API_KEY`（無ければ Entra ID）
- Meta Model API: `AGENT_MODEL_PROVIDER=meta`、`MODEL_API_KEY`、`META_MODEL_API_MODEL`（モデル名、例 `muse-ember-1.1` / `muse-spark-1.3`）を設定。モデル名に既定は無く、未指定だと設定エラーとして表示されダミーランナーで起動します。エンドポイントは既定 `https://api.meta.ai/v1`（`META_MODEL_API_ENDPOINT` で変更可）
- 役割ごとの推論 effort（`AGENT_REASONING_EFFORT` / `_PLANNER` / `_WORKER` / `_VERIFY` / `_FRONT`）はどちらのプロバイダでも効きます
- Meta を選んで `MODEL_API_KEY` や `META_MODEL_API_MODEL` が無い場合は、起動時の状態表示に設定エラーとして出ます（ダミーランナーで起動）

## 作業対象フォルダの設定（folders.json）

対象フォルダを複数指定し、フォルダごとに読み書き／読み取りのみを決められます。
正の置き場所は exe と同じフォルダです。exe と同じフォルダ → `%AppData%\WindowsAutonomousAgent\` の順に `folders.json` を探し、最初に見つかった1ファイルだけ使います（カレントディレクトリは見ません）。設定タブからの保存先も exe と同じフォルダです。

```json
[
  { "path": "%USERPROFILE%\\Documents\\work", "mode": "readwrite" },
  { "path": "~/Documents/reference", "mode": "readonly" }
]
```

- `path` は `%USERPROFILE%` 等の環境変数（`%VAR%` 形式）と先頭の `~`（ホームフォルダ）を展開します。`AGENT_WORK_ROOT` 等のパス設定でも同じ展開が効きます。展開できない環境変数を含む項目は警告を出して無効化します
- `mode` は `readwrite`（読み書き）／`readonly`（読み取りのみ）。省略時は `readonly`
- 相対パスと CLI ツールの作業ディレクトリは主フォルダ（先頭の `readwrite`、無ければ先頭）基準
- 読み取りのみのフォルダへの書き込みはコードで遮断されます。中間ファイルと成果物は従来どおり枠組み専用フォルダへ置かれます
- `folders.json` が無い場合は従来どおり `AGENT_WORK_ROOT`（無ければ `%AppData%\WindowsAutonomousAgent\work`）単一フォルダです。`folders.json` がある場合はそちらが正で、`AGENT_WORK_ROOT` と併用しません
- 不正な JSON・存在しないパス・不正な `mode` は画面ステータスに警告を出し、該当項目を無効化します（全滅なら従来の作業ルートへフォールバック）。指定フォルダは事前に作成しておいてください。変更の反映は再起動後です

## ビルド

```powershell
dotnet build -c Release
```

push すると GitHub Actions（windows-latest）がビルドし、成果物を Artifacts に上げます。
