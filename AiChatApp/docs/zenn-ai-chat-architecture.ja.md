---
title: "SSH なしで VPS 上の複数 AI CLI を Web・スマホから使う：AI Chat の設計と実装"
emoji: "🛰️"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "vps"]
published: false
---

:::message
中文版：`zenn-ai-chat-architecture.zh.md`／4 言語（日・中・韓・英）切替版：https://ai.0101.click/architecture.html
ソースコード：https://github.com/riangone/ai-chat
:::

## はじめに：なぜ API ではなく「VPS 上の複数 CLI」なのか

VPS には Antigravity（agy）、Claude Code、Codex、OpenCode、DeepSeek Harness（dsh）など、AI CLI が自然と増えていきます。ただ、使うたびに SSH でログインして CLI を選び直すのは面倒ですし、スマホからは実質使えません。

**AI Chat** はこの問題を解決するために作った、セルフホスト型の Web チャットです。出発点は次の 4 つです。

| 動機 | 内容 |
|---|---|
| SSH なしで使う | ブラウザから VPS 上の CLI をそのまま呼び出す |
| 複数 CLI を切り替える | 得意なモデルはタスクごとに違う。枠切れ時は別 CLI へ自動で切り替える |
| コストを抑える | 従量課金の API ではなく、契約済みサブスクや CLI の無料枠を使い切る |
| どこからでも使う | PWA なので Web・スマホ・PC で同じ画面。長い作業はサーバー側で完走させ、完了を Web Push で通知 |

バックエンドは ASP.NET Core 10（Minimal API）+ EF Core + SQLite、フロントエンドは HTMX + Tailwind CSS + DaisyUI です。中身は「CLI をサブプロセスとして起動し、標準入出力を中継する」だけなので、**Node.js・Python・Go など他の言語にも移植しやすい**構成です。

## 全体構成

```mermaid
flowchart LR
  subgraph Client["クライアント"]
    P["スマホ (PWA)"]
    W["PC ブラウザ"]
  end
  subgraph VPS["VPS"]
    C["Caddy (HTTPS)"]
    A["AI Chat<br/>ASP.NET Core 10"]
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
```

- エンドポイントは 12 モジュール（認証・チャット・記憶・スキル・CLI・プロジェクト・ToDo・メモ・ファイル・通知・添付・入力履歴）。
- 応答は SSE でストリーミング。画面を閉じても続く「バックグラウンド実行」もあり、完了すると Web Push が届きます。

## 対応プロバイダー

| 種類 | プロバイダー | 備考 |
|---|---|---|
| CLI | `antigravity`（agy） | 既定。`antigravity models` でモデル一覧を自動取得 |
| CLI | `claude` / `claudecode` | Claude Code |
| CLI | `codex` | OpenAI Codex CLI |
| CLI | `opencode` | **無料モデルあり**（既定 `opencode/deepseek-v4.1-flash-free`） |
| CLI | `dsh` | DeepSeek Harness。`dsh --profile headless --json` |
| CLI | `copilot` | GitHub Copilot CLI |
| HTTP | `deepseek` | DeepSeek API 直結（SSE） |
| HTTP | `lmstudio` / `llamacpp` | ローカルモデル（OpenAI 互換 `/v1/chat/completions`） |

DeepSeek は **dsh CLI・DeepSeek API・OpenCode の無料モデル** の 3 通りで使えます。

CLI ごとの違い（引数、stdin か引数か、JSON 出力の形式）は `IProviderAdapter` と `ICliOutputParser` に閉じ込めています。引数列は `ProviderAdapterGoldenTests` でバイト単位に固定しているので、意図しない変更はテストで気付けます。

## コア設計 1：同じチャットの途中でプロバイダーを乗り換える

1 つのチャット（タスク）の途中でも、CLI・API・モデルを自由に切り替えて作業を続けられます。

これができるのは、**会話履歴を CLI 側のセッションではなくアプリの DB に持っている**からです。各 CLI はリクエストごとに新しいプロセスとして起動し、プロンプトには DB から組み立てた履歴・長期記憶・プロジェクト設定を毎回注入します。どの CLI に替えても同じ文脈を受け取れます。

```mermaid
sequenceDiagram
  participant U as ユーザー
  participant A as AI Chat
  participant DB as SQLite
  U->>A: 依頼（antigravity）
  A->>DB: 履歴を読む
  A->>A: antigravity を起動して応答
  A->>DB: 応答を保存
  U->>A: 続きを依頼（codex に切り替え）
  A->>DB: 同じ履歴を読む
  A->>A: codex を起動して続きを応答
```

長い会話は `ConversationCompactionService` が「引き継ぎメモ」形式（Goal / Constraints / Decisions / Tried / Current state / Open items）に要約するので、乗り換え先のモデルにもこれまでの経緯が伝わります。

## コア設計 2：自動フォールバック

```mermaid
flowchart LR
  AG[antigravity] -->|失敗・枠切れ| CL[claude] --> CX[codex] --> OC[opencode] --> DS[dsh]
```

- `ResilientCliExecutor` が失敗を数え、`FailureThreshold`（3 回）を超えたか、クォータ切れを検知したプロバイダーを一定時間クールダウンします（通常 300 秒、枠切れ 900 秒）。
- 順序は `AiSettings:Resilience:FallbackChain`（既定 `antigravity → claude → codex → opencode → dsh`）。降格したことは応答の先頭に表示されます。
- Antigravity では 429 / `RESOURCE_EXHAUSTED` を検知すると、**モデル単位で**別モデルに切り替えます。
- opencode のように無出力のまま止まることがある CLI 向けに、無出力ウォッチドッグ（`FirstOutputTimeoutSeconds`、opencode は 180 秒）があります。

フォールバックも「コア設計 1」と同じ仕組みで動くので、降格先の CLI もそれまでの文脈をそのまま引き継ぎます。

## コア設計 3：プロセス管理

- 全プロバイダーはシングルショット（1 リクエスト 1 プロセス）。
- 同時実行は `MaxConcurrentProcesses` で上限を設け、バックグラウンド処理には別枠（`MaxConcurrentBackgroundProcesses`）を用意しています。
- 非管理者のリクエストには `ExecutionProfile.ReadOnly` を必ず付けます。権限の分離は正規表現でのチェックではなく、この実行プロファイルで行っています。

## コア設計 4：記憶とアシスタント機能

- **長期記憶**：`memory/user_{id}/*.md` が正本、DB の `LongTermMemories` は検索用のミラーです。SQLite FTS5（trigram）に、任意でベクトル検索（ローカルの埋め込みサーバー）を加え、RRF で順位を融合します。「先週」「2026-10」のような時間の表現も解釈します。
- **自動統合**：応答のあと、記憶すべき事実を抽出し、似た既存の記憶とマージします（裏付け回数 `EvidenceCount` を加算）。
- **アシスタント操作**：応答に含まれる `<tool_call>` から ToDo 作成・メモ保存・記憶保存を実行します。期限付き ToDo は `ReminderService` が Web Push で通知します。

## VPS に置くと何ができるか

### 自分専用の個人アシスタント

長期記憶・ToDo・メモ・リマインダー・Web Push がそろっているので、OpenAI の dots や Meta の Muse のような「自分を覚えていて、いつでも呼び出せるアシスタント」を自前で持てます。データはすべて自分の VPS に残ります。

### AI に開発・デプロイ・公開・保守を任せる

管理者として使えば、CLI は VPS 上のプロジェクトディレクトリでコードを書き、ビルド・テストし、systemd と Caddy で公開するところまで実行できます。

```mermaid
flowchart LR
  M["スマホから指示"] --> A["AI Chat"] --> C["CLI がコードを書く<br/>ビルド・テスト"]
  C --> S["systemd + Caddy で公開"]
  S --> O["監視"]
  O -->|異常| E["メール通知"]
  E -->|修正を依頼| M
```

この VPS では、本サイト（0101.click）を含む複数の Web アプリ・サービスがこの流れで開発・デプロイ・保守されています。

## 通知

- アプリ内：**Web Push**（応答完了・リマインダー）。VAPID 鍵は `appsettings.Local.json` に置きます。
- VPS 運用側：監視とバックアップの**メール通知**。
- Slack / LINE / Telegram などの SNS 連携は、現時点ではありません。

## セキュリティ

- Cookie 認証 + BCrypt、Passkey（FIDO2）。
- Origin / Referer を照合する CSRF ミドルウェア。
- ファイル操作は `SafePathResolver` で `FileManager:AllowedRoots` の内側に限定。
- 非管理者は読み取り専用の実行プロファイル。

## 弱み

- CLI の出力形式が変わると、パーサーの追従が必要です。
- サブスクの利用規約や CLI の無料枠は変わることがあります。
- 通知チャネルが Web Push とメールに限られます。
- 1 台の VPS + SQLite 前提なので、多人数での利用には向きません。

## まとめ

AI Chat は「VPS 上の CLI を、SSH なしで、どの端末からでも、安く使う」ための薄い中継層です。会話の文脈をアプリ側に持つことで、同じタスクの途中でも CLI を自由に乗り換えられ、枠切れ時の自動降格も自然に実現できます。さらに VPS に置けば、個人アシスタントとしても、サイトやサービスを AI に開発・運用させる基盤としても使えます。
