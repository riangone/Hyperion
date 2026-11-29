---
title: "VPS 常駐の自律 AI 開発基盤「Hyperion」の設計と実装"
emoji: "🛰️"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "vps"]
published: false
---

:::message
中文版：`zenn-ai-chat-architecture.zh.md`／4 言語（日・中・韓・英）切替版：https://ai.0101.click/architecture.html
ソースコード：https://github.com/riangone/ai-chat
:::

## コアコンセプト（設計理念）

> **One Hub. Every AI CLI. Always On.**
> 複数の AI CLI を束ねる、VPS 常駐の自律開発ハブ。

:::message
**「VPS を個人の全ライフサイクル自律型 AI 開発・運用ハブ（個人版 OpenAI dots / Meta Muse）とし、Web・モバイルから最小コストで複数の AI CLI・モデルを束ねて操る」**
:::

本プロジェクトの設計思想は、次の **4 つの柱（コア理念）** に集約されます。

| 柱（理念） | 課題と設計アプローチ |
|---|---|
| **1. 操作摩擦の解消<br/>（脱 SSH と全プラットフォーム・モバイル化）** | ターミナルや SSH 接続の縛りを解消。Web / PWA により、画面を閉じてもサーバー側で完走するバックグラウンド実行、SSE ストリーミング、中断保護、Web Push / メール通知を備え、スマホからでも安全に作業を継続可能。 |
| **2. コストと枠の最適化<br/>（複数 CLI 連携とシームレスな代替）** | 商用 API の従量課金は高額化しやすく、単一 CLI は枠切れ（Rate Limit）が起きやすい。契約済みサブスク（Claude Pro、Codex 等）、無料枠（OpenCode 無料モデル、Antigravity CLI）、按量課金 API（DeepSeek API）、ローカルモデルを束ね、**同一チャット内で自由にプロバイダーを切り替え、自動フォールバックで自律継続**。 |
| **3. 「QA チャット」から<br/>「自律型開発・運用パートナー」へ** | 隔離された対話にとどまらず、VPS ホスト環境への受控実行権限（Workspace / ReadOnly）、プロジェクト作業ディレクトリ、ファイル管理、長期記憶（FTS5 + Vector）を統合。コード生成・テスト・ビルドから systemd / Caddy による公開（0101.click 等）・保守まで自律的に完遂。 |
| **4. 設計哲学：軽量・独立・完全なデータ主権** | 過度な分散設計やメッセージキューを排し、ASP.NET Core 10 Minimal API + SQLite + Caddy の単一プロセス・低リソース消費で完結。他言語（Go、Rust、Python、Node.js）への移植性も高く、本番 DB や秘密情報はリポジトリ外に厳格隔離して完全なデータ主権を担保。 |

## はじめに：なぜ API ではなく「VPS 上の複数 CLI」なのか

VPS には Antigravity（agy）、Claude Code、Codex、GitHub Copilot、OpenCode、DeepSeek Harness（dsh）など、AI CLI が自然と増えていきます。ただ、使うたびに SSH でログインして CLI を選び直すのは面倒ですし、スマホからは実質使えません。

**Hyperion**（リポジトリ：`riangone/ai-chat`）はこの問題を解決するために作った、セルフホスト型の AI 統合実行環境です。

個人運用が前提なので、マイクロサービスやメッセージキューは使わず、ASP.NET Core 10（Minimal API）+ EF Core + SQLite、フロントエンドは HTMX + Tailwind CSS + DaisyUI の単一プロセス構成にしています。前段は Caddy が HTTPS を終端します。構造は「Web ゲートウェイ＋子プロセス実行＋SSE 配信＋SQLite」と単純なので、**Go・Node.js・Python・Rust など他の言語にも移植しやすい**構成です。

## 全体構成

```mermaid
flowchart LR
  subgraph Client["クライアント"]
    P["スマホ (PWA)<br/>Passkey / Web Push"]
    W["PC ブラウザ<br/>マルチセッション"]
    M["メール<br/>VPS 監視・バックアップ"]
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
  VPS -.->|監視・バックアップ通知| M
```

- エンドポイントは 12 モジュール（認証・チャット・記憶・スキル・CLI・プロジェクト・ToDo・メモ・ファイル・通知・添付・入力履歴）。
- 応答は SSE でストリーミング。画面を閉じても続く「バックグラウンド実行」もあり、完了すると Web Push が届きます。

## 対応プロバイダー

| 種類 | プロバイダー | 備考 |
|---|---|---|
| CLI | `antigravity`（agy） | 既定。`antigravity models` でモデル一覧を自動取得し、枠切れ時は別モデルで再試行 |
| CLI | `claude` / `claudecode` | Claude Code。サブスク枠を利用。システムプロンプトは `--system-prompt` で渡す |
| CLI | `codex` | OpenAI Codex CLI。サブスク枠を利用 |
| CLI | `opencode` | **無料モデルあり**（既定 `opencode/deepseek-v4.1-flash-free`。ほかに GLM、MiMo など） |
| CLI | `dsh` | DeepSeek Harness。`dsh --profile headless --json` |
| CLI | `copilot` | GitHub Copilot CLI |
| HTTP | `deepseek` | DeepSeek API 直結（SSE）。動的モデル取得・思考モード対応 |
| HTTP | `lmstudio` / `llamacpp` | ローカルモデル（OpenAI 互換 `/v1/chat/completions`）。完全ローカル・追加費用なし |

DeepSeek は **dsh CLI（公式 Harness の headless モード）・DeepSeek API（HTTP 直結・ストリーミング）・OpenCode の無料モデル** の 3 通りで使えます。前の 2 つは API キーが必要で、OpenCode は無料枠で動きます。

CLI ごとの違い（引数、stdin か引数か、JSON 出力の形式）は `IProviderAdapter` と `ICliOutputParser` に閉じ込めています。引数列は `ProviderAdapterGoldenTests` でバイト単位に固定しているので、意図しない変更はテストで気付けます。

## コア設計 1：同じチャットの途中でプロバイダーを乗り換える

1 つのチャット（タスク）の途中でも、CLI・API・モデルを自由に切り替えて作業を続けられます。

これができるのは、**会話履歴を CLI 側のセッションではなくアプリの DB に持っている**からです。各 CLI はリクエストごとに新しいプロセスとして起動し、プロンプトには DB から組み立てた履歴・長期記憶・プロジェクト設定を毎回注入します。どの CLI に替えても同じ文脈を受け取れます。

```mermaid
sequenceDiagram
  participant U as ユーザー
  participant A as Hyperion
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

- 全プロバイダーはシングルショット（1 リクエスト 1 プロセス）。stdin 型の CLI はプロンプトを stdin に書き込み、EOF で実行を始めます。
- 起動時に引数（システムプロンプトやモデル指定）が必要な Antigravity / Claude / OpenCode / dsh / Copilot は都度起動します。プロンプトとシステムプロンプトを両方 stdin で受け取れる Codex などだけ、次のリクエスト用のプロセスを予熱プールで先に起動しておきます。
- 同時実行は `MaxConcurrentProcesses`（設定値 6）で上限を設け、バックグラウンド処理には別枠（`MaxConcurrentBackgroundProcesses`、設定値 4）を用意しています。
- 権限は実行プロファイルで分けています。管理者は `ExecutionProfile.Workspace`（書き込み可）、それ以外は `ExecutionProfile.ReadOnly` を必ず付けます。正規表現でのチェックには頼りません。

## コア設計 4：記憶とアシスタント機能

- **長期記憶**：`memory/user_{id}/*.md` が正本、DB の `LongTermMemories` は検索用のミラーです。SQLite FTS5（trigram）に、任意でベクトル検索（ローカルの埋め込みサーバー）を加え、RRF で順位を融合します。「先週」「2026-10」のような時間の表現も解釈します。
- **自動統合**：応答のあと、記憶すべき事実を抽出し、似た既存の記憶とマージします（裏付け回数 `EvidenceCount` を加算）。
- **アシスタント操作**：応答に含まれる `<tool_call>` から ToDo 作成・メモ保存・記憶保存を実行します。期限付き ToDo は `ReminderService` が Web Push で通知します。

## コア設計 5：応答を途中で切らない

CLI に長い作業を任せると、「AI が自分で再起動を実行して応答ごと消える」「CLI が途中報告だけで終わる」といった切れ方が起きます。これを 4 段で防いでいます。

| 対策 | 仕組み |
|---|---|
| 遅延再起動 | `./restart.sh` はビルド後に `.restart-requested` を置くだけ。`DeferredRestartService` が進行中の応答がなくなるのを待って自分で終了し、systemd が起動し直します（確認 3 秒ごと、最長 30 分で強制）。AI が実行しても自分の応答は切れません |
| 中断の明示 | 停止時は `ShutdownCoordinator` が実行中の CLI を止め、途中までの応答を「中断されました」の注記付きで保存し、Web Push で通知します（保存は最大 20 秒待機）。停止による失敗は降格にもモデル障害にも数えません |
| 完了ルール | システムプロンプトに `completion.md` を注入し、「途中報告で終わらない」「restart.sh の後は待たずに終える」ことを指示します |
| 自動続行 | それでも「実行中です、お待ちください」のような短い途中報告（既定 200 文字以内）だけで終わった場合、`ProgressOnlyReplyDetector` が検知して 1 回だけ続きを依頼し、結果をつなげます |

## そのほかの主要機能

| カテゴリ | 内容 |
|---|---|
| マルチセッション・バックグラウンド実行 | セッションごとに CLI / モデルを選べ、画面を閉じてもサーバー側で最後まで実行。完了は Web Push で通知 |
| ワークスペース連携 | プロジェクト単位の作業ディレクトリとシステムプロンプト・優先プロバイダー設定、許可ルート内に限定した Web ファイルマネージャー、添付ファイル |
| 会話の圧縮 | 長い会話は引き継ぎメモ形式に要約し、プロバイダーごとの文脈予算に収める |

## VPS に置くと何ができるか

### 自分専用の個人アシスタント

長期記憶・ToDo・メモ・リマインダー・Web Push がそろっているので、OpenAI の dots や Meta の Muse のような「自分を覚えていて、いつでも呼び出せるアシスタント」を自前で持てます。データはすべて自分の VPS に残ります。

### AI に開発・デプロイ・公開・保守を任せる

管理者として使えば、CLI は VPS 上のプロジェクトディレクトリでコードを書き、ビルド・テストし、systemd と Caddy で公開するところまで実行できます。

```mermaid
flowchart LR
  M["スマホから指示"] --> A["Hyperion"] --> C["CLI がコードを書く<br/>ビルド・テスト"]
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

- Cookie 認証 + BCrypt、Passkey（WebAuthn / FIDO2）。
- Origin / Referer を照合する CSRF ミドルウェア。
- ファイル操作は `SafePathResolver` で `FileManager:AllowedRoots` の内側に限定。
- 非管理者は読み取り専用の実行プロファイル。
- 本番 DB・VAPID 鍵・ローカルパスはリポジトリの外（systemd の環境変数と `appsettings.Local.json`）に置くので、OSS として公開しても秘密情報が混ざりません。

## 強み

- **コスト効率**：サブスクの CLI 枠、OpenCode の無料モデル、ローカルモデルを横断して使え、従量課金は必要な分だけ。
- **SSH 不要・スマホで完結**：ブラウザを開くだけで VPS 上の CLI を操作し、結果は通知で受け取れる。
- **ベンダーロックインの回避**：単一モデルに依存せず、用途に応じた使い分けと、障害・枠切れ時の自動フォールバックが効く。
- **VPS 環境と直結**：CLI が VPS 上のリポジトリやツールに直接触れるので、チャットにとどまらず開発・デプロイ・運用の手足になる。
- **データ主権と軽量運用**：会話・記憶・ベクトルはすべて自分の SQLite に収まり、小さな VPS でも動く。
- **言語に依存しない設計**：構造が単純なので、.NET 以外の言語にも移植しやすい。

## 弱み・トレードオフ

- **初回応答の遅延**：リクエストごとにプロセスを起動するので、HTTP API 直結より初動が数秒遅くなりやすい。
- **上流 CLI の仕様変更**：CLI のアップデートで引数や出力形式が変わると、Adapter / Parser の修正が必要。
- **利用規約・レート制限**：個人向けの CLI 枠に依存するので、大人数のマルチテナント商用運用には向かない。サブスクの規約や無料枠も変わることがある。
- **セキュリティ境界の責任**：VPS 上で CLI を実行する以上、認証・HTTPS・許可ルート・ExecutionProfile の設定ミスは影響が大きい。
- **通知チャネルが少ない**：Web Push とメールのみ。
- **単一ノード前提**：1 台の VPS + SQLite なので、水平スケールや多人数での同時利用には向かない。
- **メタデータの限界**：API ほど厳密なトークン数や構造化出力が取れない場面がある。

## まとめ

Hyperion は、VPS を個人の全ライフサイクル自律型 AI 開発・運用ハブ（個人版 OpenAI dots / Meta Muse）とし、SSH なしで Web / モバイルから最小コストで複数の AI CLI・モデルを操るための軽量中継層です。会話の文脈をアプリ側に持つことで、同じタスクの途中でも CLI を自由に乗り換えられ、枠切れ時の自動降格も自然に実現できます。さらに VPS に常駐させることで、日常の個人アシスタントとしても、サイトやサービスを AI に自律開発・運用させる基盤としても機能します。

向いているのは、**VPS と複数の AI CLI（Antigravity / Claude Code / Codex / Copilot / OpenCode / DeepSeek）やローカルモデルを持ち、API 費用を抑えながらスマホや PC から使いたい開発者**です。一方、ミリ秒単位の低レイテンシや大規模な商用マルチテナント運用が必要なら、公式 API ベースの構成を選ぶ方が適切です。
