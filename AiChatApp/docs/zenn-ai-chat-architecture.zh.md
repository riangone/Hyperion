---
title: "VPS 常驻自主 AI 研发平台「Hyperion」的设计与实现"
emoji: "🛰️"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "vps"]
published: false
---

:::message
日文版：`zenn-ai-chat-architecture.ja.md`／四语（日・中・韩・英）切换版：https://ai.0101.click/architecture.html
源代码：https://github.com/riangone/ai-chat
:::

## 核心理念（设计思想）

> **One Hub. Every AI CLI. Always On.**
> 一个中枢，调度所有 AI CLI，全天候常驻。

:::message
**“将 VPS 打造为个人的全生命周期自主 AI 研发与运维中枢（类似个人版 OpenAI dots / Meta Muse），通过 Web / 移动端以最低成本调度各类 AI CLI 与模型。”**
:::

本项目的架构与设计思想，凝聚为以下 **四大核心维度（4 大支柱）**：

| 维度（理念） | 痛点与设计实现 |
|---|---|
| **1. 消除操作摩擦<br/>（免 SSH 与全平台移动化）** | 摆脱终端与 SSH 的环境依赖。通过 Web / PWA，支持关掉页面也能在服务器端跑完的后台执行、SSE 实时流式响应、中断保护、Web Push 与邮件通知，在手机上也能平稳持续推进任务。 |
| **2. 成本与配额最优化<br/>（多 CLI 调度与无缝平替）** | 纯商业 API 费用昂贵，单一 CLI 容易遭遇配额耗尽（Rate Limit）。将已订阅的 CLI 额度（Claude Pro、Codex 等）、免费额度（OpenCode 免费模型、Antigravity CLI）、按量付费 API（DeepSeek API）与本地模型混合组网，**支持单任务内随时任意切换 Provider，并由自动降级链自律接力**。 |
| **3. 从“问答机器人”走向<br/>“全自主研发与运维助手”** | 拒绝隔离受限的无意义对话。赋予 AI 在 VPS 宿主环境中的受控执行权（Workspace / ReadOnly 权限体系）、项目工作区、受限文件管理与长期记忆沉淀（FTS5 + Vector）。直接在 VPS 上完成代码生成、测试构建、systemd / Caddy 上线发布（如 0101.click）与巡检运维。 |
| **4. 架构哲学：轻量、独立、高数据主权** | 拒绝过度工程与重型消息队列，以 ASP.NET Core 10 Minimal API + SQLite + Caddy 单进程、极低资源开销稳定运行。易于移植至 Go、Rust、Python、Node.js 等其他技术栈。生产数据库与机密密钥同代码仓库严格物理隔离，确保绝对的数据主权。 |

## 前言：为什么不用 API，而是用“VPS 上的多个 CLI”

VPS 上的 AI CLI 会越装越多：Antigravity（agy）、Claude Code、Codex、GitHub Copilot、OpenCode、DeepSeek Harness（dsh）等等。可每次都要 SSH 登录、再挑一个 CLI 来用，十分繁琐，在手机上更是难以操作。

**Hyperion**（仓库：`riangone/ai-chat`）就是为解决这个问题而构建的自托管 AI 综合执行环境。

因为是个人使用，没有用微服务或消息队列，而是 ASP.NET Core 10（Minimal API）+ EF Core + SQLite、前端 HTMX + Tailwind CSS + DaisyUI 的单进程结构，前面由 Caddy 终结 HTTPS。整体只是“Web 网关 + 子进程执行 + SSE 推送 + SQLite”，结构简单，**也很容易移植到 Go、Node.js、Python、Rust 等其他语言**。

## 整体结构

```mermaid
flowchart LR
  subgraph Client["客户端"]
    P["手机 (PWA)<br/>Passkey / Web Push"]
    W["电脑浏览器<br/>多会话"]
    M["邮件<br/>VPS 监控・备份"]
  end
  subgraph VPS["VPS"]
    C["Caddy (HTTPS)"]
    A["Hyperion<br/>ASP.NET Core 10"]
    D[("SQLite<br/>对话・记忆・待办")]
    subgraph CLI["CLI（子进程）"]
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
  VPS -.->|监控・备份通知| M
```

- 端点分为 12 个模块（认证、聊天、记忆、技能、CLI、项目、待办、笔记、文件、通知、附件、输入历史）。
- 回复通过 SSE 流式输出。还有关掉页面也会继续运行的“后台执行”，完成后会收到 Web Push。

## 支持的提供商

| 类型 | 提供商 | 说明 |
|---|---|---|
| CLI | `antigravity`（agy） | 默认。通过 `antigravity models` 自动获取模型列表，额度用完时换别的模型重试 |
| CLI | `claude` / `claudecode` | Claude Code，使用订阅额度。系统提示词通过 `--system-prompt` 传入 |
| CLI | `codex` | OpenAI Codex CLI，使用订阅额度 |
| CLI | `opencode` | **有免费模型**（默认 `opencode/deepseek-v4.1-flash-free`，另有 GLM、MiMo 等） |
| CLI | `dsh` | DeepSeek Harness，`dsh --profile headless --json` |
| CLI | `copilot` | GitHub Copilot CLI |
| HTTP | `deepseek` | 直连 DeepSeek API（SSE），支持动态获取模型和思考模式 |
| HTTP | `lmstudio` / `llamacpp` | 本地模型（OpenAI 兼容 `/v1/chat/completions`），完全本地、无额外费用 |

DeepSeek 有三种用法：**dsh CLI（官方 Harness 的 headless 模式）、DeepSeek API（HTTP 直连、流式）、OpenCode 的免费模型**。前两种需要 API Key，OpenCode 用免费额度即可。

各 CLI 的差异（参数、走 stdin 还是参数、JSON 输出格式）都封装在 `IProviderAdapter` 和 `ICliOutputParser` 里。参数列表由 `ProviderAdapterGoldenTests` 按字节固定，意外的改动会被测试发现。

## 核心设计 1：在同一个聊天中途切换提供商

在一个聊天（任务）进行到一半时，也可以随意切换 CLI、API 和模型，接着干活。

能做到这一点，是因为**对话历史保存在应用自己的数据库里，而不是 CLI 的会话里**。每个请求都会启动一个新的 CLI 进程，提示词里每次都注入从数据库拼出来的历史、长期记忆和项目设置。换成哪个 CLI，拿到的都是同样的上下文。

```mermaid
sequenceDiagram
  participant U as 用户
  participant A as Hyperion
  participant DB as SQLite
  U->>A: 提出请求（antigravity）
  A->>DB: 读取历史
  A->>A: 启动 antigravity 并回复
  A->>DB: 保存回复
  U->>A: 继续请求（切换到 codex）
  A->>DB: 读取同一份历史
  A->>A: 启动 codex 接着回复
```

长对话会由 `ConversationCompactionService` 压缩成“交接备忘”格式（Goal / Constraints / Decisions / Tried / Current state / Open items），切换后的模型也能知道之前的来龙去脉。

## 核心设计 2：自动降级

```mermaid
flowchart LR
  AG[antigravity] -->|失败・额度用完| CL[claude] --> CX[codex] --> OC[opencode] --> DS[dsh]
```

- `ResilientCliExecutor` 统计失败次数，连续失败超过 `FailureThreshold`（3 次）或检测到额度用完的提供商会冷却一段时间（一般 300 秒，额度用完 900 秒）。
- 顺序由 `AiSettings:Resilience:FallbackChain` 决定（默认 `antigravity → claude → codex → opencode → dsh`），降级会显示在回复开头。
- Antigravity 检测到 429 / `RESOURCE_EXHAUSTED` 时，会**按模型**切换到别的模型。
- 针对 opencode 这种可能一直不输出就卡住的 CLI，有无输出看门狗（`FirstOutputTimeoutSeconds`，opencode 为 180 秒）。

降级和“核心设计 1”是同一套机制，所以降级后的 CLI 也能直接接上之前的上下文。

## 核心设计 3：进程管理

- 所有提供商都是单次执行（一个请求一个进程）。stdin 型 CLI 把提示词写进 stdin，收到 EOF 后开始执行。
- 启动时就需要参数（系统提示词或模型）的 Antigravity / Claude / OpenCode / dsh / Copilot 每次现启动。只有能从 stdin 同时接收提示词和系统提示词的 Codex 等，才会用预热池提前启动下一个请求要用的进程。
- 并发由 `MaxConcurrentProcesses`（配置值 6）限制，后台任务另有单独的额度（`MaxConcurrentBackgroundProcesses`，配置值 4）。
- 权限用执行配置区分：管理者一定带 `ExecutionProfile.Workspace`（可写），其他人一定带 `ExecutionProfile.ReadOnly`，不靠正则表达式检查。

## 核心设计 4：记忆与助手功能

- **长期记忆**：`memory/user_{id}/*.md` 是正本，数据库里的 `LongTermMemories` 是用于搜索的镜像。在 SQLite FTS5（trigram）的基础上，可选加入向量检索（本地 embedding 服务器），用 RRF 融合排序。也能理解“上周”“2026-10”这类时间表达。
- **自动整合**：每次回复后提取值得记住的事实，与相似的已有记忆合并（累加佐证次数 `EvidenceCount`）。
- **助手操作**：根据回复里的 `<tool_call>` 创建待办、保存笔记、保存记忆。有截止时间的待办由 `ReminderService` 用 Web Push 提醒。

## 核心设计 5：回复不半途中断

让 CLI 跑长任务时，会出现“AI 自己执行重启，连同回复一起消失”“CLI 只汇报了一句进度就结束”之类的中断。为此做了四层防护：

| 对策 | 机制 |
|---|---|
| 延迟重启 | `./restart.sh` 构建后只放一个 `.restart-requested` 标记。`DeferredRestartService` 等到没有进行中的回复后自行退出，由 systemd 重新拉起（每 3 秒检查一次，最长等 30 分钟后强制重启）。AI 自己执行也不会切断自己的回复 |
| 明确标注中断 | 停机时 `ShutdownCoordinator` 终止正在运行的 CLI，把已生成的部分加上“回复被中断”的提示保存，并发送 Web Push（保存最多等 20 秒）。停机造成的失败既不计入降级，也不记为模型故障 |
| 完成规则 | 在系统提示词中注入 `completion.md`，要求“不以进度说明结尾”“执行 restart.sh 后不等待、直接结束” |
| 自动续问 | 如果仍然只回了一句“正在运行，请稍等”这类简短进度说明（默认 200 字以内）就结束，`ProgressOnlyReplyDetector` 会识别出来，自动续问一次并把结果接上 |

## 其他主要功能

| 类别 | 内容 |
|---|---|
| 多会话・后台执行 | 每个会话可单独选择 CLI / 模型；关掉页面后服务器端也会执行到底，完成后用 Web Push 通知 |
| 工作区集成 | 按项目设置工作目录、系统提示词和首选提供商；只能访问允许目录的 Web 文件管理器；附件 |
| 对话压缩 | 长对话压缩成交接备忘格式，控制在各提供商的上下文预算之内 |

## 部署在 VPS 上能做什么

### 自己专属的个人助手

长期记忆、待办、笔记、提醒和 Web Push 都有，可以自建一个像 OpenAI 的 dots、Meta 的 Muse 那样“记得你、随时能叫出来”的助手。所有数据都留在自己的 VPS 上。

### 让 AI 开发、部署、上线和维护

以管理者身份使用时，CLI 可以在 VPS 上的项目目录里写代码、构建、测试，一直做到用 systemd 和 Caddy 发布上线。

```mermaid
flowchart LR
  M["用手机下指令"] --> A["Hyperion"] --> C["CLI 写代码<br/>构建・测试"]
  C --> S["用 systemd + Caddy 发布"]
  S --> O["监控"]
  O -->|异常| E["邮件通知"]
  E -->|请求修复| M
```

这台 VPS 上，包括本站（0101.click）在内的多个 Web 应用和服务，都是按这个流程开发、部署和维护的。

## 通知

- 应用内：**Web Push**（回复完成、提醒）。VAPID 密钥放在 `appsettings.Local.json`。
- VPS 运维侧：监控和备份的**邮件通知**。
- 目前没有 Slack / LINE / Telegram 等 SNS 集成。

## 安全

- Cookie 认证 + BCrypt，Passkey（WebAuthn / FIDO2）。
- 校验 Origin / Referer 的 CSRF 中间件。
- 文件操作经 `SafePathResolver` 限制在 `FileManager:AllowedRoots` 之内。
- 非管理者使用只读执行配置。
- 生产库、VAPID 密钥和本机路径都放在仓库外（systemd 环境变量和 `appsettings.Local.json`），作为开源项目公开也不会混入机密信息。

## 优势

- **成本效率**：横跨订阅的 CLI 额度、OpenCode 免费模型和本地模型，按量付费只用必要的部分。
- **不用 SSH，手机上就能搞定**：打开浏览器就能操作 VPS 上的 CLI，结果通过通知收到。
- **避免厂商锁定**：不依赖单一模型，可以按用途分工，故障或额度用完时自动降级。
- **直连 VPS 环境**：CLI 能直接操作 VPS 上的仓库和工具，不只是聊天，还能成为开发、部署、运维的手脚。
- **数据自主、运维轻量**：对话、记忆、向量都在自己的 SQLite 里，小 VPS 也能跑。
- **与语言无关的设计**：结构简单，容易移植到 .NET 以外的语言。

## 劣势与权衡

- **首次响应延迟**：每个请求都要启动进程，起步往往比直连 HTTP API 慢几秒。
- **上游 CLI 规格变动**：CLI 更新后参数或输出格式变了，就要改 Adapter / Parser。
- **使用条款与速率限制**：依赖面向个人的 CLI 额度，不适合多人多租户的商业运营；订阅条款和免费额度也可能变化。
- **安全边界要自己负责**：既然在 VPS 上执行 CLI，认证、HTTPS、允许目录、ExecutionProfile 的配置错误影响都很大。
- **通知渠道少**：只有 Web Push 和邮件。
- **以单节点为前提**：一台 VPS + SQLite，不适合水平扩展或多人同时使用。
- **元数据有限**：有时拿不到像 API 那样精确的 token 数或结构化输出。

## 总结

Hyperion 是将 VPS 打造为个人的全生命周期自主 AI 研发与运维中枢（个人版 OpenAI dots / Meta Muse），通过 Web / 移动端以最低成本调度各类 AI CLI 与模型的轻量中转层。上下文保存在应用这一侧，所以同一个任务中途也能随意换 CLI，额度用完时的自动降级也就顺理成章。常驻在 VPS 上，它既能当个人助手，也能作为让 AI 自主开发、运维站点和服务的坚实基盘。

适合的人：**有 VPS、有多个 AI CLI（Antigravity / Claude Code / Codex / Copilot / OpenCode / DeepSeek）或本地模型，想压低 API 费用、从手机和电脑上使用的开发者**。如果需要毫秒级的低延迟，或大规模商业多租户运营，选择基于官方 API 的架构更合适。
