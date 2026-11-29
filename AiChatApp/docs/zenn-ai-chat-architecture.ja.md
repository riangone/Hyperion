---
title: "VPS 常駐の自律 AI 開発基盤「Hyperion」の設計と実装"
emoji: "🛰️"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "vps"]
published: false
---

:::message
中文版：`zenn-ai-chat-architecture.zh.md` ／ 4 言語版：https://ai.0101.click/architecture.html
リポジトリ：https://github.com/riangone/ai-chat
:::

## コアコンセプト

> **One Hub. Every AI CLI. Always On.**
> 複数の AI CLI を束ねる、VPS 常駐の自律開発ハブ。

**VPS を「自分専用の自律 AI 開発・運用ハブ」にする。** Web やスマホから、複数の AI CLI とモデルを最小コストで使い分けます（目指すのは個人版の OpenAI dots / Meta Muse）。

- **1. SSH 不要・どこからでも**：ブラウザ / PWA だけで操作。画面を閉じても処理は続き、完了すると Web Push で届きます。
- **2. コストを抑える**：サブスク CLI の枠・無料モデル・API・ローカル LLM を同じチャットで切り替え。枠が切れたら自動でフォールバックします。
- **3. 開発から運用まで任せる**：AI が VPS 上のコードを直接編集し、テスト・ビルド・公開まで実行します。
- **4. 軽量・データは手元に**：ASP.NET Core 10 + SQLite の単一プロセス。データはすべて自分の VPS に残ります。

## 1. 全体構成

個人利用が前提なので、マイクロサービスやメッセージキューは使わず、**ASP.NET Core 10 Minimal API + EF Core / SQLite + HTMX** の単一プロセスで構成しています。HTTPS は前段に置いた Caddy が処理します。中身は「Web ゲートウェイ + CLI 子プロセス + SSE + SQLite」だけなので、Go や Python など他の言語にも移植できます。

```mermaid
flowchart LR
  subgraph Client["クライアント"]
    P["スマホ (PWA)<br/>Passkey / Web Push"]
    W["PC ブラウザ<br/>マルチセッション"]
    M["メール<br/>監視・バックアップ"]
  end
  subgraph VPS["VPS"]
    C["Caddy (HTTPS)"]
    A["Hyperion<br/>ASP.NET Core 10"]
    D[("SQLite<br/>会話・記憶・ToDo")]
    subgraph CLI["CLI（サブプロセス）"]
      AG["antigravity / agy"]
      CL["claude"]
      CX["codex"]
      OC["opencode"]
      DS["dsh"]
      CP["copilot"]
    end
  end
  subgraph HTTP["HTTP API"]
    DK["DeepSeek API"]
    LM["LM Studio / llama.cpp"]
  end
  P & W -->|HTTPS / SSE| C --> A
  A --> D
  A --> CLI
  A --> HTTP
  A -.->|Web Push| P
  VPS -.->|監視・バックアップ| M
```

## 2. 対応プロバイダー

**CLI（サブスク枠・無料枠）**

- `antigravity`（agy） — 既定。モデル一覧を自動取得し、枠切れ時は別モデルで再試行
- `claude` — Claude Code（サブスク枠）
- `codex` — OpenAI Codex CLI（サブスク枠）
- `opencode` — **無料モデルあり**（既定は `deepseek-v4.1-flash-free`）
- `dsh` — DeepSeek Harness（headless モード）
- `copilot` — GitHub Copilot CLI

**HTTP API / ローカル LLM**

- `deepseek` — DeepSeek API に直接接続（SSE）
- `lmstudio` / `llamacpp` — ローカル LLM（OpenAI 互換・費用なし）

DeepSeek は dsh・API・OpenCode の無料モデルの 3 通りで使えます。CLI ごとの違いは `IProviderAdapter` / `ICliOutputParser` に閉じ込め、引数はゴールデンテストで固定しています。

## 3. コア設計

### 3.1 チャットの途中でプロバイダーを替える

会話履歴は CLI ではなく**アプリの DB** に保存しています。CLI はリクエストごとに新しく起動し、そのたびに DB から履歴・長期記憶・プロジェクト設定を渡すので、途中で別の CLI に替えても文脈が途切れません。長い会話は引き継ぎメモ形式に自動で要約されます。

```mermaid
sequenceDiagram
  participant U as ユーザー
  participant A as Hyperion
  participant DB as SQLite
  U->>A: 依頼（antigravity）
  A->>DB: 履歴を取得
  A->>A: antigravity 実行 → 応答
  A->>DB: 応答を保存
  U->>A: 続きを依頼（codex に切替）
  A->>DB: 同じ履歴を取得
  A->>A: codex 実行 → 文脈を引き継ぎ応答
```

### 3.2 自動フォールバック

```mermaid
flowchart LR
  AG[antigravity] -->|失敗・枠切れ| CL[claude] --> CX[codex] --> OC[opencode] --> DS[dsh]
```

- 3 回続けて失敗するか枠切れを検知すると、そのプロバイダーをしばらく休ませ（通常 300 秒、枠切れ時 900 秒）、次のプロバイダーに回します。切り替えたことは応答の先頭に表示されます。
- Antigravity は 429 / `RESOURCE_EXHAUSTED` のとき、まず同じ CLI の別モデルに切り替えます。
- 出力がないまま止まる CLI 向けに、無出力ウォッチドッグ（opencode は 180 秒）を用意しています。

### 3.3 プロセス管理と権限

- 1 リクエストにつき 1 プロセス。同時実行は 6、バックグラウンドは 4 までに制限しています。事前起動（ウォームプール）に対応するのは Codex のみです。
- 管理者は書き込み可能な `Workspace`、それ以外は `ReadOnly` で CLI を起動します。権限は正規表現ではなく、この実行プロファイルで分けています。

### 3.4 記憶とアシスタント

- 長期記憶は `memory/user_{id}/*.md` が正本です。SQLite FTS5 とベクトル検索を RRF で組み合わせて検索し、応答のたびに新しい事実を抽出・統合します。
- 応答中の `<tool_call>` から ToDo・メモ・記憶を登録し、期限が来たら Web Push でリマインドします。

### 3.5 応答を途中で切らない

AI が自分で再起動を実行して応答が消えたり、「実行中です」だけで終わったりしないよう、4 つの仕組みで防いでいます。

- **遅延再起動**：`restart.sh` はフラグを置くだけ。進行中の応答がすべて終わってから再起動します。
- **中断の明示**：停止時は途中までの応答に「中断」の注記を付けて保存し、Web Push で知らせます。
- **完了ルール**：「途中報告で終わらない」「再起動後は待たない」ことをプロンプトで指示します。
- **自動続行**：短い途中報告だけで終わった場合は、1 回だけ自動で続きを依頼します。

## 4. VPS での自律運用

管理者として使えば、スマホから指示するだけで AI が VPS 上でコードを書き、テスト・ビルドして、systemd + Caddy で公開まで行います。本サイト（0101.click）もこの流れで開発・運用しています。長期記憶・ToDo・リマインダーもあるので、普段使いの個人アシスタントにもなります。

```mermaid
flowchart LR
  M["スマホから指示"] --> A["Hyperion"] --> C["実装・テスト"] --> S["systemd + Caddy 公開"] --> O["監視"]
  O -->|異常| E["メール通知"] -->|修正指示| M
```

## 5. 通知とセキュリティ

- **通知**：アプリは Web Push（応答完了・リマインダー）、VPS の監視とバックアップはメール。SNS 連携は今のところありません。
- **認証**：Cookie + BCrypt、Passkey（WebAuthn）。Origin を照合する CSRF 対策。
- **権限**：ファイル操作は許可したディレクトリ内に限定し、非管理者は読み取り専用。
- **秘密情報**：本番 DB や鍵はリポジトリの外に置くため、OSS として公開しても漏れません。

## 6. 強みとトレードオフ

**✅ 強み**

- サブスク枠・無料モデル・ローカル LLM で API 費用を抑えられる
- SSH 不要で、スマホだけで完結する
- 特定のモデルやベンダーに縛られない
- VPS 上のコードを直接扱えるので、開発・運用まで任せられる
- 単一プロセス + SQLite なので、小さな VPS でも動き、移植もしやすい

**⚠️ トレードオフ**

- 毎回プロセスを起動するため、API 直結より応答開始が数秒遅い
- 上流 CLI の仕様が変わると Adapter の修正が必要
- 個人向けの CLI 枠が前提なので、多人数の商用運用には向かない
- VPS 1 台 + SQLite のため、水平スケールはできない

## 7. まとめ

Hyperion は、VPS と複数の AI CLI を持つ開発者が、API 費用を抑えながらスマホや PC から AI に開発・運用を任せるための軽量ハブです。会話の文脈をアプリ側で持つので、タスクの途中でも CLI を自由に乗り換えられます。
