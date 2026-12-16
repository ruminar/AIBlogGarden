# 🌿 AIBlogGarden

**.NET 10 / WPF** で構築された、AI支援ブログ記事制作・イラスト生成・投稿支援ポータブルデスクトップアプリです。  
Google AI Pro サブスクリプション枠を利用する **Antigravity CLI（`agy`）** を標準バックエンドとして採用し、署名検証・起動確認・自動復旧付きの **自動アップデート** に対応しています。

---

## 主な機能

1. **雑なメモからAI執筆（Antigravity CLI サブスクリプション枠）**
   - 書きたい内容や箇条書きメモ、文体・目安文字数を指定するだけで、AIがタイトル・Markdown本文・タグ・次回引き継ぎ用あらすじを執筆します。
   - 本文の一部選択リライト・全体リライトにも対応しています。
2. **AIによるイラスト内容＆挿入位置の提案**
   - 記事本文と連載設定をもとに、アイキャッチ・挿絵の最適な挿入位置（`{{ILLUSTRATION:id}}`）と具体的な作画指示プロンプトをAIが提案します。
3. **承認フロー付き Nano Banana イラスト生成（サブスクリプション枠対応）**
   - 作画指示を確認・修正し、**「✅ 作画指示を承認する」** を押してから Nano Banana で生成する安全な承認ゲートを備えています。
   - 既定では **Antigravity CLI（`agy`）内蔵の Nano Banana 画像生成（`image-generator` / `generate_image`）** を Google AI Pro サブスクリプション枠で呼び出します。
   - 生成されたイラストは履歴（`v1`, `v2`, ...）として保持され、個別に再生成・バージョン切替・ローカル画像への差し替えが可能です。
4. **複数の参考画像・キャラクターシート登録と再利用**
   - キャラクターシート、背景、画風見本などの参考画像をアプリ内ライブラリへ登録し、作画時に複数枚チェックして Nano Banana へ渡せます。
5. **本文＋イラスト統合プレビュー＆アプリ不要のローカル保存**
   - 内蔵 WebView2（仮想ホストマッピング方式・サイズ制限なし）で note 風の完成プレビューを確認できます。
   - 保存時に標準 Markdown（`article.md`、画像は `![caption](images/...)` リンク）と単体HTML（`preview.html`）を自動出力するため、アプリがなくても記事と画像をそのまま活用できます。
6. **note.com 編集画面への反映支援（公開は人間が実施）**
   - 内蔵ブラウザ（ログイン状態もポータブル保存）で note.com の記事編集画面を開き、ボタン1つでタイトル・本文・イラストを自動反映します。
   - **公開・下書き保存ボタンの自動押下は行いません**。最終確認と公開操作は人間が行います。
7. **連載記事対応（世界観・キャラクター・過去記事の引き継ぎ）**
   - 連載プロジェクトごとに「世界観・舞台設定」「文体・イラスト共通テイスト」「登場キャラクター設定」「連載共通の参考画像」を管理できます。
8. **厳格なサブスクリプション枠保護 & 専用CLI作業領域**
   - **無断で従量課金APIへ切り替えません**。未ログイン・クォータ上限・エラー時もエラー停止し、子プロセス環境からAPIキー環境変数を除外します。
   - `agy` の作業ディレクトリは常に `data/cli-workspace/<job>/` に限定されます。
9. **署名検証・起動確認・自動復旧付きの自動アップデート**
   - GitHub Releases から最新版の署名済みマニフェスト（RSA-PSS/SHA-256）とポータブルZIPを取得・検証して安全に更新します。
   - 起動確認（読み取り専用 `--probe`）や起動窓口差し替えに失敗した場合は自動的に旧バージョンへ復旧します。
   - 更新対象は `app/versions/<version>/` および起動窓口 `AIBlogGarden.exe` に限定され、**`data/` 配下の記事・イラスト・設定・認証情報・WebView2ユーザーデータは一切消失しません**。

---

## パネルの幅調整

記事一覧やnote投稿支援の補助欄などは、左右の仕切りをドラッグして幅を調整できます。仕切りにカーソルを合わせると左右リサイズの形になり、Tabで仕切りにフォーカスを移して左右の矢印キーでも調整できます。

記事一覧の幅は全画面で共通です。各画面の内側にある仕切りは、幅を個別に記憶します。幅はアプリ終了時に `data/config/settings.json` に保存され、次回起動時に復元されます。ウィンドウが狭いときは両側の最小幅に収まるよう表示し、広げると元の設定幅に戻ります。

## ポータブルディレクトリ構成

すべてのユーザーデータはトップフォルダ直下の `data/` 配下に相対パスで保存されます。フォルダごと移動・リネームしてもそのまま利用できます。

```text
<展開先フォルダ>/
├── AIBlogGarden.exe              # 単一ファイル起動窓口（ランチャー / .NETランタイム非同梱）
├── README.md
├── LICENSE
├── app/
│   ├── versions/
│   │   └── <version>/            # 版ごとのWPFアプリ本体・依存DLL・.package-files.json
│   └── update/                   # 更新状態 (installation.json)・一時作業領域・previous-launcher.exe
└── data/                         # ユーザーデータ領域（アップデートで一切上書き・削除されない）
    ├── config/
    │   ├── settings.json         # アプリ設定（自動更新確認のON/OFF含む、秘密情報は含まない）
    │   └── secrets.dat           # DPAPI暗号化済みの認証情報（従量API利用時のみ生成）
    ├── cli-workspace/            # Antigravity CLI (agy) 専用の隔離作業領域
    ├── assets/
    │   ├── assets.json           # 参考画像・キャラクターシートのメタデータ
    │   └── images/               # 登録された参考画像ファイル
    ├── series/
    │   └── <series-slug>/
    │       └── series.json       # 世界観・キャラ設定・共通参考画像
    ├── articles/
    │   └── <yyyyMMdd_slug>/
    │       ├── article.json      # 記事メタデータ・イラスト枠・バージョン履歴
    │       ├── article.md        # 単体利用可能な標準Markdown原稿
    │       ├── preview.html      # 単体利用可能なHTMLプレビュー
    │       └── images/           # 生成・差し替えイラスト
    ├── logs/                     # エラーログ (crash.log)
    └── webview2/                 # 内蔵ブラウザのポータブルプロファイル（noteログイン維持）
```

> 起動時は必ずトップフォルダ直下の `AIBlogGarden.exe` を実行してください（`app/versions/<version>/AIBlogGarden.exe` は直接起動しません）。

---

## アプリの自動アップデートと復旧

- **更新確認の設定**: 署名付きポータブル版では起動時に GitHub Releases（`ruminar/AIBlogGarden` の最新安定リリース）を自動確認します。**「⚙ 設定」→「5. アプリの自動アップデート」** で起動時確認のON/OFF切替および **「🔄 今すぐアプリの更新を確認」** による手動確認ができます。
- **更新の安全性**:
  1. `update-manifest.json` の **RSA-PSS / SHA-256 署名** を組み込み公開鍵で検証してからZIPをダウンロードします（ZIPサイズ・SHA-256・リダイレクト先URL・ZIP内パス安全性・ユーザーデータ混入も検証）。
  2. 新版を `app/versions/<新バージョン>/` へ展開し、読み取り専用 `--probe` モードで起動確認（`data/` への書き込み一切なし）を行います。
  3. 起動窓口 `AIBlogGarden.exe` に変更がある場合のみバックアップ付きで原子的に差し替え、`--verify-entry` で旧版・新版両方の起動可否を検証します。
  4. 失敗時は起動窓口と `installation.json` を旧版へ自動復旧し、旧版を起動します。正常更新後も直前バージョンと `app/update/previous-launcher.exe` を復旧用として保持します。
- **手動復旧手順**: 電源断などで起動窓口の差し替えが中断し、トップの `AIBlogGarden.exe` が起動できなくなった場合は、プロセス終了後に `app/update/previous-launcher.exe`（または `app/update/stage-*/launcher-backup.exe`）をトップフォルダの `AIBlogGarden.exe` へ復元してください。復旧時も `data/` はそのまま保持してください。

---

## Antigravity CLI (`agy`) のセットアップ

Google AI Pro サブスクリプション枠を利用するため、**Antigravity CLI（`agy`）** を使用します。

1. **Antigravity CLI のインストール（未導入の場合）**
   ```powershell
   irm https://antigravity.google/cli/install.ps1 | iex
   ```
2. **Google AI Pro アカウントでログイン**
   ```powershell
   agy login
   agy login --status
   agy usage
   ```
3. **アプリ内での接続・クォータ診断**
   - **「⚙ 設定」** → **「🔍 Antigravity CLI 接続・ログイン・クォータ診断」** からバージョン・ログイン状態・残りクォータを確認できます。

---

## 動作環境

- **OS**: Windows 10 / 11 (x64)
- **.NET ランタイム**: **.NET 10 Windows Desktop Runtime (x64)** が必要です（Framework-dependent 方式のため配布ZIPにランタイムは同梱しません）
- **WebView2 Runtime**: Windows 11 は標準搭載（Windows 10 で未導入の場合は Microsoft Edge WebView2 ランタイムが必要）
- **Antigravity CLI (`agy`)**: Google AI Pro サブスクリプション枠でのAI執筆・Nano Banana生成に必要

---

## ビルド・専用署名鍵の作成・配布ZIPの作成手順

### 1. 開発ビルド・テスト実行
```powershell
dotnet test AIBlogGarden.Tests/AIBlogGarden.Tests.csproj
dotnet run --project AIBlogGarden/AIBlogGarden.csproj
```

### 2. ローカルポータブルZIPビルド（未署名・Framework-dependent）
```powershell
.\build.ps1
```
現行バージョン（`0.1.0`）では以下の統一命名で出力されます。
- `dist\AIBlogGarden-0.1.0-win-x64.zip`（`AIBlogGarden-<version>-win-x64.zip` / Framework-dependent・ランタイム非同梱）
- `dist\AIBlogGarden-0.1.0-win-x64\`（`AIBlogGarden-<version>-win-x64\` / 既存の `data/` を保持したままバイナリのみ更新）

### 3. AIBlogGarden 専用署名鍵の作成（初回のみ）
他アプリの秘密鍵は流用せず、AIBlogGarden 専用の RSA-3072 証明書を Windows 証明書ストア（`CurrentUser\My`）へ作成します。秘密鍵や PFX はリポジトリに含めないでください。

```powershell
# 正式リリース用（オフライン復旧用にリポジトリ外へ暗号化PFXを控える場合）
$pw = Read-Host -AsSecureString "PFXバックアップ用パスワード"
.\scripts\new-signing-cert.ps1 -BackupPfxPath "D:\SecureBackup\AIBlogGarden-ReleaseSigning.pfx" -BackupPfxPassword $pw

# 更新試験用（正式用とは別鍵で作成）
.\scripts\new-signing-cert.ps1 -Test
```

### 4. 署名付き正式リリース / 更新試験ビルド
```powershell
# 正式リリースビルド（dist/release/<version>/ に ZIP・update-manifest.json・update-signatures.json を出力）
.\build.ps1 -Distribution Release -SigningCertificate <AIBlogGarden正式証明書のサムプリント>

# 鍵ローテーション時（旧鍵・新鍵の両方で署名、または次期公開鍵のみ事前登録）
.\build.ps1 -Distribution Release -SigningCertificate <旧サムプリント>,<新サムプリント>
.\build.ps1 -Distribution Release -SigningCertificate <現行サムプリント> -TrustedCertificate <次期サムプリント>

# 更新試験ビルド（公式とは別の試験用GitHubリポジトリを指定）
.\build.ps1 -Distribution Test -TestRepository <owner/test-repo> -TestVersion 0.0.0 -SigningCertificate <試験用サムプリント>
.\build.ps1 -Distribution Test -TestRepository <owner/test-repo> -TestVersion 0.1.0 -SigningCertificate <試験用サムプリント>
```

GitHub Releases 公開時は、`AIBlogGarden-<version>-win-x64.zip`、`update-manifest.json`、`update-signatures.json` の 3 点を同じリリースへ添付して公開してください。

---

## ライセンス

[LICENSE](LICENSE) を参照してください。
