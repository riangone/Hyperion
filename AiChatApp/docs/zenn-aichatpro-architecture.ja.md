---
title: "SSHなしでVPS上の複数AI CLIをWeb・スマホから使う：AiChatProの設計と実装"
emoji: "🚀"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "architecture"]
published: false
---

## はじめに：なぜAPIではなく「VPS上の複数CLI」をWeb化したのか

開発現場で AI を日常的に使うようになると、手元の VPS には自然と複数の AI CLI が並び始めます。

- **Antigravity / Gemini CLI**
- **Claude Code**
- **Codex CLI**
- **GitHub Copilot CLI**
- **OpenCode / DSH**
- さらにローカル推論の **LM Studio / llama.cpp**

しかし、これらを普通に使うには毎回 **SSH で VPS にログインしてターミナルを叩く** 必要があります。PC ならまだしも、移動中にスマホからちょっと調査したり、プロジェクトのコードを確認・修正したりするのは現実的ではありません。

一方で、「それなら OpenAI や Anthropic の API を叩く Web アプリを作ればいいのでは？」という選択肢もあります。それでも **あえて CLI をラップする道を選んだ最大の理由は「コスト」** です。

- **API 従量課金**：エージェント的に長いコンテキストやコードベースを何度も投げると、トークン消費が一気に跳ね上がる。
- **サブスクリプション型 CLI / 無料枠**：すでに契約している定額プランや CLI 向けの無料モデル枠をそのまま活かせるため、追加の API 課金を抑えられる。

そこで作ったのが **AiChatPro（AiChatApp）** です。
**「SSH なしで、VPS 上の複数 CLI をワンクリックで切り替えながら、PC・スマホ・タブレットのブラウザ（PWA）からいつでも使える Web ハブ」** を目指して、ASP.NET Core 10 + SQLite で実装しました。

---

## 全体アーキテクチャ（クライアント・VPS・複数CLIの関係）

まずはシステム全体の構成です。ブラウザやスマホ（PWA）からのリクエストを VPS 上の Caddy が終端し、ASP.NET Core サーバーが各 CLI プロセスやローカル LLM を統一的に制御します。

```mermaid
flowchart LR
    subgraph Client["クライアント（PC / スマホ / タブレット）"]
        Web["Webブラウザ / PWA"]
        Push["Web Push通知 / Passkey認証"]
    end

    subgraph VPS["VPS（Linux / systemd）"]
        Caddy["Caddy\nHTTPS終端・リバースプロキシ"]
        subgraph App["AiChatPro (ASP.NET Core 10 :5000)"]
            API["Minimal API / SSEストリーミング"]
            Res["ResilientCliExecutor\nヘルスチェック・自動フォールバック"]
            Exec["CliExecutorService\nAdapter + OutputParser + 並行制御"]
            Mem["会話圧縮 & 埋め込みベクトル検索"]
        end

        subgraph CLIs["VPS上のCLI群（サブスク/無料枠を活用）"]
            C1["Antigravity / Gemini CLI"]
            C2["Claude Code"]
            C3["Codex / Copilot CLI"]
            C4["OpenCode / DSH"]
        end

        subgraph Local["ローカルモデル / 外部互換"]
            L1["LM Studio / llama.cpp"]
            L2["DeepSeek API (任意)"]
        end

        subgraph Storage["永続化・ワークスペース"]
            DB[("SQLite\nchat.db / embeddings.db")]
            WS["プロジェクト作業ディレクトリ\n/home/ubuntu/ws/..."]
        end
    end

    Web -->|HTTPS / SSE| Caddy
    Push -.->|VAPID| App
    Caddy -->|X-Forwarded-For| API
    API --> Res --> Exec
    API --> Mem --> DB
    Exec -->|stdin/stdout| CLIs
    Exec -->|HTTP| Local
    CLIs -->|ReadOnly / Workspace| WS
```

ポイントは、**AI の実行環境とコードベースがすべて同じ VPS 上にある** ことです。スマホから送ったプロンプトが VPS 上の CLI に渡り、そのまま VPS 上の Git リポジトリを読み書きできます。

---

## コア設計 1：複数 CLI の統一抽象化（Adapter + OutputParser）

CLI ごとにコマンド引数、モデル指定フラグ、標準出力のフォーマット（プレーンテキスト / JSON Lines / ストリーム形式）はバラバラです。これを `AiService` から隠蔽するため、**Adapter パターン** と **OutputParser パターン** を組み合わせています。

```mermaid
flowchart TD
    A["AiService\nチャット・プロジェクト設定解決"] --> B["ResilientCliExecutor\nサーキットブレーカー & フォールバック"]
    B --> C["CliExecutorService\nプロセスプール / 同時実行数制限"]
    C --> D1["IProviderAdapter\nコマンド引数・権限プロファイル構築"]
    C --> D2["ICliOutputParser\nstdoutの差分抽出・トークン集計"]
    D1 --> E["Antigravity / Claude / Codex / Copilot / OpenCode / DSH"]
    E --> D2
```

- **`IProviderAdapter`**：`AntigravityProviderAdapter`、`ClaudeProviderAdapter`、`CodexProviderAdapter`、`CopilotProviderAdapter`、`OpenCodeProviderAdapter`、`DshProviderAdapter` などを用意。ユーザー権限に応じて `ExecutionProfile.Workspace`（管理者：コード編集可）と `ExecutionProfile.ReadOnly`（一般ユーザー：読み取り専用）を切り替えます。
- **`ICliOutputParser`**：各 CLI の標準出力から実際のテキストチャンク・モデル名・トークン数を抽出し、フロントエンドへ統一的な SSE ストリームとして返します。
- **リソース保護**：`CliSettings` で `MaxConcurrentProcesses: 6`、`MaxConcurrentBackgroundProcesses: 4`、`PreWarmPoolSize: 2` を制御し、VPS のメモリ・CPU 枯渇を防ぎます。

UI 側ではチャット入力欄の下部に **Provider / Model / Variant（思考深度）** のセレクタを配置しており、通常のチャットでもプロジェクト専用チャットでもワンタップで CLI を切り替えられます。

---

## コア設計 2：CLI 障害やクォータ切れに強い自動フォールバック

サブスクリプション型 CLI を使っていると、「一時的なレート制限」「クォータ切れ」「CLI プロセスの無応答」は避けられません。そこで `CliExecutorService` を **`ResilientCliExecutor`（Decorator）** でラップしています。

```mermaid
sequenceDiagram
    actor User as スマホ / PC
    participant API as AiChatPro API
    participant Res as ResilientCliExecutor
    participant Health as ProviderHealthService
    participant P1 as 第1候補 CLI (例: Antigravity)
    participant P2 as フォールバック CLI (例: Claude / DSH)

    User->>API: メッセージ送信 (SSE)
    API->>Res: ExecuteStreamAsync()
    Res->>Health: P1は利用可能か？
    alt P1が正常
        Res->>P1: プロセス起動
        P1--xRes: エラー / クォータ超過（出力0文字）
        Res->>Health: 失敗記録（クールダウン開始）
    end
    Res->>P2: フォールバックチェーンから次を起動
    P2-->>Res: ストリーミング出力
    Res-->>User: リアルタイム表示（途中で混ざらない）
```

実装上の安全ルールとして、**「すでに1文字でもユーザーへ出力した後はフォールバックしない」** 制約を入れています（2つのモデルの回答が途中で混ざるのを防ぐため）。また、通常のエラーは 300 秒、クォータ超過は 900 秒のクールダウンを設定し、回復後は自動で元のプロバイダに戻ります。

---

## コア設計 3：スマホでも快適に使えるクロスデバイス機能

「PC でもスマホでも SSH なしで完結させる」ために、コードベース全体で以下の機能を作り込んでいます。

| カテゴリ | 実装ファイル | 機能概要 |
|---|---|---|
| **PWA & レスポンシブ UI** | `wwwroot/manifest.json`, `sw.js`, `index.html` | スマホのホーム画面に追加可能。DaisyUI の Drawer レイアウトで片手操作に対応 |
| **バックグラウンド実行 & Push 通知** | `BackgroundChatJobRegistry.cs`, `WebPushService.cs` | 長時間かかる推論も VPS 側で継続。画面を閉じても完了時に VAPID Web Push で通知 |
| **Passkey (WebAuthn) 認証** | `PasskeyService.cs`, `AuthEndpoints.cs` | スマホの生体認証（Face ID / 指紋）でパスワード入力なしに即ログイン |
| **プロジェクトワークスペース** | `ProjectEndpoints.cs`, `ProjectService.cs` | プロジェクトごとに VPS 上の `RootPath` と既定の Provider/Model を紐付け |
| **Web ファイルマネージャ** | `FileManagerEndpoints.cs` | 許可されたルート（`/home/ubuntu/ws`）配下のファイルをブラウザから閲覧・編集（書込は管理者限定） |
| **CLI セッション閲覧** | `CliEndpoints.cs` | VPS 上の Antigravity / Claude / Codex / Copilot のローカルログを読み取り専用で閲覧 |

---

## コア設計 4：長期運用を支えるコンテキスト圧縮と記憶システム

CLI 呼び出しは基本的にステートレス（1回ごとにプロセスを起動）なため、会話履歴と長期記憶の設計が使い勝手を左右します。

1. **ローリング要約によるコンテキスト圧縮（`ConversationCompactionService`）**
   会話が一定の文字数（例：9,000 文字）を超えると、古いやり取りをバックグラウンドで要約に折りたたみ、直近メッセージと合わせて送信します。ローカルモデル（LM Studio / llama.cpp）向けにはさらに短いバジェットを個別設定できます。
2. **ローカル埋め込みによる長期記憶検索（`MemorySearchService`）**
   ローカルの Embedding エンドポイント（`paraphrase-multilingual-MiniLM-L12-v2`）と SQLite（`memory-embeddings.db`）を使い、プロンプトに関連する過去の記憶だけを意味検索してシステムプロンプトへ注入します。
3. **組み込みアシスタントツール（`AssistantToolService`）**
   AI の応答内に `<tool_call>` を埋め込むことで、Todo 作成・メモ保存・長期記憶への登録をチャットから直接実行できます。

---

## セキュリティと運用の工夫

VPS 上の CLI を Web に公開する以上、セキュリティ境界は慎重に設計しています。

- **権限分離（Admin vs 一般ユーザー）**：一般ユーザーからのコード変更指示をブロックし、CLI 実行も `ExecutionProfile.ReadOnly` に制限。
- **リバースプロキシ対応とブルートフォース対策**：Caddy 経由の `X-Forwarded-For` から実 IP を復元した上で、ログインエンドポイントに 1 分 10 回のレート制限を適用。
- **CSRF 対策**：`OriginCsrfMiddleware` で全書き込み系リクエストの同一オリジン検証を実施。
- **本番 DB のワークツリー外分離**：SQLite 本番 DB（`chat.db`）は Git リポジトリ外の `/home/ubuntu/data/aichatapp/chat.db` に配置し、systemd drop-in で注入。ブランチ切替時の誤削除を防ぎつつ、cron で日次バックアップしています。

---

## まとめ

AiChatPro は、**「VPS 上にある複数 AI CLI のコスト優位性・ローカル作業能力」** と **「Web / スマホ PWA の手軽さ」** を橋渡しするために設計しました。

- SSH 不要で PC・スマホから複数 CLI を切り替え利用
- API 従量課金を避け、サブスク CLI・無料モデル・ローカル LLM をフル活用
- 自動フォールバック、バックグラウンド実行、Web Push、Passkey、会話圧縮まで VPS 1 台で完結

同じように VPS 上の CLI ツールを日常的に使っている方の参考になれば幸いです。
