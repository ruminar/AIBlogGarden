# 🌿 AIBlogGarden

**.NET 10 / WPF** で構築された、AI支援ブログ記事制作・イラスト生成・投稿支援ポータブルデスクトップアプリです。  
Google AI Pro サブスクリプション枠を利用する **Antigravity CLI（`agy`）** を標準バックエンドとして採用し、ZIPを展開するだけで Windows x64 環境でポータブル実行できます。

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
   - 内蔵 WebView2 で note 風の完成プレビューを確認できます。
   - 保存時に標準 Markdown（`article.md`、画像は `![caption](images/...)` リンク）と単体HTML（`preview.html`）を自動出力するため、アプリがなくても記事と画像をそのまま活用できます。
6. **note.com 編集画面への反映支援（公開は人間が実施）**
   - 内蔵ブラウザ（ログイン状態もポータブル保存）で note.com の記事編集画面を開き、ボタン1つでタイトル・本文・イラストを自動反映します。
   - **公開・下書き保存ボタンの自動押下は行いません**。最終確認と公開操作は人間が行います。
   - 手動貼り付け用の「タイトルコピー」「本文コピー」「イラスト画像クリップボードコピー」補助も備えています。
7. **連載記事対応（世界観・キャラクター・過去記事の引き継ぎ）**
   - 連載プロジェクトごとに「世界観・舞台設定」「文体・イラスト共通テイスト」「登場キャラクター設定」「連載共通の参考画像」を管理できます。
   - 新しい話を執筆する際、これらと過去記事のあらすじ・重要イベントが自動的にAIへ引き継がれます。
8. **厳格なサブスクリプション枠保護 & 専用CLI作業領域**
   - **無断で従量課金APIへ切り替えません**: Antigravity CLI 選択時に未ログイン・クォータ上限・エラーが発生してもエラーとして停止し、従量課金APIキーへの自動フォールバックは一切行いません。また、`agy` 実行時は子プロセス環境から `GEMINI_API_KEY` / `GOOGLE_API_KEY` / `NANOBANANA_API_KEY` を除外してサブスクリプション認証のみを利用します。
   - **専用CLI作業領域**: `agy` の作業ディレクトリは常にアプリ配下の専用フォルダ（`data/cli-workspace/<job>/`）に限定されます。テキスト執筆時は `--sandbox` およびセッション限定設定（`allowNonWorkspaceAccess: false`）で厳格に隔離されます。
   - 従量課金APIを明示的に選択した場合のAPIキーは **Windows DPAPI（CurrentUserスコープ）** で暗号化し `data/config/secrets.dat` に保管します。

---

## ポータブルディレクトリ構成

すべてのデータはアプリの配置フォルダ配下（`data/`）に相対パスで保存されます。フォルダごと移動・リネームしてもそのまま利用できます。

```text
AIBlogGarden/
├── AIBlogGarden.exe
├── ... (アプリ依存DLL一式 / .NETランタイム非同梱)
└── data/
    ├── config/
    │   ├── settings.json         # アプリ設定（秘密情報は含まない）
    │   └── secrets.dat           # DPAPI暗号化済みの認証情報（従量API利用時のみ生成）
    ├── cli-workspace/            # Antigravity CLI (agy) 専用の隔離作業領域（ジョブ終了後に自動掃除）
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
    └── webview2/                 # 内蔵ブラウザのポータブルプロファイル（noteログイン維持）
```

---

## Antigravity CLI (`agy`) のセットアップ・呼び出し仕様

Google AI Pro サブスクリプション枠を利用するため、**Antigravity CLI（`agy`）** を使用します。

1. **Antigravity CLI のインストール（未導入の場合）**
   ```powershell
   irm https://antigravity.google/cli/install.ps1 | iex
   ```
   既定の配置先 `%LOCALAPPDATA%\agy\bin\agy.exe` および `PATH` からアプリが自動検出します。
2. **Google AI Pro アカウントでログイン**
   ```powershell
   agy login
   agy login --status
   agy usage
   ```
3. **アプリ内での接続・クォータ診断**
   - AIBlogGarden を起動し、右上の **「⚙ 設定」** → **「🔍 Antigravity CLI 接続・ログイン・クォータ診断」** をクリックすると、`agy --version` / `agy login --status` / `agy usage` / `agy models` を一括確認できます。
4. **非対話型（ヘッドレス）実行の仕組み**
   - テキスト執筆・リライト・イラスト提案・あらすじ抽出:  
     `agy --input-format stream-json --output-format stream-json --disable-slash-commands --print-timeout <秒>s --json-schema <スキーマ> --settings <隔離設定> --sandbox`  
     UTF-8（BOMなし）の NDJSON `{"event":"user","message":{"content":"..."}}` を標準入力から送信し、終端 `result` イベントの `structured_output` / `response` を解析します。
   - Nano Banana 画像生成（複数参考画像対応）:  
     専用ジョブフォルダ（`data/cli-workspace/nanobanana_<id>/refs/`）へ選択済みの参考画像一式を配置し、`agy` の内蔵 `image-generator` サブエージェント / `generate_image`（Nano Banana）でイラストを生成して記事の `images/` フォルダへ保存します。

---

## 動作環境

- **OS**: Windows 10 / 11 (x64)
- **.NET ランタイム**: **.NET 10 Desktop Runtime (x64)** が必要です（Framework-dependent 方式のため配布ZIPにランタイムは同梱しません）
- **WebView2 Runtime**: Windows 11 は標準搭載（Windows 10 で未導入の場合は Microsoft Edge WebView2 ランタイムが必要）
- **Antigravity CLI (`agy`)**: Google AI Pro サブスクリプション枠でのAI執筆・Nano Banana生成に必要

---

## ビルドおよび配布用ZIPの作成手順

### 開発環境要件
- .NET 10 SDK（または .NET 10 ターゲットをビルド可能な .NET SDK）
- Windows x64 環境

### 1. 開発ビルド・テスト実行
```powershell
dotnet test AIBlogGarden.Tests/AIBlogGarden.Tests.csproj
dotnet run --project AIBlogGarden/AIBlogGarden.csproj
```

### 2. ポータブル配布用ZIPの自動作成（Framework-dependent / Windows x64）
同梱の PowerShell スクリプトを実行すると、テスト実行 → Framework-dependent（ランタイム非同梱）`win-x64` パブリッシュ → 不要な開発用 `data/` 除外 → ZIP化・SHA256生成まで一括で行います。

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\build-portable.ps1
```

生成物：
- `dist\AIBlogGarden-1.0.0-win-x64-portable\`（展開済みポータブルフォルダ）
- `dist\AIBlogGarden-1.0.0-win-x64-portable.zip`（配布用ZIPアーカイブ・約1MB）
- `dist\AIBlogGarden-1.0.0-win-x64-portable.zip.sha256.txt`（SHA256チェックサム）

### 3. 手動で `dotnet publish` する場合
```powershell
dotnet publish AIBlogGarden/AIBlogGarden.csproj `
  -c Release `
  -r win-x64 `
  --self-contained false `
  -p:PublishSingleFile=false `
  -p:DebugType=none `
  -o dist/AIBlogGarden-win-x64-portable
```

---

## ライセンス

[LICENSE](LICENSE) を参照してください。
