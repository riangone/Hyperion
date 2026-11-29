---
title: "VPS 常駐の自律 AI 開発基盤「Hyperion」の設計と実装"
emoji: "🛰️"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "vps"]
published: false
---

:::message
中文版：`zenn-ai-chat-architecture.zh.md` ／ 4 言語切替版：https://ai.0101.click/architecture.html
リポジトリ：https://github.com/riangone/ai-chat
:::

## コアコンセプト

> **One Hub. Every AI CLI. Always On.**
> 複数の AI CLI を束ねる、VPS 常駐の自律開発ハブ。

VPS を**個人専用の自律 AI 開発・運用ハブ（個人版 OpenAI dots / Meta Muse）**とし、Web・スマホから最小コストで複数の AI CLI とモデルを操るための軽量基盤です。

| 柱 | アプローチ |
|---|---|
| **1. 脱 SSH・モバイル化** | Web / PWA で完結。画面を閉じてもサーバー側で完走し、Web Push で通知。 |
| **2. コストと枠の最適化** | サブスク CLI 枠・無料モデル・API・ローカル LLM を統合し、同一チャット内で切替＆自動降格。 |
| **3. 自律開発・運用** | VPS のワークスペース・ファイル管理・長期記憶を統合し、実装〜ビルド〜公開まで実行。 |
| **4. 軽量・データ主権** | ASP.NET Core 10 + SQLite + Caddy の単一プロセス。他言語へも移植しやすく、本番 DB は完全隔離。 |

## 全体構成

VPS 上の複数 CLI を毎回 SSH で切り替える手間と、API 従量課金のコストを解消するため、「Web ゲートウェイ + 子プロセス実行 + SSE + SQLite」の単純な構成にしています（Go / Rust / Python / Node.js への移植も容易）。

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

## 対応プロバイダー

| 種類 | プロバイダー | 特徴 |
|---|---|---|
| CLI | `antigravity` (agy) | 既定。モデル一覧を自動取得し、枠切れ時は別モデルで再試行 |
| CLI | `claude` | Claude Code（サブスク枠）。`--system-prompt` で注入 |
| CLI | `codex` | OpenAI Codex CLI（サブスク枠）。予熱プール対応 |
| CLI | `opencode` | **無料モデル対応**（`deepseek-v4.1-flash-free`、GLM、MiMo 等） |
| CLI | `dsh` | DeepSeek Harness（`--profile headless --json`） |
| CLI | `copilot` | GitHub Copilot CLI |
| HTTP | `deepseek` | DeepSeek API 直結（SSE・思考モード対応） |
| HTTP | `lmstudio` / `llamacpp` | ローカル LLM（OpenAI 互換 `/v1/chat/completions`・無料） |

※ DeepSeek は **dsh CLI / DeepSeek API / OpenCode 無料モデル** の 3 通りで利用可能。CLI ごとの差異は `IProviderAdapter` と `ICliOutputParser` に隠蔽し、ゴールデンテストで固定しています。

## コア設計

### 1. チャット途中でのプロバイダー切替

会話履歴を CLI 側ではなく **SQLite 側で一元管理**し、リクエストごとに履歴・長期記憶・プロジェクト設定を注入して CLI を起動します。そのため同一タスクの途中でも自由にモデルを乗り換えられます。長い会話は `ConversationCompactionService` が引き継ぎメモ形式に自動要約します。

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

### 2. 自動フォールバック

```mermaid
flowchart LR
  AG[antigravity] -->|失敗・枠切れ| CL[claude] --> CX[codex] --> OC[opencode] --> DS[dsh]
```

- `ResilientCliExecutor` が連続失敗（既定 3 回）や枠切れを検知し、一定時間クールダウン（通常 300 秒 / 枠切れ 900 秒）。
- Antigravity は 429 / `RESOURCE_EXHAUSTED` 時に**モデル単位**で切替。無出力で止まる CLI 向けにウォッチドッグ（opencode は 180 秒）も実装。

### 3. プロセス管理と権限分離

- **シングルショット実行**：1 リクエスト 1 プロセス。同時実行数を `MaxConcurrentProcesses`（6）/ バックグラウンド枠（4）で制限。Codex のみ予熱プール対応。
- **実行プロファイル**：管理者は `Workspace`（書込可）、非管理者は `ReadOnly` を強制適用。

### 4. 長期記憶とアシスタント機能

- **検索・統合**：`memory/user_{id}/*.md` を正本とし、SQLite FTS5 + ローカルベクトル検索を RRF で融合。応答後に事実を自動抽出・統合。
- **ツール実行**：応答内の `<tool_call>` で ToDo・メモ・記憶を操作し、期限は `ReminderService` が Web Push 通知。

### 5. 応答を途中で切らない 4 段対策

| 対策 | 仕組み |
|---|---|
| **遅延再起動** | `./restart.sh` はフラグを置くだけ。`DeferredRestartService` が応答完了を待ってから再起動。 |
| **中断の明示** | 停止時は `ShutdownCoordinator` が途中応答を注記付きで保存し Web Push 通知（障害扱いしない）。 |
| **完了ルール** | `completion.md` で「途中報告で終わらない」「restart 後は待たない」を指示。 |
| **自動続行** | 短い途中報告のみで終わった場合、`ProgressOnlyReplyDetector` が 1 回だけ自動で続きを依頼。 |

## VPS 自律運用とセキュリティ

管理者モードでは、スマホからの指示で AI がコード作成・テスト・ビルドから systemd + Caddy での公開（`0101.click` 等）まで実行します。

```mermaid
flowchart LR
  M["スマホから指示"] --> A["Hyperion"] --> C["実装・テスト"] --> S["systemd + Caddy 公開"] --> O["監視"]
  O -->|異常| E["メール通知"] -->|修正指示| M
```

- **通知**：アプリ内は Web Push、VPS 監視・バックアップはメール（SNS 連携なし）。
- **セキュリティ**：Cookie + BCrypt / Passkey（WebAuthn）、CSRF ミドルウェア、`SafePathResolver` によるルート制限、非管理者 ReadOnly。本番 DB と秘密情報はリポジトリ外に隔離。

## 強みとトレードオフ

| 観点 | 内容 |
|---|---|
| **強み** | サブスク・無料枠・ローカル LLM で低コスト／脱 SSH でスマホ完結／ベンダーロックイン回避／VPS 直結の自律運用／SQLite 単一プロセスで移植性高 |
| **弱み** | プロセス起動による数秒の初回遅延／上流 CLI 仕様変更への追従コスト／個人枠前提のため大規模マルチテナント不向き／単一ノード前提 |

## まとめ

Hyperion は、**VPS と複数 AI CLI（Antigravity / Claude / Codex / Copilot / OpenCode / DeepSeek / ローカル LLM）を持ち、API 費用を抑えながらスマホや PC から自律開発・個人アシスタント運用を行いたい開発者**向けの軽量ハブです。
