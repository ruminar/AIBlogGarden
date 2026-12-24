# 🌿 AIBlogGarden

[日本語](#日本語) | [English](#english)

[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-blue.svg)](LICENSE)
[![Platform: Windows x64](https://img.shields.io/badge/Platform-Windows%20x64-0078D6.svg)](#動作環境)
[![Runtime: .NET 10 Desktop](https://img.shields.io/badge/.NET-10%20Desktop%20Runtime-512BD4.svg)](#動作環境)

---

## 日本語

**AIBlogGarden** は、**.NET 10 / WPF** で構築された Windows x64 向けのポータブル AI ブログ記事制作・イラスト生成・投稿支援デスクトップアプリです。  
Google AI Pro サブスクリプション枠を利用する **Antigravity CLI（`agy`）** を標準バックエンドとして採用し、承認ゲート付き Nano Banana イラスト生成、note.com 編集画面への反映支援、署名検証・起動確認・自動復旧付きの **自動アップデート** に対応しています。

### 主な機能

1. **雑なメモから AI 執筆（Antigravity CLI サブスクリプション枠）**
   - 書きたい内容や箇条書きメモ、文体・目安文字数を指定するだけで、AI がタイトル・Markdown 本文・タグ・次回引き継ぎ用あらすじを執筆します。
   - 本文の一部選択リライト・全体リライトにも対応しています。
2. **AI によるイラスト内容＆挿入位置の提案**
   - 記事本文と連載設定をもとに、アイキャッチ・挿絵の最適な挿入位置（`{{ILLUSTRATION:id}}`）と具体的な作画指示プロンプトを AI が提案します。
3. **承認フロー付き Nano Banana イラスト生成（複数参考画像対応）**
   - 作画指示を確認・修正し、**「✅ 作画指示を承認する」** を押してから生成する安全な承認ゲートを備えています。
   - 既定では **Antigravity CLI（`agy`）内蔵の Nano Banana 画像生成** を Google AI Pro サブスクリプション枠で呼び出し、登録済みのキャラクターシート等の参考画像を複数枚渡せます。
   - 生成されたイラストは履歴（`v1`, `v2`, ...）として保持され、個別に再生成・バージョン切替・ローカル画像への差し替えが可能です。
4. **本文＋イラスト統合プレビュー＆アプリ不要のローカル保存**
   - 内蔵 WebView2（仮想ホストマッピング方式・サイズ制限なし）で完成プレビューを確認できます。
   - 保存時に標準 Markdown（`article.md`）と単体 HTML（`preview.html`）を自動出力するため、アプリがなくても記事と画像をそのまま活用できます。
5. **note.com 投稿支援（公開は人間が実施）**
   - 内蔵ブラウザ（ログイン状態もポータブル保存）で note.com 編集画面を開き、タイトル・本文（`{{ILLUSTRATION:id}}` マーカー維持、引用・箇条書き等に対応）を反映できます。
   - イラストコピー時に WebView2 標準検索で対応マーカーをハイライト表示し、対応するキャプションも別欄へ表示します（クリップボードは上書きしません）。
   - **「✅ 投稿前確認」** で編集画面内の未置換マーカー残存を読み取り専用で確認できます。**公開・下書き保存ボタンの自動押下は行いません。**
6. **連載記事対応（世界観・キャラクター・過去記事の引き継ぎ）**
   - 連載プロジェクトごとに「世界観・舞台設定」「文体・イラスト共通テイスト」「登場キャラクター設定」「連載共通の参考画像」を管理できます。
7. **パネルの幅調整（記憶・復元）**
   - 記事一覧サイドバーや note 投稿支援の補助欄、各画面の左右仕切りをドラッグまたはキーボード（Tab＋左右矢印キー）で幅調整できます。変更した幅は `data/config/settings.json` に保存され、次回起動時に復元されます。
8. **厳格なサブスクリプション枠保護 & 専用 CLI 作業領域**
   - **無断で従量課金 API へ切り替えません。** 未ログイン・クォータ上限・エラー時もエラー停止し、子プロセス環境から API キー環境変数を除外します。
   - `agy` の作業ディレクトリは常に `data/cli-workspace/<job>/` に限定されます。
9. **署名検証・起動確認・自動復旧付きの自動アップデート**
   - GitHub Releases から最新版の署名済みマニフェスト（RSA-PSS / SHA-256）とポータブル ZIP を取得・検証して安全に更新します。
   - 読み取り専用 `--probe` 起動確認や起動窓口差し替えに失敗した場合は自動で旧バージョンへ復旧します。**`data/` 配下の記事・イラスト・設定・認証情報・WebView2 データは一切消失しません。**

### クイックスタート

1. [GitHub Releases](https://github.com/ruminar/AIBlogGarden/releases) から最新の `AIBlogGarden-0.1.1-win-x64.zip` をダウンロードし、任意のフォルダへ展開します（インストーラー不要）。
2. トップフォルダ直下の **`AIBlogGarden.exe`** を実行します（`app/versions/<version>/AIBlogGarden.exe` は直接起動しないでください）。
3. Antigravity CLI（`agy`）を未導入の場合は以下でセットアップします。
   ```powershell
   irm https://antigravity.google/cli/install.ps1 | iex
   agy login
   agy login --status
   ```
4. アプリ内の **「⚙ 設定」→「🔍 Antigravity CLI 接続・ログイン・クォータ診断」** で動作を確認できます。

### 動作環境

- **OS**: Windows 10 / 11 (x64)
- **.NET ランタイム**: **.NET 10 Windows Desktop Runtime (x64)** が必要です（Framework-dependent 方式のため配布 ZIP に .NET ランタイムは同梱しません）
- **WebView2 Runtime**: Windows 11 は標準搭載（Windows 10 で未導入の場合は Microsoft Edge WebView2 Runtime が必要）
- **Antigravity CLI (`agy`)**: Google AI Pro サブスクリプション枠での AI 執筆・Nano Banana 画像生成に必要

### ポータブルディレクトリ構成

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
    │   ├── settings.json         # アプリ設定（パネル幅・自動更新確認のON/OFF含む、秘密情報は含まない）
    │   └── secrets.dat           # DPAPI暗号化済みの認証情報（従量API利用時のみ生成）
    ├── cli-workspace/            # Antigravity CLI (agy) 専用の隔離作業領域
    ├── assets/                   # 参考画像・キャラクターシート
    ├── series/                   # 連載設定（世界観・キャラ設定）
    ├── articles/                 # 記事本文・Markdown・HTML・イラスト
    ├── logs/                     # エラーログ (crash.log)
    └── webview2/                 # 内蔵ブラウザのポータブルプロファイル
```

### アプリの自動アップデートと復旧

- **更新確認の設定**: 署名付き正式リリース版では起動時に GitHub Releases（`ruminar/AIBlogGarden` の最新安定リリース）を自動確認します。**「⚙ 設定」→「5. アプリの自動アップデート」** で起動時確認の ON/OFF 切替や手動確認ができます。
- **手動復旧手順**: 電源断などで起動窓口の差し替えが中断した場合は、プロセス終了後に `app/update/previous-launcher.exe`（または `app/update/stage-*/launcher-backup.exe`）をトップフォルダの `AIBlogGarden.exe` へ復元してください。復旧時も `data/` はそのまま保持してください。

### 開発・ビルド・署名手順

```powershell
# テスト実行
dotnet test AIBlogGarden.Tests/AIBlogGarden.Tests.csproj -m:1
dotnet test AIBlogGarden.Update.Tests/AIBlogGarden.Update.Tests.csproj -m:1

# ローカルポータブルビルド（未署名・Framework-dependent）
# 出力: dist\AIBlogGarden-0.1.1-win-x64.zip / dist\AIBlogGarden-0.1.1-win-x64\（既存 data/ は保持）
.\build.ps1

# AIBlogGarden 専用署名証明書の作成（初回のみ・秘密鍵やPFXはリポジトリへ含めない）
.\scripts\new-signing-cert.ps1

# 署名付き正式リリースビルド（dist\release\0.1.1\ に ZIP・update-manifest.json・update-signatures.json を出力）
.\build.ps1 -Distribution Release -SigningCertificate <AIBlogGarden正式証明書のサムプリント>
```

GitHub Releases 公開時は、`AIBlogGarden-<version>-win-x64.zip`、`update-manifest.json`、`update-signatures.json` の 3 点を同じリリースへ添付してください（タグ例: `0.1.1`）。

---

## English

**AIBlogGarden** is a portable Windows x64 desktop application built with **.NET 10 / WPF** for AI-assisted blog drafting, illustration generation, and publishing support.  
It uses **Antigravity CLI (`agy`)** by default so you can write articles and generate Nano Banana illustrations within your Google AI Pro subscription quota—without silently falling back to pay-as-you-go APIs—and includes signed, rollback-capable **automatic updates**.

### Key Features

1. **AI Blog Drafting via Antigravity CLI (`agy`)**
   - Turn rough notes into structured blog articles (title, Markdown body, tags, and episode summary) with support for full or selection-based rewrites.
2. **AI Illustration Proposals & Approval-Gated Nano Banana Generation**
   - Suggests illustration slots and placement markers (`{{ILLUSTRATION:id}}`) based on your draft and series bible.
   - Requires explicit user approval before generating images via Antigravity CLI's built-in Nano Banana generator, supporting multiple reusable reference images (character sheets, style guides) and version history (`v1`, `v2`, ...).
3. **Standalone Local Storage & Integrated Preview**
   - Renders full article + illustration previews in an embedded WebView2 (virtual host mapping, no HTML size limit) and exports standalone `article.md` and `preview.html` files usable without the app.
4. **note.com Publishing Assistant (Human-in-the-Loop)**
   - Embeds note.com in a portable WebView2 browser profile, reflects title and body while keeping `{{ILLUSTRATION:id}}` markers, highlights matching markers via WebView2 Find on image copy, displays the matching caption in a copyable box without overwriting the clipboard, and provides a read-only **Pre-Publish Check** to detect any remaining markers. **Publishing is always performed manually by the user.**
5. **Series Continuity**
   - Manage world-building notes, character profiles, tone/style guidelines, shared reference assets, and past episode summaries per series.
6. **Resizable Split Panels**
   - Drag or keyboard-adjust panel dividers across views; widths are saved per view in `data/config/settings.json` and restored on next launch.
7. **Strict Subscription Protection & Isolated CLI Workspace**
   - Never silently falls back to pay-as-you-go APIs on auth/quota/runtime errors. `agy` always executes inside an isolated `data/cli-workspace/<job>/` directory.
8. **Signed Auto-Updates with Probe & Automatic Rollback**
   - Verifies RSA-PSS / SHA-256 signed `update-manifest.json` and ZIP integrity from GitHub Releases, validates the new build in read-only `--probe` mode before switching, automatically rolls back on failure, and never touches `data/`.

### Requirements

- **OS**: Windows 10 / 11 (x64)
- **.NET Runtime**: **.NET 10 Windows Desktop Runtime (x64)** (framework-dependent distribution; .NET runtime is not bundled)
- **WebView2 Runtime**: Pre-installed on Windows 11 (Microsoft Edge WebView2 Runtime required on Windows 10)
- **Antigravity CLI (`agy`)**: Required for subscription-backed AI drafting and Nano Banana image generation

### Quick Start

1. Download `AIBlogGarden-0.1.1-win-x64.zip` from [GitHub Releases](https://github.com/ruminar/AIBlogGarden/releases) and extract it to any folder (no installer required).
2. Run **`AIBlogGarden.exe`** in the top-level extracted folder (do not launch `app/versions/<version>/AIBlogGarden.exe` directly).
3. Install and sign in to Antigravity CLI (`agy`) if not already configured:
   ```powershell
   irm https://antigravity.google/cli/install.ps1 | iex
   agy login
   agy login --status
   ```
4. All user data—articles, illustrations, reference sheets, settings, DPAPI-encrypted optional API credentials, and WebView2 login state—lives under `data/` so you can move the folder anywhere safely.

### Building from Source

```powershell
# Run tests
dotnet test AIBlogGarden.Tests/AIBlogGarden.Tests.csproj -m:1
dotnet test AIBlogGarden.Update.Tests/AIBlogGarden.Update.Tests.csproj -m:1

# Local unsigned portable build (framework-dependent)
.\build.ps1

# Create a dedicated signing certificate (first time only; never commit private keys/PFX)
.\scripts\new-signing-cert.ps1

# Signed release build (outputs ZIP, update-manifest.json, and update-signatures.json under dist\release\0.1.1\)
.\build.ps1 -Distribution Release -SigningCertificate <Thumbprint>
```

---

## License / ライセンス

Licensed under the **GNU General Public License v3.0 only (`GPL-3.0-only`)**.  
本ソフトウェアは **GNU General Public License v3.0 only (`GPL-3.0-only`)** のもとで公開されています。詳細は [LICENSE](LICENSE) を参照してください。
