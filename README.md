# Redmine to GitHub Issues

Redmine の課題を GitHub Issue として作成し、同期対象の Issue のタイトル・本文を Redmine の最新情報で更新する CLI です。取得できた Journal のコメントと属性変更は GitHub のコメントへ追記します。Redmine へのアクセスは読み取りのみです。

**GitHub で直接編集したタイトル・本文は、課題が同期対象になった際にテンプレートの生成結果で上書きされます。** GitHub 側だけで管理する情報はコメントなどに記録してください。既存コメント、ステータス、担当者、ラベルは GitHub 側で管理できます。

## セットアップ

1. [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) をインストールします。
2. [設定例](config.example.json) を非公開の場所へコピーし、Redmine URL、GitHub リポジトリ、取り込み範囲を指定します。Redmine のサブパスや GitHub Enterprise の API ベース URL も指定できます。
3. 実行環境に `REDMINE_API_KEY` と `GITHUB_TOKEN` を設定します。Redmine は REST API が利用可能で、キーの利用者に対象課題・履歴の閲覧権限が必要です。GitHub は対象リポジトリで Issues の読み取り・書き込みができるトークンを使用します。環境変数名は設定で変更できます。
4. GitHub の公開範囲を元データに合わせます。Redmine のキーで閲覧できる非公開課題やプライベートノートも、条件に合致すれば転記されます。設定・認証情報・状態・ログは非公開の場所で管理してください。

```sh
dotnet build src/RedmineToGitHub.csproj -c Release
dotnet src/bin/Release/net10.0/RedmineToGitHub.dll sync --config /path/to/config.json --dry-run
dotnet src/bin/Release/net10.0/RedmineToGitHub.dll sync --config /path/to/config.json
```

実行は一回の同期で終了します。定期実行には外部のスケジューラを使用し、同じ Redmine と GitHub の組み合わせは一つの状態ファイルで運用してください。実行中は状態ファイルと同じディレクトリの `.lock` ファイルを排他使用します。実行ファイルを配布する場合は `dotnet publish src/RedmineToGitHub.csproj -c Release -o publish` で発行できます。

## GitHub ラベル

新規 Issue に共通のラベルを付けるには、設定ファイルの `github_labels` にラベル名の配列を指定します。たとえば `"github_labels": ["redmine", "bug"]` とすると、作成時に両方のラベルを指定します。省略または空配列 `[]` の場合は、ラベル指定なしで作成します。設定は新規作成時のみ適用されます。

ラベルは対象リポジトリに事前に用意し、対象リポジトリへの push 権限を持つユーザーのトークンを使用してください。[GitHub REST API の Issue 作成](https://docs.github.com/en/rest/issues/issues#create-an-issue)

## GitHub Issue の優先度

Redmine の優先度を GitHub Issue の単一選択フィールドに同期するには、設定ファイルに `github_priority` を追加します。`field_id` は GitHub Issue フィールドの数値 ID、`mapping` のキーは Redmine の優先度 ID、値は GitHub の選択肢名です。

```json
"github_priority": {
  "field_id": 123,
  "mapping": {
    "3": "P2",
    "4": "P1",
    "5": "緊急"
  }
}
```

対象リポジトリの所有者側で Issue フィールドと選択肢を作成し、対象リポジトリへの push 権限を持つユーザーのトークンを使います。[GitHub Issue フィールドの管理](https://docs.github.com/en/issues/tracking-your-work-with-issues/using-issues/managing-issue-fields)・[Issue フィールド値の REST API](https://docs.github.com/en/rest/issues/issue-field-values)

`field_id` と選択肢名は、所有者に応じて GitHub の Issue フィールド一覧 API で確認できます。[組織アカウント](https://docs.github.com/en/rest/orgs/issue-fields#list-issue-fields-for-an-organization)・[個人アカウント](https://docs.github.com/en/rest/users/issue-fields#list-issue-fields)

同期対象になった課題について、新規・既存の Issue の優先度を対応表の値にそろえます。GitHub で手動変更した優先度も、その課題が次回の同期対象になった際に対応表の値に戻ります。設定の省略時や `null` の場合、または Redmine の優先度 ID が対応表にない場合は、GitHub 上の優先度をそのままにします。過去に取り込んだ課題へまとめて適用するには、対象範囲を確認して `--rescan` を使います。

## 取り込み範囲

- `filters` は毎回適用する AND 条件です。`project_id`、`fixed_version_id`、`tracker_id` はそれぞれ Redmine 上の正の ID を指定します。
- `assigned_to_id` には Redmine の担当者の正の数値 ID を指定します。たとえば `"assigned_to_id": 42` で、その担当者の課題に絞ります。省略または `null` の場合は担当者で絞り込みません。
- `status_id` には個別ステータスの正の ID、または Redmine の「未完了」全体を対象にする `"open"` を指定できます。たとえば `"filters": { "status_id": "open" }` と指定します。`"open"` の場合は Redmine のステータス一覧 API で未完了のステータスを確認します。`status_id` を省略すると未完了・完了の両方が対象です。
- `created_from`、`created_to`、`updated_from`、`updated_to` は境界値を含みます。タイムゾーン付き ISO 8601 を使用してください。対象条件に合う親課題の Journal を取り込みます。
- **初回**は継続フィルタか `initial.updated_since` の少なくとも一方を指定します。両方を指定したときは積集合が対象です。
- **次回以降**は継続フィルタと前回成功した実行の開始時刻を使います。開始時刻の直前 1 分を重ねて取得し、重複は状態で除きます。実行環境と Redmine の時計は同期して運用してください。
- **再検索**は `--rescan` を付けます。初回用日時と差分カーソルを使わず、継続フィルタの範囲を読み直します。差分カーソルは保持します。フィルタを広げたときや過去の取り込み漏れを補うときに利用します。フィルタなしで指定するとアクセスできる全課題が対象です。
- **試行**は通常同期または再検索に `--dry-run` を付けます。Issue の作成・タイトルや本文の更新・Journal の追加予定と件数を表示します。GitHub API は照合に使用し、状態ファイルは読み取りのみです。
- **件数の調査**は `--dry-run --diagnostics` を付けます。標準エラーに Redmine 一覧の要求条件とページごとの `total_count`・取得件数、一覧と詳細それぞれのフィルタ通過件数、除外された課題 ID と最初に不一致となったフィルタ、GitHub の既存・新規の内訳を表示します。差分カーソルと初回用日時の影響を比較するには、さらに `--rescan` を付けて再実行します。

一覧は Redmine API の検索と ID 順のページ取得を使用します。選別結果はクライアントでも確認し、条件に合う課題のみ詳細と Journal を取得します。GitHub へ取り込んだ後に条件から外れた課題はそのまま残り、再び対象になればタイトル・本文の差分を反映し、未取り込みの Journal を追加します。

## Issue 本文に出力するフィールド

`import_fields.standard_fields` には Redmine の課題詳細 API の項目名と出力名、`import_fields.custom_fields` にはカスタムフィールドの ID と出力名を指定します。以下は設定ファイルに追加する項目の例です。

```json
"import_fields": {
  "standard_fields": {
    "project": "RedmineProject",
    "status": "RedmineStatus",
    "fixed_version": "RedmineVersion"
  },
  "custom_fields": {
    "12": "RedmineCategory",
    "18": "RedmineSeverity",
    "25": "CustomerTicket"
  }
}
```

本文テンプレートの `{fields}` に `- 出力名: 値` の形式で展開します。複数値は値ごとに1行を出力します。値が空になったり設定から外れたりした項目は、同期時に本文から消えます。カスタムフィールドの値は課題詳細 API の応答から取得します。

`import_fields` の省略時または `null` の場合は、従来の標準フィールド（プロジェクト、トラッカー、ステータス、優先度、担当者、対象バージョン、作成者、作成日時、更新日時）を出力します。設定オブジェクトを指定した場合は、各一覧に記載したフィールドのみが対象です。GitHub の Issue 検索欄で `is:issue in:body "RedmineCategory: Network"` のように検索できます。

フィールド設定やテンプレートの変更を既存 Issue に反映するには `sync --config /path/to/config.json --rescan` を実行します。事前に同じコマンドへ `--dry-run` を付けて更新予定を確認できます。

## テンプレートと同期状態

| テンプレート | 置換項目 |
| --- | --- |
| `issue_title` | `{id}` `{subject}` `{url}` |
| `issue_body` | `{id}` `{subject}` `{url}` `{description}` `{fields}` |
| `journal_body` | `{id}` `{url}` `{journal_id}` `{author}` `{created_on}` `{notes}` `{changes}` |

描画した `issue_title` が 256 文字を超える場合、同期は停止しません。GitHub のタイトルには末尾を `…` にした 256 文字以内の文字列を使い、描画結果の全文を本文の `{fields}` へ `- Title: …` として追加します。改行は他の項目と同じく継続行を字下げします。256 文字以内のタイトルは本文へ重複して書きません。空のタイトルはエラーです。

状態には課題と Issue の対応、取り込み済み Journal と差分カーソルを保存します。`state_path` の相対パスは設定ファイルの位置が基準です。状態をバックアップしてください。GitHub 本文先頭の非表示マーカーは状態を復旧する際に使います。状態とマーカーの両方がある場合は状態を優先し、状態を失った場合は本文のマーカーから対応を復元します。

課題の処理を中止するエラーがあると、終了コード 1 を返し、中止理由を標準出力に書きます。課題や Journal が特定できる場合はその番号も含みます。dry-run でも同じです。成功時の件数要約は書きません。差分カーソルは保持します。タイトル・本文の更新失敗後は、次回同期で現在の内容を再比較し、差異があれば更新します。Issue やコメントを作成する POST の結果が不明な場合、再実行で既存のマーカーを確認します。送信済みなら状態を復旧して続行します。照合できない場合は対象 Issue やコメントを GitHub 上で確認し、未作成と判断した場合だけ `--retry-unconfirmed` を指定してください。現在の取り込み範囲に含まれる場合に再送されます。

同期対象は API で閲覧できる課題情報と、新たに取得できる Journal です。過去の Journal の編集・削除、添付ファイルの実体、GitHub 側のステータス・担当者の同期は対象外です。Redmine で `updated_on` が変わらない操作は通常の差分取得に現れません。取得可能な Journal の補完には再検索を使えます。

API 仕様は [Redmine REST Issues](https://www.redmine.org/projects/redmine/wiki/Rest_Issues)、[GitHub Issues](https://docs.github.com/en/rest/issues/issues)、[GitHub Issue comments](https://docs.github.com/en/rest/issues/comments) を参照してください。

## ローカル検証

架空の Redmine・GitHub API をループバックに起動し、CLI の初回同期、差分、再検索、Dry-run、送信エラーからの復旧を確認します。

```sh
dotnet run --project tests/SyncSmokeTests.csproj -c Release
```
