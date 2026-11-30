# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Commands

```bash
# Build
dotnet build Hyperion

# Run (http://localhost:5000)
dotnet run --project Hyperion

# Test
dotnet test Hyperion.Tests

# Production-style restart (never start dotnet directly). Default is a deferred restart: after building it creates
# Hyperion/.restart-requested, and DeferredRestartService exits on its own once no reply is in progress
# (including the reply of the AI that ran this command) → systemd restarts the service
./restart.sh
# Immediate restart (in-progress replies are saved with an interruption notice). For humans only; AI agents must not use it
./restart.sh --now

# Add an EF Core migration when the schema changes (never delete chat.db)
dotnet ef migrations add <Name> --project Hyperion
```

## Database and configuration

- `Hyperion/chat.db` (the `appsettings.json` default) is for development. The production DB lives outside the repository and is set via the `ConnectionStrings__DefaultConnection` environment variable (systemd drop-in etc.). `*.db` is gitignored. Protection rules: see "Database protection" in AGENTS.md (no deletion, no DROP, no unconditional DELETE).
- `docs/schema.sql` (no data) is the reference for table definitions.
- On startup `ApplicationExtensions.InitializeDatabaseAsync` applies `Migrations/` with `Database.MigrateAsync()` (old DBs created by `EnsureCreated` get the `InitialCreate` baseline registered automatically). Old migrations such as `AddPaperTrading` are history of split-off features; do not remove them.
- If no admin user exists one is created: password from `ADMIN_INITIAL_PASSWORD`; if unset, `admin123` in Development, otherwise a random password printed to the log once.
- **This repository is public.** Environment-specific values (domain, VAPID keys, absolute CLI paths, `FileManager:AllowedRoots`, etc.) go in `Hyperion/appsettings.Local.json` (gitignored), never back into `appsettings.json`. Do not commit `memory/`, `memory-embeddings.db`, `cache/` or logs either.

## Architecture

**Backend**: ASP.NET Core 10 Minimal API. `Program.cs` only registers services (`Extensions/ServiceExtensions.cs`) and calls `app.MapXxxEndpoints()`. The real logic is in the static classes under `Endpoints/` and in `Services/`.

**Endpoints** (`Program.cs` calls 12 `MapXxxEndpoints()`):
- `AuthEndpoints` — login/register/logout, Passkey (FIDO2, `PasskeyService`), password change, routing of `/` and `/about`
- `ChatEndpoints` — session management, SSE streaming (`/api/chat/stream`), background runs (`/api/chat/background`, `BackgroundChatJobRegistry`), provider/model selection (`/api/models`, `/api/providers/health`)
- `MemoryEndpoints`, `SkillEndpoints`, `CliEndpoints`, `ProjectEndpoints`, `InputHistoryEndpoints`, `TodoEndpoints`, `NotesEndpoints`, `FileManagerEndpoints`, `NotificationEndpoints` (Web Push subscriptions), `AttachmentEndpoints`
- Split into separate projects on 2026-10-25 (do not bring them back): paper trading, vocabulary book, English course, asset management, photo management. Cooperative multi-agent (DAG), Harness, SignalR, Council, Pulse etc. are not part of the public version either

**Data layer**: EF Core + SQLite (`Data/AppDbContext.cs`). `Models/`: `User`, `Message` (with `ChatSession`), `AgentStep`, `AgentProfile`, `Project` (per-project AI settings via `SystemPrompt`/`PreferredProvider`/`PreferredModel`/`PreferredVariant`), `LongTermMemory`, `SessionMemory`, `Skill`, `Note`, `TodoItem`, `InputHistory`, `Attachment`, `PushSubscription`, `UserPasskey`.

**AI integration** (`Services/AiService.cs`, `AiPromptService.cs`, `AiResponseProcessor.cs`):
- `GetResponseAsync` / `GetResponseStreamAsync` — normal chat. CLI execution is `Services/Infrastructure/CliExecutorService.cs` (`ICliExecutor`), wrapped by `ResilientCliExecutor` for fallback
- **Runtime security boundary**: every CLI run gets `isAdmin ? ExecutionProfile.Workspace : ExecutionProfile.ReadOnly` (non-admins are read-only). Permission isolation is this profile, not regexes
- **Assistant tools** (`AssistantToolService`): parses `<tool_call>{...}</tool_call>` in replies and runs `create_todo` / `save_note` / `save_memory`
- **Policies**: `pipelines/policies/*.md` are injected into the system prompt (`AiPromptService`; read from the working directory if missing in bin/). `completion.md` is the "do not end with a progress note / end without waiting after restart.sh" rule. Other files in `pipelines/` are leftovers of the old Harness
- **Prompt language**: fixed instructions, structural headings (`[CONVERSATION HISTORY]`, `[USER LONG-TERM MEMORY]`, etc.), title generation, policies, agent docs (`AGENTS.md`, `CLAUDE.md`, `GEMINI.md`) and `SKILL.md` files are all English (enforced by `PromptLanguageTests`). The reply language follows the user. The persona (`SystemPrompts:Default`/`AssistantName`) lives in `appsettings.Local.json`; when unset, `AiPromptService.DefaultPersona` (a generic, unnamed persona) is used. Old Japanese headings remain in `PromptPrefixes` only to strip echoes
- Settings are `AiSettings` in `appsettings.json` (`DefaultProvider`, `FallbackProvider`, `TimeoutSeconds`, `ChatTimeoutSeconds`, `AgentTimeoutSeconds`, `FirstOutputTimeoutSeconds`, `Resilience`, `ContextCompaction`, `AntigravityFallbackModels`, `MemoryConsolidation`, `SystemPrompts`). Timeouts are inactivity-based

**Fallback** (`ResilientCliExecutor`, `ProviderHealthService`, `ProviderHealthProbeService`, `CliQuotaService`): a provider that fails `FailureThreshold` times in a row or hits its quota is put on cooldown and requests move to the next one in `AiSettings:Resilience:FallbackChain` (default `antigravity → claude → codex → opencode → dsh`). `AnnounceFallback` makes the downgrade visible in the reply.

**Frontend** (`wwwroot/`): HTMX + Tailwind CSS + DaisyUI. The server returns HTML fragments (some JSON APIs). Markdown is rendered client-side with `marked.js`. PWA (`manifest.json`, `sw.js`). `index.html` loads JS in the order `js/core.js` → `js/chat.js` → `js/views.js` → `js/ops.js` (they reference each other through globals, so keep the order; any change needs a browser regression check). CSS is `css/app.css` and `css/app-late.css`. Bump the `?v=` in referencing URLs when content changes (`.js/.css` are cached for 1 hour). i18n is `translations.js`, Web Push is `push-notifications.js`.
- `about.html` — top page for logged-out users; `architecture.html` — design article. Each is a single file switching between Japanese/Chinese/Korean/English (default Japanese, `?lang=ja|zh|ko|en` and `localStorage`). Keep their content consistent with the public code

**Background services**: `ReminderService` (Web Push for Todo due dates), `ProviderHealthProbeService` (periodic probes of providers on cooldown), `EmbeddingWarmupService` (backfills embeddings 15 seconds after startup).

**Notifications**: inside the app only Web Push (`WebPushService`, VAPID keys in `appsettings.Local.json`), sent on reply completion and for reminders. Email is used only for login 2FA codes (`SmtpEmailSender`, `Email` section in `appsettings.Local.json`); there is no SNS integration.

## Key Patterns

- **Memory injection**: `BuildSystemPromptAsync` → `MemorySearchService.SearchAsync`. Up to 200 FTS5 (`tokenize='trigram'`) candidates via `BuildFtsMatchQuery` (OR of terms with 3+ chars; CJK runs split into 3-grams), re-ranked by `CalculateRefinedScore`. With `Memory:Embedding:Enabled=true`, `Services/Memory/HybridMemoryRanker` builds a vector ranking through an OpenAI-compatible `/v1/embeddings` and fuses it with RRF. Vectors live in the sidecar `memory-embeddings.db` (invalidated by `UpdatedAt`, backfilled in the background). The embedding server is `tools/embedding-server/server.py` (fastembed `paraphrase-multilingual-MiniLM-L12-v2`, 384 dims, default `127.0.0.1:8091/v1`). On failure it falls back to keywords only. The search query is the current message (if under 60 chars, the last 600 chars of the preceding context are appended; `AiPromptService.BuildRetrievalQuery`). It fetches `maxResults×4` candidates, then `MemorySimilarity.Diversify` (character-trigram Jaccard ≥ 0.6 / containment ≥ 0.85) removes near-duplicates and keeps the top 5
- **Time, type and evidence**: `LongTermMemory` has `FactType` (world/experience/preference/opinion), `OccurredAt` and `EvidenceCount` (+1 when a near-duplicate is merged). If the query contains a time expression (e.g. "yesterday", "last week", "last month", "2026-10" in Chinese, Japanese or English; `TemporalQueryParser`), a time channel is also fused with RRF (`HybridMemoryRanker.FuseMany`). When injected, `MemoryPromptFormatter` prefixes `[date · type · ×N]`
- **Dual memory store**: `memory/user_{id}/*.md` is the source of truth; `LongTermMemories` is a search mirror (linked by the `SourceFile` column). On first cache load `MemoryFileService.ReconcileDbAsync` reconciles files with the DB. Bulk near-duplicate cleanup: `POST /api/memories/dedupe?dryRun=true|false`
- **Automatic memory consolidation**: after each reply `MemoryConsolidationService.TryConsolidateAsync` runs fire-and-forget and merges with existing memories by similarity (`MemorySimilarity`). Provider: `MemoryConsolidation:Provider`, or `DefaultProvider` when empty
- **Skill injection**: `MemorySearchService.SearchSkillsAsync` matches the current message against `Skill.TriggerKeywords` (word boundaries for ASCII, substring for CJK, global when empty). File-based skills are loaded by `SkillManagerService` from `AgentSkills/System/*/SKILL.md` (bundled) and `AgentSkills/User/` (`AgentSkills:BasePath` overrides the location)
- **Project context**: linked through `ChatSession.ProjectId`. `Project.RootPath` becomes the CLI working directory, `Project.SystemPrompt` and `Agents` are injected into the system prompt, and `Preferred*` override provider/model
- **Conversation history budget**: `TriggerChars`/`HistoryLimit`/`PerMessageChars`/`RecentMessages`/`HistoryBudgetChars` in `AiSettings:ContextCompaction` can be overridden per provider with `Providers:{provider}:*` (smaller for lmstudio/llamacpp). Compaction summaries use a handoff-note format (Goal / Constraints (verbatim) / Decisions / Tried / Current state / Open items), `ConversationCompactionService`
- **Authentication**: cookie auth + BCrypt, Passkey (FIDO2; set `Fido2:ServerDomain`/`Origins` to the production domain in `appsettings.Local.json`). Optional per-user email 2FA (`User.TwoFactorEnabled`, `EmailTwoFactorService`): 6-digit code, 5-minute lifetime, 60-second resend cooldown, 5 failed attempts max, challenges kept in `IMemoryCache` (a restart invalidates pending codes). Passkey sign-in skips it. Enabling requires SMTP to be configured. Form POSTs use `.DisableAntiforgery()`
- **CSRF**: `Middleware/OriginCsrfMiddleware.cs` checks Origin (or Referer if absent) against Host for cookie-bearing POST/PUT/PATCH/DELETE (403 on mismatch). Non-browser clients without either header pass. `Security:Csrf:Mode` = Enforce/LogOnly/Off, `Security:Csrf:AllowedOrigins`
- **Path safety**: file operations go through `SafePathResolver` and are limited to `FileManager:AllowedRoots`
- **HTML rendering**: fragments are built inside endpoints, with content `HtmlEncode`d

## AI Provider

- **CLI type** (`Services/Infrastructure/Adapters/*ProviderAdapter.cs`, `IProviderAdapter`): `antigravity` (agy) / `claude`, `claudecode` / `codex` / `copilot` / `opencode` / `dsh` (DeepSeek Harness, `dsh --profile headless --json`). Output parsing is in `Services/Infrastructure/Parsing/`. Unknown providers use the `DefaultProvider` adapter; `GenericFallback` is last. Argument lists are pinned byte-for-byte by `ProviderAdapterGoldenTests` (update the tests deliberately when changing them)
- **HTTP type** (`OpenAiCompatibleProvider.cs`, no CLI subprocess): `deepseek` (direct DeepSeek API, SSE) / `lmstudio` / `llamacpp` (local models, `/v1/chat/completions`). HttpClients are registered in `ServiceExtensions`
- DeepSeek can be used three ways: the `dsh` CLI, the `deepseek` API, and OpenCode's free model (`OpenCodeDefaultModel: opencode/deepseek-v4.1-flash-free`)
- Defaults: `DefaultProvider: antigravity`, `FallbackProvider: claude` (hard fallback when unconfigured: `?? "opencode"`). CLIs are found on PATH or via `CliPaths:*` (`appsettings.Local.json`)
- **antigravity model auto-fallback**: `AntigravityModelRegistry` gets the model list from `antigravity models` (cached 30 minutes, also feeds the front-end dropdown via `GET /api/models`). On `RESOURCE_EXHAUSTED`/429, a rejected model ID, or an empty reply with exit 0, that model is excluded until `Resets in …` and the request is retried with `AntigravityFallbackModels` → the live list (for streams, only failures before any output)

## CLI process management (CliExecutorService)

- Every provider is single-shot (a new process per request). Stdin-type CLIs start with an empty `-p ""`, get the prompt on stdin and start processing at EOF. Because they wait for EOF, one process cannot serve multiple requests
- **Warm pool** (`_warmPool`, `SupportsPreWarm`): only CLIs that accept both prompt and system prompt on stdin. `opencode`/`dsh`/`copilot`/`antigravity`/`claude`/`claudecode` need arguments at launch and are excluded (in practice only codex etc.). Key is `{provider}_{workingDir}_{outputFormat}`; a dead warm process falls back to a cold start
- **Concurrency slots**: shared `CliSettings:MaxConcurrentProcesses` (code default 4, 6 in `appsettings.json`); background work is capped by `MaxConcurrentBackgroundProcesses` (default 2, configured 4). Wrap new background CLI calls in `using var backgroundWorkload = CliWorkload.Background();` (AsyncLocal)
- **Stop and restart** (`ShutdownCoordinator`, `DeferredRestartService`): chat replies (stream / background) register with `BeginReply`. On `ApplicationStopping` running CLIs are killed and saving is awaited for up to `Restart:DrainSeconds` (default 20). Replies that end during shutdown are saved as partial text + `InterruptedNotice` and an "AI reply interrupted" Web Push is sent. During shutdown `ResilientCliExecutor` does not downgrade and does not record model failures. systemd uses `KillMode=mixed` via drop-in (so it does not SIGTERM child CLIs directly). Deferred restart: `Restart:PollSeconds` (3) / `MaxDeferMinutes` (30, forced after that)
- **Auto-continue** (`ProgressOnlyReplyDetector`): if a CLI exits normally but the reply is only a short progress note (e.g. "running, please wait" or "next I will…" in Chinese, Japanese or English; `AiSettings:AutoContinue:MaxChars` default 200; questions, code and errors are excluded), `AiService` re-runs once with `ProgressOnlyReplyDetector.ContinuePrompt` and concatenates the result. Disable with `AiSettings:AutoContinue:Enabled=false`
- **No-output watchdog**: for providers with `AiSettings:FirstOutputTimeoutSeconds:{provider}` (hot-reloadable), the process is killed and counted as a failure if there is no stdout/stderr for that long (`ResilientCliExecutor` downgrades). Currently only `opencode: 180`. Do not enable it for JSON-mode CLIs, which legitimately print nothing until done
- The npm build of opencode (1.x) can hang without output when the free quota runs out. Putting the curl build (`~/.opencode/bin`, 2.x) first on PATH is recommended
