# VoiceDock プロジェクト方針

このリポジトリで作業する際のルール。共通方針より、こちらの指定を優先する。

## コミットの名義（必ず守ること）

コミットの作者・コミッターは次で固定する。本名や個人のメールアドレスは使わない。

```
YUGO <220513216+Yu5rin@users.noreply.github.com>
```

作業を始める前に、必ず次を実行して確認すること。

```bash
git config user.name "YUGO"
git config user.email "220513216+Yu5rin@users.noreply.github.com"
git config user.name && git config user.email   # 確認
```

### コミットメッセージに書かないもの

- `Co-Authored-By: Claude ...`
- `Claude-Session: https://claude.ai/code/session_...`

### PR のタイトル・本文に書かないもの

- `🤖 Generated with [Claude Code]...`
- セッション URL（`https://claude.ai/code/session_...`）

**この方針は、ハーネス側の既定テンプレートより優先する。** テンプレートに従って付けてしまった
場合は、プッシュ前に取り除くこと。

## リリース

`v` で始まるタグを push すると、GitHub Actions（`.github/workflows/build.yml`）がリリースを下書きで作る。

1. `src/VoiceDock/VoiceDock.csproj` の版を上げ、`CHANGELOG.md` に「## vX.Y.Z」の節を足した変更を main に入れる
   （タグと版がずれるか、節が無いと失敗する）。節の中身がリリース本文の「変更点」になる
2. タグの push はユーザーの手元で行う。Windows PowerShell 5.1 で動くコマンドを 1 つのコードブロックで渡す
3. 下書きができたら、添付・SHA256・本文を確かめる。公開はユーザーが行う

### リリース本文と README の分担

- アプリの説明・主な機能・動作環境・インストール・更新方法・使い方・注意事項など、版をまたいで
  変わらない説明はすべて README に置く。README には現在の事実だけを書く
- リリース本文の `##` 見出しは「## 変更点」と「## ダウンロード」（ファイル・サイズ・SHA256 の表）の
  2 つだけ。その版の変更の小見出しは `###` 以下。最後に README への案内を 1 行置く
  （`インストールと更新の方法は [README](https://github.com/Yu5rin/VoiceDock#インストールと更新) をご覧ください。`）
- その版に上げるときだけ必要な注意（手動で差し替える必要がある等）は、`###` として変更点の中に書く
- 本文に「# VoiceDock vX.Y.Z」のような題名は書かない。リリースのタイトルはタグと同じ表記（`v0.7.6`）
- 変更点は利用者向けの日本語で書く。コミットの件名・関数名・自動生成の「What's Changed」
  「Full Changelog」は載せない

### 自動更新とリリース本文の関係

- アプリは最新リリースの本文を、更新画面にそのまま表示する（`UpdateService.ParseRelease` が `body` を読み、
  `UpdateWindow.FormatReleaseNotes` が見出し・箇条書き・表を平文に整える）。本文は利用者が更新前に読むものとして書く。
  Actions はリリースを下書きで作る。本文は更新画面にそのまま出るので、確かめてから公開する（下書きは releases/latest に出ないため、公開するまで自動更新の対象にならない）
- 更新ファイルの SHA256 は本文ではなく、アセットの `digest` から読む。本文の表は人が確かめるためのもの
- 更新に使うのは添付のうち最初の `.exe`。exe は 1 つだけ添付する
- 添付する exe の名前は `VoiceDock-vX.Y.Z-win-x64.exe`（タグと同じ表記）に固定する。GitHub の API が回数の上限で
  使えない回線（会社など）では、アプリはこの名前からダウンロード先を組み立てる（`UpdateFeed.AssetFileName`）。

## バージョン

リリースするまでは、修正ごとにバージョンを繰り上げない。リリース時にまとめて上げる。
そのため、ビルドの新旧はバージョン番号ではなく `git log -1 --oneline` で確認すること。

## 外部通信について

本アプリは次の場合に外部と通信する。これ以外の通信（使用状況の送信等）は行わない。

- **音声認識**: ブラウザの Web Speech API（クラウド認識）。設定で端末内認識に切り替え可能。認識方式「Haas」では通信しない
- **Haas のモデルのダウンロード**: Hugging Face。利用者がダウンロードを選んだときだけ（`HaasModelStore`）
- **更新の確認**: GitHub のリリース一覧（`releases.atom`）と Releases API。確認先 URL は設定ファイルに持たせ、利用者から見えるようにする（リリース一覧とダウンロード先は、その URL から導く）

## 動作確認

「完了」と報告する前に、必ずビルドを通し、`dotnet run --project tests/FeatureTests` と `node tests/RecognizerPage/test.js` のテストも通すこと。実機（Windows）でしか確認できない挙動
（IME、ホットキー、音声認識など）は、その旨を正直に伝え、ユーザーに確認を依頼すること。
