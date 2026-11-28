# AiChatApp 改进优化详细设计书

- 版本：1.0（2026-07-04）
- 基线：`feature/hyperion-improvements` 分支，commit `fd60838`
- 范围：后端（ASP.NET Core 10 Minimal API）、CLI 集成层、数据层、后台服务、工程化基础设施

---

## 1. 现状评估摘要

项目整体架构清晰（Endpoints 分层、Services 分域、Harness 管道化），近期已修复多项并发与孤儿资源问题。但审查发现以下结构性风险，按影响排序：

| # | 问题 | 位置 | 优先级 |
|---|------|------|--------|
| 1 | 文件管理器 `root` 参数可读写主机任意路径 | `Endpoints/FileManagerEndpoints.cs:162` | P0 |
| 2 | 非管理员也能触发服务器重启 | `Endpoints/AuthEndpoints.cs:180` | P0 |
| 3 | VAPID 私钥等机密提交在仓库中 | `appsettings.json:63` | P0 |
| 4 | 非管理员"代码修改拦截"仅靠正则黑名单，可被绕过 | `Services/AiService.cs:336` | P0 |
| 5 | 预热池进程泄漏 + 预热进程缺少 `--model` 参数 | `Services/Infrastructure/CliExecutorService.cs:78,360` | P1 |
| 6 | HTTP 请求取消不会终止 CLI 子进程 | `CliExecutorService.cs` 全体 | P1 |
| 7 | `EnsureCreated` + 手写 `ALTER TABLE`（500 行）难以维护 | `Extensions/ApplicationExtensions.cs` | P1 |
| 8 | 零测试、零 CI | 仓库全体 | P1 |
| 9 | 死配置：`PreWarmPoolSize` / `MaxConcurrentProcesses` / `CheckIntervalMinutes` 未被任何代码引用 | `appsettings.json:72-73,77` | P1 |
| 10 | CLI 输出解析为 160 行启发式巨函数，脆弱且不可测 | `CliExecutorService.cs:704` | P2 |
| 11 | 记忆检索为纯关键词匹配，无 FTS/向量索引 | `Services/MemorySearchService.cs` | P2 |
| 12 | 仓库卫生：`chat.db` 被跟踪、根目录 20+ 份散乱文档、`chat.db `（带尾随空格）等杂物 | 仓库根 | P2 |
| 13 | 无健康检查、无指标输出 | `Program.cs` | P2 |

以下各章给出逐项详细设计。

---

## 2. P0-1 文件管理器路径安全重构

### 2.1 问题分析

`GetSafePath`（`FileManagerEndpoints.cs:162`）存在三个叠加漏洞：

1. **`root` 完全由请求方控制**：`?root=/` 即可把"安全基线"改成整个文件系统，`GET /api/files/content?root=/&path=etc/passwd` 可读任意文件；`POST /api/files` 可写任意文件（等同于远程任意文件写入 → RCE）。
2. **前缀比较绕过**：`fullPath.StartsWith(baseDir)` 未加目录分隔符边界，`/home/ubuntu/ws-evil` 能通过 `/home/ubuntu/ws` 的检查。
3. **权限面过宽**：整组端点仅 `RequireAuthorization()`，而注册端点（`/api/auth/register`）对外开放——任何人注册账号即可获得文件系统读写。

### 2.2 设计

**新增服务 `SafePathResolver`**（`Services/Infrastructure/SafePathResolver.cs`）：

```csharp
public class SafePathResolver
{
    private readonly List<string> _allowedRoots; // 来自配置，启动时规范化

    public SafePathResolver(IConfiguration config, AppDbContext db)
    {
        // 白名单 = FileManager:AllowedRoots 配置 + 所有 Project.RootPath
        _allowedRoots = config.GetSection("FileManager:AllowedRoots").Get<string[]>()
            ?.Select(NormalizeDir).ToList() ?? new();
    }

    /// 返回 null 表示拒绝。root 只允许取白名单内的值，不再信任任意字符串。
    public string? Resolve(string? requestedRoot, string? relativePath)
    {
        var root = _allowedRoots.FirstOrDefault(r =>
            requestedRoot == null || NormalizeDir(requestedRoot) == r);
        if (root == null) return null;

        var full = Path.GetFullPath(Path.Combine(root, relativePath ?? ""));
        // 关键：边界比较必须带目录分隔符，防止 /ws-evil 通过 /ws 前缀检查
        return full == TrimEndSep(root) || full.StartsWith(root, StringComparison.Ordinal)
            ? full : null;
    }

    private static string NormalizeDir(string p) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) + Path.DirectorySeparatorChar;
}
```

**配置追加**（`appsettings.json`）：

```json
"FileManager": {
  "AllowedRoots": [ "/home/ubuntu/ws" ],
  "WriteRequiresAdmin": true,
  "MaxReadBytes": 2097152
}
```

**端点改造**：

- `GET /api/files`、`GET /api/files/content`：`Resolve()` 返回 null → `403`，错误信息不回显完整路径（当前 `BuildErrorHtml($"Directory not found: {safePath}")` 泄漏服务器路径结构）。
- `POST /api/files`、`/upload`、`DELETE`：追加 `.RequireAuthorization("AdminOnly")`（或由 `WriteRequiresAdmin` 配置控制）。
- `content` 读取上限 `MaxReadBytes`，超限返回截断提示（当前 `ReadAllTextAsync` 可被大文件打爆内存）。
- 若需要"浏览项目目录"，`root` 改为传 **projectId**，服务端查 `Project.RootPath` 后再进 `Resolve()`，前端不再拼接绝对路径。

### 2.3 验收标准

- `?root=/etc&path=passwd`、`?path=../../etc/passwd`、`root=/home/ubuntu/ws-evil` 全部 403。
- 非管理员 POST/DELETE 返回 403。
- 现有前端文件管理页在白名单目录内功能不变。

---

## 3. P0-2 管理端点与机密治理

### 3.1 重启端点

`AuthEndpoints.cs:180` 的 `/api/admin/restart` 路径带 `admin` 字样但只挂了 `RequireAuthorization()`，任何登录用户可触发；且以 `cd .. && ./restart.sh` 相对路径执行，取决于进程 CWD，脆弱。

**设计**：

- 改为 `.RequireAuthorization("AdminOnly")`。
- 用 `IHostApplicationLifetime.StopApplication()` 优雅退出，由 systemd / 外层 `start.sh` 负责拉起（重启逻辑不该由应用内 shell-out 实现）。如必须保留脚本方式，脚本路径从配置读取绝对路径。
- 顺带审计所有 `app.Map*`：凡 `/api/admin/*` 前缀统一挂 `AdminOnly`（建议用一个 `MapGroup("/api/admin").RequireAuthorization("AdminOnly")` 收口，防止将来再漏）。
- `DELETE /api/admin/users/{id}` 补上"禁止删除自己"的检查（代码中的注释 `AuthEndpoints.cs:170-172` 已经意识到这一点但没实现）：注入 `ClaimsPrincipal` 比较 `NameIdentifier` 即可。

### 3.2 机密外置

当前 `appsettings.json` 中的 `WebPush:VapidPrivateKey` 是真实私钥且已入库 git 历史。

**设计**：

1. 机密项迁移到环境变量（生产）+ `dotnet user-secrets`（开发）：`WebPush:VapidPrivateKey`、`ADMIN_INITIAL_PASSWORD`（已支持）。
2. **轮换**现有 VAPID 密钥对（历史已泄漏，仅删除文件不够），推送订阅需引导重新订阅。
3. `appsettings.json` 中该字段留空并注释来源；`appsettings.Development.json` 加入 `.gitignore`（若含本机机密）。
4. 登录端点加固：
   - Cookie 选项补 `options.Cookie.SameSite = SameSiteMode.Lax; options.Cookie.HttpOnly = true;`（`ServiceExtensions.cs:64`）。
   - 登录失败限流：用 ASP.NET Core 内建 `AddRateLimiter`，对 `/api/auth/login` 按 IP 施加固定窗口（如 10 次/分钟），防爆破。
   - 开放注册加开关 `Auth:AllowRegistration`（默认 false），个人部署场景下关闭注册面。

---

## 4. P0-3 非管理员执行边界：从"正则拦截"到"能力降级"

### 4.1 问题分析

`AiService.IsCodeModificationRequest`（`AiService.cs:336-371`）试图用正则黑名单阻止非管理员让 AI 改代码，但：

- **绕过成本≈0**："帮我优化一下那个东西"、Base64、拼写变体、或在多轮对话中拆分意图，都不会命中。
- **误伤严重**：非管理员问"这段 fix bug 的思路对吗"也会被拒绝。
- 而底层 CLI 一律以 `--dangerously-skip-permissions` / `--yolo` / `--allow-all-tools` 运行（`CliExecutorService.cs:531,550,568,574,592,615`），一旦绕过正则即获得主机级任意执行。**正则不是安全边界，进程能力才是。**

### 4.2 设计：Provider 执行档位（ExecutionProfile)

在 `ICliExecutor.ExecuteAsync/ExecuteStreamAsync` 增加参数 `ExecutionProfile profile`（enum: `ReadOnly` / `Workspace` / `Privileged`），由调用方根据用户身份决定：

| 档位 | 适用 | claude | codex | opencode | gemini/antigravity |
|------|------|--------|-------|----------|--------------------|
| `ReadOnly` | 非管理员聊天 | `--permission-mode plan`（替代 `--dangerously-skip-permissions`） | `exec --sandbox read-only` | 移除 `--dangerously-skip-permissions`，改 `--permission deny-write`（按 CLI 实际支持调整） | 移除 `--yolo` |
| `Workspace` | 管理员项目会话 / Pulse | 现状参数 + `WorkingDirectory=项目根` | 现状 | 现状 | 现状 |
| `Privileged` | 显式管理操作 | 现状 | 现状 | 现状 | 现状 |

落点：

- `SetupProcessInfo(...)` 增加 `profile` 参数，各 provider 分支内按档位拼装参数（`CliExecutorService.cs:497`）。
- `AiService.GetResponseAsync/GetResponseStreamAsync/CooperateAsync`：`isAdmin ? Workspace : ReadOnly`。
- **保留**正则拦截但降级为"体验层提示"（提前告知用户无权限），不再承担安全职责；`ReadOnly` 档位下即便模型尝试写文件，CLI 自身会拒绝。
- 若某 CLI 无只读模式，则该 provider 对非管理员直接不可选（`GetAvailableAgentsAsync` / 前端 provider 下拉过滤）。
- 追加纵深防御（可选二期）：非管理员会话的 `WorkingDirectory` 指向一次性空目录，而非项目根。

### 4.3 验收标准

- 非管理员用任意措辞诱导模型写文件，最终文件系统无变更（由 CLI 权限模式而非正则保证）。
- 管理员工作流（协作管道、Pulse 自动修复）行为不变。

---

## 5. P1-1 CliExecutorService 预热池与进程生命周期修复

### 5.1 缺陷清单

1. **预热进程参数不完整（功能性 bug）**：`ExecuteSingleShotAsync` 的 `warmKey` 含 `model`（`:360`），但 `SchedulePreWarm → SetupProcessInfo(provider, workingDirectory, outputFormat, agentMode, persistent:false)`（`:84`）**不传 `model`/`variant`/`thinking`/`systemPrompt`**。带 model 的请求会认领一个没加 `--model` 参数的预热进程 → 实际用了默认模型，且难以察觉（结果里的 model 字段反而会回填真实值，掩盖问题）。
2. **进程泄漏（资源 bug）**：warmKey 含 `workingDirectory`，而 Pulse 每次跑在一次性 worktree 目录（`PulseActionService`）。每个 worktree 请求结束后都会 `SchedulePreWarm` 一个以该临时目录为 key 的进程，该 key 永远不会再被认领——闲置 CLI 进程（各自是一棵 Node 进程树）无限累积，直到应用退出才在 `Dispose` 里统一 kill。
3. **死配置**：`CliSettings:PreWarmPoolSize=2`、`MaxConcurrentProcesses=4` 在代码中零引用；CLI 并发实际无上限，重负载下可同时孵化任意多个重型 CLI 进程。

### 5.2 设计

**预热池改造**（仍在 `CliExecutorService` 内，替换裸 `ConcurrentDictionary<string, Process>`）：

```csharp
private sealed record WarmEntry(Process Process, DateTime CreatedAt);
private readonly ConcurrentDictionary<string, WarmEntry> _warmPool = new();
private readonly Timer _reaper; // 每 60s 扫一次
```

- **Key 修正**：`warmKey` 只包含真正参与 `SetupProcessInfo` 预热调用的维度。两种方案取其一：
  - (a) `SchedulePreWarm` 透传 `model/variant/thinking`，key 维持现状；
  - (b) key 去掉 `model`，预热只做"无 model 参数"的默认形态，带 model 的请求一律冷启动。
  - **推荐 (a)**：改动小、收益不缩水。`systemPrompt` 因 claude 系不预热（`SupportsPreWarm` 已排除）无需处理。
- **TTL 回收**：`_reaper` 定时器把 `CreatedAt` 超过 `CliSettings:WarmProcessTtlSeconds`（默认 300s）的条目 `Kill(entireProcessTree: true)` 并移除。彻底解决 worktree 泄漏。
- **池容量**：`_warmPool.Count >= PreWarmPoolSize` 时 `SchedulePreWarm` 直接跳过（终于用上死配置）。
- **预热开关**：`workingDirectory` 位于 worktree 临时区（`PulseActionService` 传入时带标记，或路径前缀判断）时不预热——一次性目录预热注定浪费。

**全局并发闸门**：

```csharp
private readonly SemaphoreSlim _processGate; // 容量 = CliSettings:MaxConcurrentProcesses
```

`ExecuteSingleShotAsync` / `ExecuteStreamAsync` 启动进程前 `await _processGate.WaitAsync(ct)`，`finally` 释放。使 `MaxConcurrentProcesses` 生效，防止聊天 + Pulse + Council 并发时进程风暴。

### 5.3 取消传播（对应问题 6）

`ICliExecutor` 两个方法签名追加 `CancellationToken ct = default`：

- 端点层把 `HttpContext.RequestAborted` 传入（`ChatEndpoints` 的 SSE 流尤其重要——用户关掉页面后，当前 CLI 进程会继续跑满 timeout，最长 7200s）。
- `ExecuteStreamAsync` 内：`ct.Register(() => { try { process.Kill(true); } catch {} })`；`ReadLineAsync(ct)`。
- `ExecuteSingleShotAsync` 内：轮询循环里检查 `ct.IsCancellationRequested` → kill。
- 后台调用方（Pulse、Consolidation）传各自的 stoppingToken，应用关闭时不再留孤儿 CLI 进程树。

### 5.4 验收标准

- 指定 model 的请求命中预热进程后，进程启动参数含 `--model`（用日志断言）。
- Pulse 在 worktree 中跑完一轮后，`pgrep -f opencode` 数量不随轮次增长。
- SSE 客户端断开 5 秒内对应 CLI 子进程树退出。

---

## 6. P1-2 数据层：迁移到 EF Core Migrations

### 6.1 问题分析

`ApplicationExtensions.InitializeDatabaseAsync`（517 行）用 `EnsureCreated()` + 手写 `PRAGMA table_info` / `ALTER TABLE` / `CREATE TABLE IF NOT EXISTS` 维护 schema：

- 手写 DDL 与模型类**双源维护**，已出现漂移风险（如 `ProjectPulseLedgers` 的 DDL 与 `Models/ProjectPulseLedger.cs` 必须人肉同步）。
- `EnsureCreated()` 与 Migrations 互斥，现在切换成本随每张新表递增。
- 无法表达列改名/类型变更/删列，只能加列——技术债单向累积。

### 6.2 设计

**迁移步骤**（一次性，约半天）：

1. `dotnet ef migrations add InitialBaseline` 生成与当前模型一致的迁移。
2. 对**存量库**做基线标记：首次启动时若检测到旧库（存在 `Users` 表但无 `__EFMigrationsHistory`），直接 `INSERT INTO __EFMigrationsHistory` 写入 baseline 记录（EF 官方 "adopting migrations on existing database" 做法），不重建数据。
3. `InitializeDatabaseAsync` 收缩为：`db.Database.Migrate()` + admin 种子 + PipelineLoader 初始化 + 策略文件 watcher（后两者建议顺带挪出——见 6.3）。全部 `ALTER TABLE`/`CREATE TABLE` 代码删除。
4. CLAUDE.md 的 "rm chat.db 再启动" 工作流替换为 `dotnet ef migrations add Xxx && dotnet run`（开发时也可保留删库快捷方式，二者不冲突）。

**索引**：现有手写索引全部转为 `OnModelCreating` 中的 Fluent API（`HasIndex`），随迁移生成。

### 6.3 附带重构

`InitializeDatabaseAsync` 中与"数据库初始化"无关的两块各归其位：

- PipelineLoader 初始化 + 热重载 → `PipelineLoaderService` 实现 `IHostedService.StartAsync`。
- 策略文件 `FileSystemWatcher`（`ApplicationExtensions.cs:505-516`，目前是裸 new、无人持有引用、依赖 GC 不回收的侥幸）→ 移入 `AiPromptService` 或注册为 singleton 并实现 `IDisposable`。

### 6.4 验收标准

- 旧 `chat.db` 直接用新版本启动，数据完好、`__EFMigrationsHistory` 有 baseline 记录。
- 新增一列的流程 = 改模型 + `migrations add`，不再触碰 ApplicationExtensions。

---

## 7. P1-3 测试与 CI 基础设施

### 7.1 设计

**测试项目** `AiChatApp.Tests`（xUnit + FluentAssertions），首批目标选"纯逻辑、无进程依赖、bug 密度高"的单元：

| 被测对象 | 用例要点 |
|----------|----------|
| `SafePathResolver`（第 2 章新建） | 遍历攻击矩阵：`../`、绝对路径、前缀相似目录、符号链接 |
| `WorkSummaryStreamFilter`（`AiService.cs:374`） | 跨 chunk 边界的 `---`/`###` 分割、误判回吐、Flush |
| `CliExecutorService.ParseCliOutput` / `TryParseJsonElement` | 各 provider 真实输出样本固化为 fixture（claude stream-json、opencode step 事件、gemini candidates、错误对象） |
| `JsonUtils.ExtractAllJsonObjects` | 混合文本/嵌套/截断 JSON |
| `MemorySearchService` | 三段优先级排序（标签全匹配→部分→内容） |
| `AiService.IsCodeModificationRequest` | 中/日/英误伤与命中样本（降级为提示层后仍需回归） |

`ParseCliOutput` 目前是 private——提为 `internal` + `InternalsVisibleTo`，不为测试而公开 API。

**集成测试**：`WebApplicationFactory` + SQLite in-memory，覆盖认证流（登录/未授权 401/非管理员访问 AdminOnly 403）与文件管理器 403 矩阵。`ICliExecutor` 已是接口，注入 fake 即可让聊天端点测试不依赖真实 CLI。

**CI**（`.github/workflows/ci.yml`）：`dotnet build -warnaserror` + `dotnet test` + `dotnet format --verify-no-changes`。项目启用 `<Nullable>enable</Nullable>`（若尚未）与 `<TreatWarningsAsErrors>`。

---

## 8. P2-1 CLI 输出解析策略化

### 8.1 设计

`TryParseJsonElement`（`CliExecutorService.cs:704-861`）把 6 种 provider 的 JSON 方言揉在一个函数里，每接一个新 CLI 都在其中叠加分支，且 token 统计的 `isIncremental` 语义混杂。

引入解析器策略（放 `Services/Infrastructure/Parsing/`）：

```csharp
public interface ICliOutputParser
{
    bool CanHandle(string provider);
    // 输入一行/一个 JSON 对象，输出增量事件
    CliEvent? Parse(JsonElement root);
}
public record CliEvent(string? TextDelta, string? FinalText, string? Model,
                       TokenUsage? Usage, string? Error);
```

- 实现：`ClaudeStreamJsonParser`、`OpencodeJsonParser`、`CodexJsonParser`、`CopilotParser`、`GeminiParser`、`GenericFallbackParser`（保底沿用现启发式）。
- `ProviderRegistry`（已存在于 `Services/Infrastructure/`）负责 provider → parser 的映射，与 `SetupProcessInfo` 的参数拼装逻辑一起收口，使"新增一个 CLI provider"变成注册一个类，而非改 3 处巨函数。
- `ExecuteStreamAsync` / `ParseCliOutput` 的 JSON 分支全部改为 `parser.Parse(root)`，函数体各缩到 ~40 行。
- fixture 驱动测试（第 7 章）先行落地，重构期间行为回归有保障。

---

## 9. P2-2 记忆检索升级：SQLite FTS5

### 9.1 设计

`MemorySearchService` 当前是 LIKE/Contains 关键词匹配，记忆量增长后召回与性能都会劣化。SQLite 内建 FTS5 是零新依赖的升级路径：

1. 迁移中创建影子表：

```sql
CREATE VIRTUAL TABLE LongTermMemoriesFts USING fts5(
    Content, Tags, content='LongTermMemories', content_rowid='Id',
    tokenize='trigram'  -- trigram 对中日文无分词依赖，子串即可命中
);
-- 同步触发器 AFTER INSERT/UPDATE/DELETE ON LongTermMemories
```

2. `MemorySearchService.SearchAsync` 改为两级：FTS5 `MATCH` + `bm25()` 排序取 top-N → 现有三段标签优先级作为重排层保留。
3. Skills 检索（`SearchSkillsAsync`）同法可选跟进。
4. 向量检索（sqlite-vec + 本地 embedding）列为远期选项，不进本期——FTS5 已解决 90% 的召回问题且无新进程依赖。

---

## 10. P2-3 配置治理与仓库卫生

### 10.1 配置

- **删除或接线死配置**：`CliSettings:PreWarmPoolSize`、`MaxConcurrentProcesses`（第 5 章接线）、`ProactiveSettings:CheckIntervalMinutes`（接线到 `ProjectPulseService._checkInterval`，`ProjectPulseService.cs:17` 目前硬编码 10 分钟）。
- `GetTimeoutSeconds`（`CliExecutorService.cs:48`）的 provider 枚举列表实际覆盖了全部 provider，`AiSettings:TimeoutSeconds` 基线分支为死代码——简化为 `AgentTimeoutSeconds` 单值或按 provider 字典配置。
- 所有 `AiSettings` 读取收敛为强类型 `IOptions<AiSettings>`（新建 `Options/AiSettings.cs`），消灭散落的 `_config["AiSettings:Xxx"]` 魔法串（`CliExecutorService.cs:37,51`、`AiService.cs:50` 等十余处）。

### 10.2 仓库卫生

- `git rm --cached` 移除已跟踪的忽略对象：`chat.db*`、`system.db*`、`app.log`、`app.pid`、`bin/ obj/`（如被跟踪）、异常文件 `"chat.db "`（尾随空格）。
- 根目录 20+ 份 `*_DESIGN.md` / `*_SPEC.md` / 实验脚本（`test_*.js`、`query_db.csx`、`mmm` 等）归档进 `docs/archive/`，根目录保留 README / CLAUDE.md / AGENTS.md 等活文档。
- `.gitignore` 追加 `cache/`、`logs/`。

---

## 11. P2-4 可观测性

- **健康检查**：`AddHealthChecks().AddDbContextCheck<AppDbContext>()` + 自定义 `CliHealthCheck`（对各 provider 做 `which` 探测 + 最近一次执行成败），暴露 `/healthz`（liveness）与 `/readyz`（含 DB）。
- **指标**：.NET 内建 `System.Diagnostics.Metrics` 即可（不必上全套 OTel）：`cli.executions{provider,outcome}`、`cli.duration`、`cli.tokens{provider,type}`（数据已在 `AgentStep` 中，补一个 Meter 打点即可）、`cli.warm_pool.size`、`pulse.ledger{status}`。
- **结构化日志**：`AddJsonConsole` 或 Serilog 滚动文件（当前 `app.log` 由 shell 重定向产生，无滚动，会无限增长）。

---

## 12. 实施路线图

| 阶段 | 内容 | 依赖 | 预估 |
|------|------|------|------|
| **Phase 1（安全止血）** | §2 文件管理器、§3 管理端点+机密轮换、§4 执行档位 | 无 | 2~3 天 |
| **Phase 2（资源与稳定）** | §5 预热池/并发闸门/取消传播、§10.1 配置接线 | 无 | 2 天 |
| **Phase 3（工程地基）** | §7 测试+CI（fixture 先行）、§10.2 仓库卫生 | 无 | 2 天 |
| **Phase 4（结构演进）** | §6 EF Migrations、§8 解析器策略化 | Phase 3 的测试保障 | 3 天 |
| **Phase 5（体验增强）** | §9 FTS5 检索、§11 可观测性 | §6 的迁移机制 | 2 天 |

原则：Phase 1/2 不做任何重构式改动，只修边界与生命周期，diff 可控、可单独发布；结构性重构（Phase 4）必须在测试网（Phase 3）铺好后进行。

## 13. 风险与回滚

| 风险 | 缓解 |
|------|------|
| 执行档位（§4）依赖各 CLI 的只读/沙箱参数，版本间可能有差异 | 每 provider 落地前用 smoke 脚本验证参数存在；无只读模式的 provider 对非管理员禁用而非降级 |
| EF baseline（§6）对存量库判定失误导致重建 | 迁移前自动备份 `chat.db.bak-{ts}`；baseline 写入逻辑仅在"有 Users 表且无迁移史"时触发 |
| 预热池 TTL（§5）过短导致预热收益消失 | TTL 可配置，默认 300s 已覆盖典型请求间隔；打点 `warm_pool.hit_rate` 观测 |
| FTS5 trigram 索引体积（§9） | 记忆表量级为个人使用（千条级），体积可忽略；如异常可改 unicode61 分词 |
| VAPID 轮换（§3.2）使既有推送订阅失效 | 前端检测推送失败后引导重新订阅；属一次性成本 |
