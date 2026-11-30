# Hyperion

**日本語** | [English](README.en.md)

> One Hub. Every AI CLI. Always On.
>
> 複数の AI CLI を束ねる、VPS 常駐の自律開発ハブ。

VPS 上の複数の AI CLI（`antigravity`、`claude`、`codex`、`copilot`、`opencode`、`dsh` など）とローカル LLM を、SSH なしで Web / PWA から使い分けるためのセルフホスト型ツールです。契約済みの CLI サブスクリプションをそのまま PC やスマートフォンのブラウザから使えるので、API の従量課金を別に払う必要がありません。

- 公開サイト：https://ai.0101.click
- 設計ノート：[architecture.html](https://ai.0101.click/architecture.html)

> 🚧 Hyperion は今も改善を続けているプロジェクトです。バグや設計の誤り、足りないところもまだあります。気づいた点や改善案は [Issue](https://github.com/riangone/Hyperion/issues) で教えてください。

## 主な機能

- **複数 CLI の使い分け**：同じサーバー上の AI CLI を自由に切り替えられます。出力はストリーミングで統一され、同時実行数の制御と、失敗時に次の AI へ自動で切り替える仕組み（`ResilientCliExecutor`）があります。1 つの会話の途中で別の AI に交代して作業を続けることもできます。
- **どの端末でも使える Web / PWA**：スマートフォン対応の画面（HTMX + Tailwind CSS + DaisyUI）。PWA としてインストールでき、Web Push（RFC 8291/8292）で返信完了やリマインダーを通知します。
- **セキュリティ**：Cookie 認証（BCrypt）、パスキー（WebAuthn / FIDO2）、メールによる 2 段階認証（任意）、Origin チェックによる CSRF 対策、ロール別の権限（管理者以外は AI が読み取り専用で動作）。
- **プロジェクトとファイル管理**：プロジェクト単位の会話と AI 設定、`AllowedRoots` で範囲を限定した Web ファイルマネージャー。
- **会話の圧縮と記憶**：長い会話の自動要約、長期記憶の自動整理と検索（オプションでローカルの埋め込みベクトル検索）。

## クイックスタート

### 必要なもの
- .NET 10 SDK
- `PATH` 上にインストール・ログイン済みの AI CLI が 1 つ以上（例：`antigravity`、`claude`、`codex`、`opencode`）

### 1. 設定
環境ごとの値は `appsettings.json` ではなく、`Hyperion/appsettings.Local.json`（git 管理外）か環境変数に書きます。
- `ConnectionStrings:DefaultConnection`：SQLite データベースのパス（既定：`Data Source=chat.db`）
- `Fido2:RPID` と `Fido2:Origins`：パスキーログインに使うドメイン
- `FileManager:AllowedRoots`：Web ファイルマネージャーで開けるディレクトリ
- `WebPush:VapidPublicKey` / `VapidPrivateKey` / `VapidSubject`：Web Push 用の VAPID 鍵（任意）

### 2. データベース
起動時に EF Core のマイグレーションが自動で適用されます。テーブル定義だけ（データなし）の SQLite スキーマは [`docs/schema.sql`](docs/schema.sql) にあります。

### 3. ビルドと起動
```bash
dotnet build
dotnet test
dotnet run --project Hyperion
```
ブラウザで `http://localhost:5000` を開きます。
