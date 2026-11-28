# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Commands

```bash
# ビルド
dotnet build AiChatApp

# 実行 (http://localhost:5000)
dotnet run --project AiChatApp

# テスト
dotnet test AiChatApp.Tests

# スキーマ変更時は EF Core マイグレーションを追加（chat.db は削除しない）
dotnet ef migrations add <Name> --project AiChatApp
```

データベース（本番は git 管理外の `/home/ubuntu/data/aichatapp/chat.db`、systemd drop-in の `ConnectionStrings__DefaultConnection` で指定。`AiChatApp/chat.db` は開発用。保護ルールと 2026-10-25 の事故は AGENTS.md「数据库保护」参照）は起動時に `ApplicationExtensions.InitializeDatabaseAsync` が `Database.MigrateAsync()` で `Migrations/` を適用する（旧 `EnsureCreated` 製DBには `InitialCreate` 基線を自動登録）。admin ユーザーが存在しなければ作成される：パスワードは `ADMIN_INITIAL_PASSWORD`、未設定時は Development なら `admin123`、それ以外ではランダム生成してログに一度だけ出力。既存 admin が `admin123` のままなら起動時に警告（非 Development は Critical）。

## Architecture

**バックエンド**: ASP.NET Core 10 Minimal API。`Program.cs` はサービス登録と `app.MapXxxEndpoints()` 呼び出しのみで、実ロジックはすべて `Endpoints/` 配下の静的クラスに分離されている。

**エンドポイント一覧** (各 `Endpoints/*.cs` から登録。`Program.cs` は実際に **21 個** の `MapXxxEndpoints()` を呼ぶ):
- `AuthEndpoints` — 認証（ログイン/登録/ログアウト）
- `ChatEndpoints` — チャット・協調マルチエージェント・SSEストリーミング
- `MemoryEndpoints` — 長期記憶 CRUD
- `SkillEndpoints` — スキル CRUD
- `CliEndpoints` — 外部CLIセッション（複数プロバイダー）の閲覧
- `HarnessEndpoints` — パイプライン定義の管理・実行・評価
- `ProjectApiController` (`Services/ProjectApiController.cs`) — プロジェクト管理（`MapProjectEndpoints()`）
- `InputHistoryEndpoints`, `TodoEndpoints`, `NotesEndpoints`, `FileManagerEndpoints`, `StatsEndpoints` — 各機能のCRUD
- 追加モジュール（旧ドキュメントで欠落していた分）: `InboxEndpoints`, `BriefingEndpoints`, `NotificationEndpoints`, `AttachmentEndpoints`, `CrewEndpoints`, `PulseEndpoints`
- 2026-10-25 に別プロジェクトへ分離（このリポジトリに戻さないこと）: 模擬取引 → `~/ws/paper-trading`、単語帳 → `~/ws/vocab-cards`、英語コース → `~/ws/english-courses`、資産管理 → `~/ws/portfolio`、写真管理 `pm/` → `~/ws/photo-manager`。旧テーブル（Paper*, VocabCards, Courses, Lessons, UserLessonProgresses, FinancialAssets）はバックアップとして chat.db に残してあるがモデルからは削除済み

**データ層**: EF Core + SQLite (`Data/AppDbContext.cs`)。モデル構成：
- `User`, `ChatSession`, `Message`, `AgentStep` は `Models/Message.cs` に同居
- `LongTermMemory`, `Skill`, `AgentProfile`, `Project`, `Note`, `TodoItem`, `InputHistory`, `SessionMemory`, `ProactiveAgentProfile`, `ProactiveSuggestion` は個別ファイル
- `OnModelCreating` は空。スキルのシード（`CodeOptimizer`, `CreativeWriter`, `Translator`）はユーザー登録時に生成

**AI統合** (`Services/AiService.cs`):
- `GetResponseAsync` / `GetResponseStreamAsync` — 通常チャット（SSEストリーミング対応）
- `CooperateAsync` — **委譲のみ**。実ロジックは `Services/AiCollaborationService.cs` の `CooperateAsync` にある。選択優先順位：(1) `selectedAgentNames` → (2) `session.Project.Agents`（`IsActive`）→ (3) `pipelines/default.json`。協調モードは2種（`CrewProcessType`）：
  - **Sequential** — 選択/プロジェクトのエージェントを直列実行
  - **Hierarchical**（既定パイプライン） — Orchestrator が DAG タスクグラフ（`OrchestratorPlan` + `deps` 付き `SubtaskDef`）を生成 → 依存関係でレイヤー分割し並行実行（`ExecuteTaskGraphAsync` / `RunSubtaskLayerAsync`、`TaskBlackboard` 共有）→ Reviewer が評審 → `[QUALITY_OK]/[QUALITY_FAIL]` 品質ゲートで失敗サブタスクを `ReviseFailedSubtasksAsync` により修訂。リトライは固定「2回」ではなく `stage.MaxAttempts` + `RetryOnQualityFail` で駆動
  - `pipelines/default.json` の段構成: Orchestrator(`maxAttempts:1`) → Executor(`maxAttempts:2`) → Reviewer(`maxAttempts:1`)
  - 各ステップ完了時に `onStepComplete` コールバックでSSEに中間結果を送信
- **CLI実行は `Services/Infrastructure/CliExecutorService.cs`（`ICliExecutor`）に分離**。プロバイダー別引数: `gemini --yolo` / `copilot --yolo --silent` / `claude --dangerously-skip-permissions` / `codex exec --dangerously-bypass-approvals-and-sandbox` 等
- **実行時セキュリティ境界**: 全CLI実行に `ExecutionProfile` を注入。`isAdmin ? ExecutionProfile.Workspace : ExecutionProfile.ReadOnly`（非管理者は読み取り専用に制限）。regex ではなくこの profile が真の権限隔離
- `GetAvailableAgentsAsync` — エージェント定義を(1)ファイルシステム、(2)DBから収集
- プロバイダー設定は `appsettings.json` の `AiSettings` セクション（`DefaultProvider`, `FallbackProvider`, `TimeoutSeconds`, `ChatTimeoutSeconds`, `AgentTimeoutSeconds`, `FirstOutputTimeoutSeconds`, `PreWarmPoolSize`）で制御。タイムアウトは非活動（inactivity）ベース — 単発チャット（`ChatTimeoutSeconds`、既定1200s）と `agentMode`（協調/harness、既定3600s）で別値を持つ

**ハーネス** (`Services/Harness/`, `pipelines/`):
- `PipelineLoaderService` — `pipelines/*.json` を読み込み・ホットリロード。各パイプラインは `stages[]`（Orchestrator → Executor → Reviewer）を持つ
- `EvalService` — エージェントステップを Accuracy/Safety/Format/Helpfulness の4基準でAI評価し `AgentStep` に保存
- `SchemaValidationService` / `ToolExecutorService` — パイプライン出力のスキーマ検証とツール実行
- `DotnetPatchVerificationService`（`IPatchVerificationService`）— サブタスクのコード変更を Blackboard 投入前にテストで検証。基線（変更前の既存失敗）を記録し**新規失敗のみ**をブロック。ランナー: dotnet（優先）/ cargo / go / npm（`CI=true`）/ pytest を `TestRunners.Detect` がトップレベルのマーカーで検出（ツールが PATH に無ければスキップ）。`Harness:Verification:{Enabled,Baseline,TimeoutSeconds,Runners}`
- パイプライン定義は `pipelines/*.json`、プロンプトテンプレートは `pipelines/prompts/*.md`、スキーマは `pipelines/schemas/*.json`、ポリシーは `pipelines/policies/*.md`

**フロントエンド** (`wwwroot/`): HTMX + Tailwind CSS + DaisyUI。サーバーはHTMLフラグメントを返す（JSON APIは一部のみ）。Markdownレンダリングは `marked.js` がフロント側で実行。PWAマニフェスト (`manifest.json`) とService Worker (`sw.js`) あり。`index.html` のインラインJS/CSSは `js/app.js`・`css/app.css`・`css/app-late.css` に外出し済み（単一ファイルのまま＝関数巻き上げ・実行順を維持。分割する場合はブラウザ回帰必須）。参照URLの `?v=<sha1>` は内容変更時に更新すること（`.js/.css` は1時間キャッシュ）。

**リアルタイム** (`Hubs/ProactiveAgentHub.cs`): SignalR WebSocketハブ。クライアントはプロジェクトグループ (`project-{id}`) またはユーザーグループ (`user-{id}`) に参加し、`ProactiveMessage` イベントを受信する。

**バックグラウンドサービス**:
- `FileWatcherService` — `FileWatcher:Path` 設定のディレクトリを監視し、ファイル変更時にSignalRで通知（2秒スロットリング）
- `ProjectPulseService` — 10分ごとにGitの増分コミットをスキャンし、プロジェクトへのAI主動分析を起動（哨兵フェーズ）

**その他のサービス群** (`Services/`、旧ドキュメント未記載): `MultiAiCouncilService`、`ProactiveBrainService`、`SkillLearningService`、`MemoryGraphService` 等。CLI実行・協調ロジックは `Services/Infrastructure/`・`Services/AiCollaborationService.cs` に分離済み。

## Key Patterns

- **メモリ注入**: `BuildSystemPromptAsync` → `MemorySearchService.SearchAsync`。FTS5（`tokenize='trigram'`）候補を `BuildFtsMatchQuery`（3文字以上の語を OR、CJK連続文字列は3-gram分割）で最大200件取得 → `CalculateRefinedScore` で再ランク → グラフ拡張。`Memory:Embedding:Enabled=true` なら `Services/Memory/HybridMemoryRanker` が OpenAI互換 `/v1/embeddings`（llama.cpp/LM Studio）でベクトル順位を作り RRF 融合。ベクトルは sidecar `memory-embeddings.db`（`UpdatedAt` で無効化、バックグラウンド補完。起動15秒後に `EmbeddingWarmupService` が全件を一括補完）。本番の埋め込みサーバーは `tools/embedding-server/server.py`（fastembed `paraphrase-multilingual-MiniLM-L12-v2`、384次元、systemd `aichat-embed.service`、`127.0.0.1:8091/v1`）。失敗時はキーワードのみに自動退避。検索クエリは履歴全体ではなく現在のメッセージ（60字未満なら直前文脈の末尾600字を付加、`AiPromptService.BuildRetrievalQuery`）。候補を `maxResults×4` 取得後 `Services/Memory/MemorySimilarity.Diversify`（文字trigramの Jaccard≥0.6 / 包含率≥0.85）で近似重複を除いて Top5 を埋める
- **時間・種別・裏付け（Hindsight 由来）**: `LongTermMemory` に `FactType`（world/experience/preference/opinion）・`OccurredAt`（出来事の日付、無ければ `CreatedAt`）・`EvidenceCount`（近似重複マージで +1、能動統合では合算）。検索クエリに時間表現（昨天/先週/last month/2026-10 等、`Services/Memory/TemporalQueryParser`）があれば時間チャネルを keyword/vector と RRF 融合（`HybridMemoryRanker.FuseMany`）。注入時は `MemoryPromptFormatter` が `[日付 · 種別 · ×N]` を前置
- **記憶の二重ストア**: `memory/user_{id}/*.md` が正、`LongTermMemories` は検索用ミラー。`LongTermMemory.SourceFile` は 2026-11 までは `[NotMapped]` で同期が壊れており（再起動ごとに全件再挿入）、`AddMemorySourceFile` マイグレーションで列化。キャッシュ初回ロード時に `MemoryFileService.ReconcileDbAsync` がファイルと DB を突き合わせ、完全一致の重複行と削除済みファイルの行を消す（SourceFile=null で一意な行は DB 専用記憶として残す）。近似重複の一括整理は `POST /api/memories/dedupe?dryRun=true|false`
- **スキル注入**: `MemorySearchService.SearchSkillsAsync` で現在のメッセージ（履歴は含めない）と `Skill.TriggerKeywords` を照合。ASCII キーワードは単語境界で一致（`write` は `rewrite` に反応しない）、CJK は部分一致。`TriggerKeywords` が空のスキルは常に有効（グローバルスキル）。`agentRole` 指定時は `Skill.BoundAgentRole` でさらに絞り込む
- **自動記憶統合**: 各チャット応答後に `MemoryConsolidationService.TryConsolidateAsync` を fire-and-forget で呼び出し、AIが事実を抽出して `LongTermMemory` に自動保存。既存記憶との照合は内容の近似度（`MemorySimilarity`）で行い、近似重複ならマージ（タグ一致だけでは上書きしない）。使用プロバイダーは `_aiService.DefaultProvider`（既定は `antigravity`）であり、"gemini" ハードコードではない
- **プロジェクト文脈**: `ChatSession.ProjectId` でプロジェクトを紐付け。`Project.RootPath` を作業ディレクトリとして渡し、`Project.Agents`（`AgentProfile`）をシステムプロンプトに注入
- **会話履歴の予算**: `AiSettings:ContextCompaction` の `TriggerChars`/`HistoryLimit`/`PerMessageChars`/`RecentMessages`/`HistoryBudgetChars` は `Providers:{provider}:*` でプロバイダー別に上書き可（lmstudio/llamacpp は小さめ）。圧縮要約は引き継ぎメモ形式（Goal / Constraints（原文）/ Decisions / Tried / Current state / Open items）
- **SSEストリーミング**: `/api/chat` (HTMLフラグメント)、`/api/chat/stream` (通常SSE、`data: [DONE]` 終端)、`/api/chat/cooperate/stream` (協調SSE、`session`/`step-complete`/`final`/`done` イベント)
- **認証**: Cookie認証 + BCrypt。フォームPOSTエンドポイントには `.DisableAntiforgery()` を付与
- **CSRF**: `Middleware/OriginCsrfMiddleware.cs` が Cookie 付きの POST/PUT/PATCH/DELETE で Origin（なければ Referer）と Host の一致を検証（不一致は403）。Origin/Referer 共に無い非ブラウザクライアント（curl等）は通す。`Security:Csrf:Mode` = Enforce/LogOnly/Off、別オリジン許可は `Security:Csrf:AllowedOrigins`
- **HTMLレンダリング**: `BuildStepHtml` / `BuildCooperativeHtml` (`AiService.cs`) と各エンドポイント内のローカル関数がHTMLフラグメントを生成。コンテンツは `HtmlEncode` 済み
- **スキーマ補正**: スキーマ変更は `dotnet ef migrations add <Name>` で EF Core マイグレーションを追加して管理する。起動時に `MigrateAsync()` が未適用のマイグレーションを自動適用する。

## ファイルシステムベースのエージェント（SKILL.md）

`GetAvailableAgentsAsync` は以下のディレクトリからエージェント定義を読み込む：
- `AgentSkills/System/*/` — システム付属エージェント群（各サブディレクトリが1エージェント）
- `test-skill/` — 単一エージェントディレクトリ
- `.gemini/skills/*/` — 複数エージェントの親ディレクトリ

各ディレクトリに `SKILL.md` が存在すればエージェントとして登録される。YAMLフロントマター（`name:`, `description:`）をオプションで持てる：

```markdown
---
name: MyAgent
description: エージェントの説明
---
システムプロンプト本文
```

DBの `AgentProfile` と名前が重複する場合はファイルシステム側が優先される。

## AI Provider

コードが実際にサポートするプロバイダー: `opencode` / `claude` / `claudecode` / `codex` / `gemini` / `copilot`（`gh extension`）/ `antigravity`、加えて `LmStudioProvider.cs`（LM Studio ローカル）と `LlamaCppProvider.cs`（llama.cpp サーバーローカル、既定 `http://localhost:8080/v1`、`appsettings.json` の `LlamaCpp:BaseUrl`/`DefaultModel` で設定）。使用するCLIは PATH 上に存在している必要がある。両ローカルプロバイダーはOpenAI互換HTTP API（`/v1/chat/completions`, `/v1/models`）を叩く点で同型— `CliExecutorService` はプロバイダー名 (`lmstudio`/`llamacpp`) で分岐し、CLIサブプロセスを起動せず直接HTTPリクエストする。

**antigravity モデル自動フォールバック**: `Services/Infrastructure/AntigravityModelRegistry.cs` が `antigravity models` でモデル一覧をライブ取得（30分キャッシュ、`GET /api/antigravity/models` でフロントのドロップダウンにも供給）。実行時に `RESOURCE_EXHAUSTED`/429（exit 3）、CLIが拒否したモデルID、または exit 0 の空応答を検知すると、そのモデルを `Resets in …` まで除外し、`AiSettings:AntigravityFallbackModels` → ライブ一覧の順で次のモデルで再試行する（ストリームは出力前に失敗した場合のみ）。

デフォルトプロバイダーは `appsettings.json` の `AiSettings:DefaultProvider` で設定。**実際の設定値は `antigravity`**（`FallbackProvider: "claude"`。設定が無い場合の `CliExecutorService` の兜底値は `?? "opencode"`）。`ProactiveSettings:BrainProvider` / `PulseAutoFixProvider` も `antigravity`、`AiSettings:CouncilProviders` は `opencode` のまま。`AgentProfile.PreferredProvider` でエージェントごとに異なるプロバイダーを指定可能。

## CLI プロセス管理（CliExecutorService）

**配置**: `Services/Infrastructure/CliExecutorService.cs`（`ICliExecutor` インターフェース実装）。起動引数の組み立ては `Services/Infrastructure/Adapters/*ProviderAdapter.cs`（`IProviderAdapter`）にプロバイダー別に分離。未知プロバイダーは `DefaultProvider` のアダプターへ、`GenericFallback` は最後。`ReadOnly` フラグを含む引数列は `ProviderAdapterGoldenTests` で旧実装とバイト一致を固定している（変更時はテストも意図的に更新）。

**アーキテクチャ**: 全プロバイダーはシングルショット方式（リクエストごとに新プロセス）。`gemini -p "" --yolo` / `claude -p "" --dangerously-skip-permissions` のように空の `-p ""` で起動し、実際のプロンプトは stdin に書き込んで EOF を送ることで処理が始まる。

**プロセス永続化が不可能な理由**: これらのCLIは stdin が閉じられる（EOF）まで処理を開始しない設計のため、1プロセスで複数リクエストを処理できない。PTY経由のインタラクティブモードは可能だが、応答境界の検出が困難でリスクが高い。

**プロセス予熱（Pre-warm Pool）**: `_warmPool` により起動レイテンシを削減している。
- 現在のリクエスト処理開始直後に、次のリクエスト用プロセスを非同期で `SchedulePreWarm()` する
- 次のリクエストが来たとき `ClaimWarmProcess()` で既起動プロセスを取得し、stdin にプロンプトを書くだけで済む
- **実測効果**: 冷起動 ~12-15s → 予熱済み ~11s（Node.js + CLI初期化の ~1~3s を節約）
- キー形式: `{provider}_{workingDir}_{outputFormat}`（フォーマットが異なるプールは別管理）
- **非対応プロバイダー**: `opencode` / `copilot` はプロンプトをCLI引数で渡すため予熱不可。これらは常に冷起動
- 予熱プロセスが死んでいた場合は自動的に冷起動にフォールバックするため安全

**同時実行枠**: 全 CLI 実行は `CliSettings:MaxConcurrentProcesses`（既定4）の枠を共有する。バックグラウンド処理はさらに `MaxConcurrentBackgroundProcesses`（既定2、総数未満に制限）で上限を掛け、ハングしてもチャットの枠を食い潰さない。新しいバックグラウンド処理の CLI 呼び出しは `using var backgroundWorkload = CliWorkload.Background();`（AsyncLocal）で囲むこと。`AiService.ExecuteCliDirectAsync` / `ExecuteProactiveAgentAsync` / `GenerateTitleAsync`、コンパクション、Pulse 自動修復は対象済み（`ExecuteCliDirectAsync` を使うブリーフィング等のユーザー起動機能も同じ枠に入る）。

**無出力ウォッチドッグ**: `AiSettings:FirstOutputTimeoutSeconds:{provider}`（秒、ホットリロード可）を設定したプロバイダーは、起動後その時間 stdout/stderr に何も出さなければ kill して失敗扱いにする（`ResilientCliExecutor` が次のプロバイダーへ降格）。現在は `opencode: 180` のみ。JSON モードの他 CLI は完了まで正常に無出力なので有効にしないこと。

**opencode のバイナリは2つある**: `aichatapp.service` は drop-in `aichatapp.service.d/opencode-path.conf` で `~/.opencode/bin`（curl 版 2.x）を PATH 先頭に置く。`/usr/local/bin/opencode` は npm 版 1.19.5（npm の latest）で、無料枠切れ時に無出力のままハングする。こちらは `aisync-opencode.service`（`ProtectHome=yes` のサンドボックス）と cron の `opencode-autoupgrade` が使うので置き換えないこと。
