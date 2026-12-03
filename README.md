# Redmine to GitHub Issues

Redmine の課題を GitHub Issue として作成し、取得できた Journal のコメントと属性変更を GitHub のコメントへ追記する CLI です。既存の Issue のタイトル・本文・コメント・ステータスは GitHub で自由に管理できます。Redmine へのアクセスは読み取りのみです。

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

## 取り込み範囲

- `filters` は毎回適用する AND 条件です。`project_id`、`fixed_version_id`、`tracker_id` はそれぞれ Redmine 上の正の ID を指定します。
- `status_id` には個別ステータスの正の ID、または Redmine の「未完了」全体を対象にする `"open"` を指定できます。たとえば `"filters": { "status_id": "open" }` と指定します。`"open"` の場合は Redmine のステータス一覧 API で未完了のステータスを確認します。`status_id` を省略すると未完了・完了の両方が対象です。
- `created_from`、`created_to`、`updated_from`、`updated_to` は境界値を含みます。タイムゾーン付き ISO 8601 を使用してください。対象条件に合う親課題の Journal を取り込みます。
- **初回**は継続フィルタか `initial.updated_since` の少なくとも一方を指定します。両方を指定したときは積集合が対象です。
- **次回以降**は継続フィルタと前回成功した実行の開始時刻を使います。開始時刻の直前 1 分を重ねて取得し、重複は状態で除きます。実行環境と Redmine の時計は同期して運用してください。
- **再検索**は `--rescan` を付けます。初回用日時と差分カーソルを使わず、継続フィルタの範囲を読み直します。差分カーソルは保持します。フィルタを広げたときや過去の取り込み漏れを補うときに利用します。フィルタなしで指定するとアクセスできる全課題が対象です。
- **試行**は通常同期または再検索に `--dry-run` を付けます。予定の課題 ID と Journal ID、件数を表示します。GitHub API は照合に使用し、状態ファイルは読み取りのみです。

一覧は Redmine API の検索と ID 順のページ取得を使用します。選別結果はクライアントでも確認し、条件に合う課題のみ詳細と Journal を取得します。GitHub へ取り込んだ後に条件から外れた課題はそのまま残り、再び対象になれば未取り込みの Journal を追加します。

## テンプレートと同期状態

| テンプレート | 置換項目 |
| --- | --- |
| `issue_title` | `{id}` `{subject}` `{url}` |
| `issue_body` | `{id}` `{subject}` `{url}` `{description}` `{fields}` |
| `journal_body` | `{id}` `{url}` `{journal_id}` `{author}` `{created_on}` `{notes}` `{changes}` |

状態には課題と Issue の対応、取り込み済み Journal と差分カーソルを保存します。`state_path` の相対パスは設定ファイルの位置が基準です。状態をバックアップしてください。GitHub 本文先頭の非表示マーカーは状態を復旧する際に使います。GitHub での本文編集は通常どおり行えますが、状態とマーカーを両方失うと対応の自動復元ができません。

API エラーがあると終了コード 1 を返し、差分カーソルを保持します。POST の結果が不明な場合、再実行で既存のマーカーを確認します。送信済みなら状態を復旧して続行します。照合できない場合は対象 Issue やコメントを GitHub 上で確認し、未作成と判断した場合だけ `--retry-unconfirmed` を指定してください。現在の取り込み範囲に含まれる場合に再送されます。

同期対象は API で閲覧できる課題情報と、新たに取得できる Journal です。過去の Journal の編集・削除、添付ファイルの実体、GitHub 側のステータス・担当者の同期は対象外です。Redmine で `updated_on` が変わらない操作は通常の差分取得に現れません。取得可能な Journal の補完には再検索を使えます。

API 仕様は [Redmine REST Issues](https://www.redmine.org/projects/redmine/wiki/Rest_Issues)、[GitHub Issues](https://docs.github.com/en/rest/issues/issues)、[GitHub Issue comments](https://docs.github.com/en/rest/issues/comments) を参照してください。

## ローカル検証

架空の Redmine・GitHub API をループバックに起動し、CLI の初回同期、差分、再検索、Dry-run、送信エラーからの復旧を確認します。

```sh
dotnet run --project tests/SyncSmokeTests.csproj -c Release
```
