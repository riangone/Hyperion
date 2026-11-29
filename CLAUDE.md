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

# 本番相当の再起動（dotnet を直接起動しない）。既定は「遅延再起動」: ビルド後に AiChatApp/.restart-requested を置き、
# DeferredRestartService が進行中の回答（このコマンドを実行した AI 自身を含む）が無くなってから自ら終了 → systemd が再起動
./restart.sh
# 即時再起動（進行中の回答は中断注記付きで保存）。人手専用、AI は使わない
./restart.sh --now

# スキーマ変更時は EF Core マイグレーションを追加（chat.db は削除しない）
dotnet ef migrations add <Name> --project AiChatApp
```

## データベースと設定

- `AiChatApp/chat.db`（`appsettings.json` の既定値）は開発用。本番 DB はリポジトリ外に置き、環境変数 `ConnectionStrings__DefaultConnection`（systemd drop-in 等）で指定する。`*.db` は gitignore 済み。保護ルールは AGENTS.md「数据库保护」参照（削除・DROP・無条件 DELETE 禁止）。
- テーブル定義の参照用に `docs/schema.sql`（データなし）がある。
- 起動時に `ApplicationExtensions.InitializeDatabaseAsync` が `Database.MigrateAsync()` で `Migrations/` を適用（旧 `EnsureCreated` 製 DB には `InitialCreate` 基線を自動登録）。`AddPaperTrading` 等の旧マイグレーションは分離済み機能の履歴なので消さないこと。
- admin ユーザーが無ければ作成：パスワードは `ADMIN_INITIAL_PASSWORD`、未設定なら Development は `admin123`、それ以外はランダム生成してログに一度だけ出力。
- **このリポジトリは公開**。ドメイン・VAPID 鍵・CLI の絶対パス・`FileManager:AllowedRoots` など環境固有の値は `AiChatApp/appsettings.Local.json`（gitignore 済み）に書き、`appsettings.json` に戻さない。`memory/`・`memory-embeddings.db`・`cache/`・ログもコミットしない。

## Architecture

**バックエンド**: ASP.NET Core 10 Minimal API。`Program.cs` はサービス登録（`Extensions/ServiceExtensions.cs`）と `app.MapXxxEndpoints()` 呼び出しのみ。実ロジックは `Endpoints/` の静的クラスと `Services/`。

**エンドポイント**（`Program.cs` が 12 個の `MapXxxEndpoints()` を呼ぶ）:
- `AuthEndpoints` — ログイン/登録/ログアウト、Passkey（FIDO2、`PasskeyService`）、パスワード変更、`/`・`/about` の振り分け
- `ChatEndpoints` — セッション管理、SSE ストリーミング（`/api/chat/stream`）、バックグラウンド実行（`/api/chat/background`、`BackgroundChatJobRegistry`）、プロバイダー/モデル選択（`/api/models`、`/api/providers/health`）
- `MemoryEndpoints`, `SkillEndpoints`, `CliEndpoints`, `ProjectEndpoints`, `InputHistoryEndpoints`, `TodoEndpoints`, `NotesEndpoints`, `FileManagerEndpoints`, `NotificationEndpoints`（Web Push 購読）, `AttachmentEndpoints`
- 2026-10-25 に別プロジェクトへ分離済み（戻さないこと）: 模擬取引・単語帳・英語コース・資産管理・写真管理。協調マルチエージェント（DAG）・Harness・SignalR・Council・Pulse 等も公開版には含まれない

**データ層**: EF Core + SQLite (`Data/AppDbContext.cs`)。`Models/`: `User`, `Message`（`ChatSession` 同居）, `AgentStep`, `AgentProfile`, `Project`（`SystemPrompt`/`PreferredProvider`/`PreferredModel`/`PreferredVariant` でプロジェクト単位の AI 設定）, `LongTermMemory`, `SessionMemory`, `Skill`, `Note`, `TodoItem`, `InputHistory`, `Attachment`, `PushSubscription`, `UserPasskey`。

**AI 統合** (`Services/AiService.cs`, `AiPromptService.cs`, `AiResponseProcessor.cs`):
- `GetResponseAsync` / `GetResponseStreamAsync` — 通常チャット。CLI 実行は `Services/Infrastructure/CliExecutorService.cs`（`ICliExecutor`）、それを `ResilientCliExecutor` が包んでフォールバックする
- **実行時セキュリティ境界**: 全 CLI 実行に `isAdmin ? ExecutionProfile.Workspace : ExecutionProfile.ReadOnly` を注入（非管理者は読み取り専用）。regex ではなくこの profile が権限隔離
- **アシスタントツール** (`AssistantToolService`): 応答中の `<tool_call>{...}</tool_call>` を解析し `create_todo` / `save_note` / `save_memory` を実行
- **ポリシー**: `pipelines/policies/*.md` をシステムプロンプトに注入（`AiPromptService`。bin/ に無ければ作業ディレクトリから読む）。`completion.md` は「進捗報告だけで終えない／restart.sh 後は待たずに終える」規則。`pipelines/` の他ファイルは旧 Harness の名残
- 設定は `appsettings.json` の `AiSettings`（`DefaultProvider`, `FallbackProvider`, `TimeoutSeconds`, `ChatTimeoutSeconds`, `AgentTimeoutSeconds`, `FirstOutputTimeoutSeconds`, `Resilience`, `ContextCompaction`, `AntigravityFallbackModels`, `MemoryConsolidation`, `SystemPrompts`）。タイムアウトは非活動ベース

**フォールバック** (`ResilientCliExecutor`, `ProviderHealthService`, `ProviderHealthProbeService`, `CliQuotaService`): 失敗が `FailureThreshold` 回続くかクォータ切れを検知したプロバイダーをクールダウンし、`AiSettings:Resilience:FallbackChain`（既定 `antigravity → claude → codex → opencode → dsh`）の次へ降格。`AnnounceFallback` で応答に降格を明示。

**フロントエンド** (`wwwroot/`): HTMX + Tailwind CSS + DaisyUI。サーバーは HTML フラグメントを返す（JSON API は一部）。Markdown は `marked.js` でフロント描画。PWA（`manifest.json`, `sw.js`）。`index.html` の JS は `js/core.js` → `js/chat.js` → `js/views.js` → `js/ops.js` の順に読み込む（グローバル関数で相互参照するため順序を変えない。変更時はブラウザ回帰必須）、CSS は `css/app.css`・`css/app-late.css`。参照 URL の `?v=` は内容変更時に更新（`.js/.css` は1時間キャッシュ）。多言語は `translations.js`、Web Push は `push-notifications.js`。
- `about.html` — 未ログイン時のトップページ、`architecture.html` — 設計解説記事。どちらも単一ファイルで日/中/韓/英を切替（既定は日本語、`?lang=ja|zh|ko|en` と `localStorage`）。内容は公開版コードと一致させること

**バックグラウンドサービス**: `ReminderService`（Todo 期限の Web Push 通知）、`ProviderHealthProbeService`（クールダウン中プロバイダーの定期プローブ）、`EmbeddingWarmupService`（起動15秒後に埋め込みを一括補完）。

**通知**: アプリ内は Web Push のみ（`WebPushService`、VAPID 鍵は `appsettings.Local.json`）。応答完了とリマインダーで送る。メール/SNS 連携はアプリには無い。

## Key Patterns

- **メモリ注入**: `BuildSystemPromptAsync` → `MemorySearchService.SearchAsync`。FTS5（`tokenize='trigram'`）候補を `BuildFtsMatchQuery`（3文字以上の語を OR、CJK 連続文字列は 3-gram 分割）で最大200件取得 → `CalculateRefinedScore` で再ランク。`Memory:Embedding:Enabled=true` なら `Services/Memory/HybridMemoryRanker` が OpenAI 互換 `/v1/embeddings` でベクトル順位を作り RRF 融合。ベクトルは sidecar `memory-embeddings.db`（`UpdatedAt` で無効化、バックグラウンド補完）。埋め込みサーバーは `tools/embedding-server/server.py`（fastembed `paraphrase-multilingual-MiniLM-L12-v2`、384次元、既定 `127.0.0.1:8091/v1`）。失敗時はキーワードのみに自動退避。検索クエリは現在のメッセージ（60字未満なら直前文脈の末尾600字を付加、`AiPromptService.BuildRetrievalQuery`）。候補を `maxResults×4` 取得後 `MemorySimilarity.Diversify`（文字 trigram の Jaccard≥0.6 / 包含率≥0.85）で近似重複を除き Top5
- **時間・種別・裏付け**: `LongTermMemory` に `FactType`（world/experience/preference/opinion）・`OccurredAt`・`EvidenceCount`（近似重複マージで +1）。クエリに時間表現（昨天/先週/last month/2026-10 等、`TemporalQueryParser`）があれば時間チャネルも RRF 融合（`HybridMemoryRanker.FuseMany`）。注入時は `MemoryPromptFormatter` が `[日付 · 種別 · ×N]` を前置
- **記憶の二重ストア**: `memory/user_{id}/*.md` が正、`LongTermMemories` は検索用ミラー（`SourceFile` 列で対応）。キャッシュ初回ロード時に `MemoryFileService.ReconcileDbAsync` がファイルと DB を突き合わせる。近似重複の一括整理は `POST /api/memories/dedupe?dryRun=true|false`
- **自動記憶統合**: 応答後に `MemoryConsolidationService.TryConsolidateAsync` を fire-and-forget。近似度（`MemorySimilarity`）で既存記憶とマージ。プロバイダーは `MemoryConsolidation:Provider`、空なら `DefaultProvider`
- **スキル注入**: `MemorySearchService.SearchSkillsAsync` で現在のメッセージと `Skill.TriggerKeywords` を照合（ASCII は単語境界、CJK は部分一致、空ならグローバル）。ファイル版スキルは `SkillManagerService` が `AgentSkills/System/*/SKILL.md`（同梱）と `AgentSkills/User/` から読む（`AgentSkills:BasePath` で変更可）
- **プロジェクト文脈**: `ChatSession.ProjectId` で紐付け。`Project.RootPath` を CLI の作業ディレクトリに、`Project.SystemPrompt`・`Agents` をシステムプロンプトに注入、`Preferred*` でプロバイダー/モデルを上書き
- **会話履歴の予算**: `AiSettings:ContextCompaction` の `TriggerChars`/`HistoryLimit`/`PerMessageChars`/`RecentMessages`/`HistoryBudgetChars` は `Providers:{provider}:*` で上書き可（lmstudio/llamacpp は小さめ）。圧縮要約は引き継ぎメモ形式（Goal / Constraints（原文）/ Decisions / Tried / Current state / Open items）、`ConversationCompactionService`
- **認証**: Cookie 認証 + BCrypt、Passkey（FIDO2。`Fido2:ServerDomain`/`Origins` は `appsettings.Local.json` で本番ドメインに）。フォーム POST には `.DisableAntiforgery()`
- **CSRF**: `Middleware/OriginCsrfMiddleware.cs` が Cookie 付き POST/PUT/PATCH/DELETE で Origin（なければ Referer）と Host を照合（不一致 403）。両方無い非ブラウザクライアントは通す。`Security:Csrf:Mode` = Enforce/LogOnly/Off、`Security:Csrf:AllowedOrigins`
- **パス安全**: ファイル操作は `SafePathResolver` 経由で `FileManager:AllowedRoots` 内に制限
- **HTML レンダリング**: エンドポイント内でフラグメントを生成、内容は `HtmlEncode` 済み

## AI Provider

- **CLI 型**（`Services/Infrastructure/Adapters/*ProviderAdapter.cs`、`IProviderAdapter`）: `antigravity`（agy）/ `claude`・`claudecode` / `codex` / `copilot` / `opencode` / `dsh`（DeepSeek Harness、`dsh --profile headless --json`）。出力解析は `Services/Infrastructure/Parsing/`。未知プロバイダーは `DefaultProvider` のアダプターへ、`GenericFallback` は最後。引数列は `ProviderAdapterGoldenTests` でバイト一致を固定（変更時はテストも意図的に更新）
- **HTTP 型**（`OpenAiCompatibleProvider.cs`、CLI サブプロセスを起動しない）: `deepseek`（DeepSeek API 直結、SSE）/ `lmstudio` / `llamacpp`（ローカルモデル、`/v1/chat/completions`）。HttpClient は `ServiceExtensions` で登録
- DeepSeek の使い方は3通り: `dsh` CLI、`deepseek` API、OpenCode の無料モデル（`OpenCodeDefaultModel: opencode/deepseek-v4.1-flash-free`）
- 既定: `DefaultProvider: antigravity`、`FallbackProvider: claude`（設定が無い場合の兜底は `?? "opencode"`）。CLI は PATH 上か `CliPaths:*`（`appsettings.Local.json`）で指定
- **antigravity モデル自動フォールバック**: `AntigravityModelRegistry` が `antigravity models` でモデル一覧を取得（30分キャッシュ、`GET /api/models` 経由でフロントのドロップダウンにも供給）。`RESOURCE_EXHAUSTED`/429、拒否されたモデル ID、exit 0 の空応答を検知するとそのモデルを `Resets in …` まで除外し、`AntigravityFallbackModels` → ライブ一覧の順で再試行（ストリームは出力前の失敗のみ）

## CLI プロセス管理（CliExecutorService）

- 全プロバイダーはシングルショット（リクエストごとに新プロセス）。stdin 型 CLI は空の `-p ""` で起動しプロンプトを stdin に書いて EOF で処理開始。これらは EOF まで処理しないため 1 プロセスで複数リクエストは不可
- **予熱プール** (`_warmPool`, `SupportsPreWarm`): stdin でプロンプトもシステムプロンプトも渡せる CLI のみ。`opencode`/`dsh`/`copilot`/`antigravity`/`claude`/`claudecode` は起動時に引数が必要なため対象外（実質 codex 等のみ）。キーは `{provider}_{workingDir}_{outputFormat}`、死んだ予熱プロセスは冷起動にフォールバック
- **同時実行枠**: `CliSettings:MaxConcurrentProcesses`（コード既定4、`appsettings.json` は6）を共有、バックグラウンド処理は `MaxConcurrentBackgroundProcesses`（既定2、設定4）で上限。新しいバックグラウンド CLI 呼び出しは `using var backgroundWorkload = CliWorkload.Background();`（AsyncLocal）で囲む
- **停止・再起動** (`ShutdownCoordinator`, `DeferredRestartService`): チャット回答（stream / background）は `BeginReply` で登録。`ApplicationStopping` で実行中 CLI を kill し、`Restart:DrainSeconds`（既定20）まで保存を待つ。停止中に終わった回答は部分テキスト＋`InterruptedNotice` で保存し Web Push「AI 回复被中断」。停止中は `ResilientCliExecutor` が降格せず、モデル失敗も記録しない。systemd は drop-in で `KillMode=mixed`（子 CLI に直接 SIGTERM を送らせない）。遅延再起動は `Restart:PollSeconds`（3）/`MaxDeferMinutes`（30、超過で強制）
- **自動続行** (`ProgressOnlyReplyDetector`): CLI が正常終了しても応答が短い進捗報告だけ（「正在运行，稍等」「接下来我会…」等、`AiSettings:AutoContinue:MaxChars` 既定200、疑問文・コード・エラーは除外）なら、`AiService` が一度だけ「继续，并给出结果」で再実行して連結。`AiSettings:AutoContinue:Enabled=false` で無効
- **無出力ウォッチドッグ**: `AiSettings:FirstOutputTimeoutSeconds:{provider}`（ホットリロード可）を設定したプロバイダーは、その時間 stdout/stderr が無ければ kill して失敗扱い（`ResilientCliExecutor` が降格）。現在は `opencode: 180` のみ。JSON モードの CLI は完了まで正常に無出力なので有効にしないこと
- opencode は npm 版（1.x）が無料枠切れ時に無出力でハングすることがある。curl 版（`~/.opencode/bin`、2.x）を PATH 先頭に置くのを推奨
