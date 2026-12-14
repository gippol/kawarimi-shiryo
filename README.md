# kawarimi-shiryo（変わり身資料）

社内文書（Word / Excel / PowerPoint / テキスト / CSV）の機密情報を、形式を保ったダミーに置き換えて外部AIに渡せるようにする Windows アプリです。
設計は「kawarimi-shiryo 本番設計ドキュメント」に従っています。

## 構成

| フォルダ | 内容 |
|---|---|
| `src/KawarimiShiryo.Core` | 抽出・検出・機密の一覧・置換・検証・復元・案件の保存（UI なし、net10.0） |
| `src/KawarimiShiryo.Ner.Onnx` | BERT 系 NER（ONNX Runtime・CPU）。SentencePiece Unigram のトークナイザーを含む |
| `src/KawarimiShiryo.App` | WPF（Fluent テーマ）の画面。`Rules/default-rules.toml` が既定のルール |
| `tests/KawarimiShiryo.Core.Tests` | 単体テストと、`Evaluation/evaluation.toml` を使う評価（漏れ・誤置換の件数） |

## 使い方

```
dotnet run --project src/KawarimiShiryo.App
```

1. **案件**: 案件を作り、社名・製品名などを辞書に登録する
2. **スキャン**: 入力フォルダを読み、機密の候補を集める
3. **確認**: 一覧を見て採用・除外・ダミーを決める
4. **書き出しと検証**: 一時フォルダ（`%LOCALAPPDATA%\kawarimi-shiryo\staging`）に書き出し、読み直して検証。問題がなければ「確定」で出力先の `masked_日時` に移す（出力先が OneDrive などでも、確定するまでは同期されない）
   - 「置換前後を比較」: 書き出した出力を読み直し、入力と同じ位置の文を並べて置き換えた部分を色付きで表示（作成者などの自動匿名化は「一覧以外の変更」と表示）
5. **復元**: AI の回答に含まれるダミーを元の値に戻す

画面上部の「次にやること」は案内だけを受け持ちます。別の画面にいるときは「○○の画面へ」を出し、正しい画面にいるときは押すべきボタンを枠で強調します（同じ操作のボタンを二重に置きません）。

案件のデータ（辞書・除外リスト・DPAPI で暗号化したマッピング）は `%LOCALAPPDATA%\kawarimi-shiryo\projects\` に保存されます。
改名前（SecretMasker）の `%LOCALAPPDATA%\SecretMasker\` が残っていれば、初回起動時に新しいフォルダへ移します（対応表の暗号化の鍵は改名前と同じなので、既存の案件もそのまま使えます）。
ユーザー独自のルールは `%LOCALAPPDATA%\kawarimi-shiryo\user-rules.toml` に書けます（例文テストに通らないルールは読み込まれず、診断画面に表示されます）。

## 出力しないもの・確かめられないもの

迷ったら出力しない方針です。次のものは「出力しないファイル」として理由付きで一覧に出ます。

- マクロ（VBA）・ActiveX・埋め込みオブジェクト（OLE）・埋め込みファイルを含む Office ファイル（中を確かめられないため）
- パスワード保護・暗号化された Office ファイル、Office のロックファイル
- 256 MB を超えるファイル、展開すると 1 GB を超える Office ファイル

確定すると、案件のログフォルダ（`%LOCALAPPDATA%\kawarimi-shiryo\projects\<案件>\logs`）にレポート `report-日時.txt` と、機械で読める書き出しの記録 `report-日時.json` を保存します。どちらにも、スキャン時と書き出し時に出力しなかったファイルを理由付きで載せます（元の値は書きません。ファイル名は載ります）。`report-日時.json` は [DocVerifier](../DocVerifier) の `--kawarimi-report` に渡すと、出力しなかったファイルが復元側に無いことを想定内として扱えます。

書き出し時には、作成者・最終更新者・コメントや変更履歴の作成者を「Anonymous」にし、サムネイルと、グラフの元データとして埋め込まれたブックを消します（グラフの表示はそのまま）。

**画像（写真・スクリーンショット）の中の文字は確かめられません**（文字認識はしません）。画像に機密が写っていないかは、人が確かめてください。
Excel の数式の中にだけ書かれた文字列（`=IF(A1="山田",…)` など）も置き換えの対象外です。同じ値がセルなどにあれば、検証で止まります。

セキュリティレビューの結果と対応は [docs/security-review-2026-12-15.md](docs/security-review-2026-12-15.md) にまとめています。

## テスト

```
dotnet test
```

## NER（人名・社名などの推定）

辞書やラベルが無い文中の人名・社名・製品名・施設名を推定します。結果は「NER の推定」として機密の一覧に入り、確認画面の「NER の推定のみ」で絞り込めます。地名・イベント名は対象外です。

### BERT（既定）

```
pwsh tools/download-ner-model.ps1
```

[tsmatz/xlm-roberta-ner-japanese](https://huggingface.co/tsmatz/xlm-roberta-ner-japanese)（XLM-RoBERTa、MIT ライセンス）の ONNX 版（int8 量子化、約 280MB）を `models/ner-ja-xlmr` に取得し、SHA-256 を確かめます。モデルはリポジトリに含めません。アプリは次の順にモデルを探します。

1. 設定 `NerModelDirectory`
2. アプリのフォルダの `models/ner-ja-xlmr`
3. `%LOCALAPPDATA%\kawarimi-shiryo\models\ner-ja-xlmr`
4. 上の階層の `models/ner-ja-xlmr`（開発用のビルド（Debug）だけ。配布用のビルドは上の階層を探しません）

推論は CPU だけで行い、外部とは通信しません。スキャン画面のチェックで使う・使わないを切り替えられます。

### GiNZA（別プロセス）

アプリを閉じて、次の1行を実行します（Python 3.12 が必要。`py -0p` で確かめられます）。

```
pwsh tools/setup-ginza.ps1              # 精度重視の ja_ginza_electra
pwsh tools/setup-ginza.ps1 -Model ja_ginza   # 軽いモデル
```

`%LOCALAPPDATA%\kawarimi-shiryo\.venv-ginza` に仮想環境を作って GiNZA（版は固定）を入れ、`%LOCALAPPDATA%\kawarimi-shiryo\settings.json` を `"NerEngine": "ginza"` にします。アプリは Python（`.venv-ginza\Scripts\python.exe`）とサーバー（アプリのフォルダの `tools\ginza_ner_server.py`）を自動で探すので、パスを書く必要はありません。

| 設定 | 内容 |
|---|---|
| `GinzaModel` | GiNZA のモデル（空なら `ja_ginza_electra`） |
| `NerCommand` | 別の場所の Python を使うときだけ、その `python.exe` のパス |

Python は `%LOCALAPPDATA%\kawarimi-shiryo\.venv-ginza` → アプリのフォルダの `.venv-ginza` の順に探します。上の階層（リポジトリ直下など）まで探すのは開発用のビルド（Debug）だけです（上の階層に置かれたプログラムを実行しないため）。
GiNZA が起動に 3 分、1 件の解析に 1 分以上かかったときは止め、失敗した件数をスキャンの結果に表示します。BERT に戻すときは `NerEngine` を `auto` にします。

### 別プロセスの NER（GiNZA 以外）

`tools/ginza_ner_server.py` は標準入出力の JSON Lines でやり取りします（取り決めは `ProcessNerEngine.cs`）。同じ取り決めに従えば、GiNZA 以外のエンジンもつなげます。

```json
"NerEngine": "process",
"NerCommand": "python",
"NerArguments": "C:\\path\\to\\my_ner_server.py"
```

`NerEngine` は `auto`（BERT のモデルがあれば使う）/ `onnx` / `ginza` / `process` / `off`。

## 未実装

これからやりたいことは [TODO.md](TODO.md) にまとめています。
