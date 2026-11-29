---
title: "VPS 常驻自主 AI 研发平台「Hyperion」的设计与实现"
emoji: "🛰️"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "vps"]
published: false
---

:::message
日本語版：`zenn-ai-chat-architecture.ja.md` ／ 四语切换版：https://ai.0101.click/architecture.html
源码仓库：https://github.com/riangone/ai-chat
:::

## 核心理念

> **One Hub. Every AI CLI. Always On.**
> 一个中枢，调度所有 AI CLI，全天候常驻。

将 VPS 打造为**个人的全生命周期自主 AI 研发与运维中枢（个人版 OpenAI dots / Meta Muse）**，通过 Web / 手机以最低成本统一调度多款 AI CLI 与模型。

| 支柱 | 设计思路 |
|---|---|
| **1. 脱 SSH 与移动化** | Web / PWA 随时可用；关掉页面也在后台跑完，完成后 Web Push 通知。 |
| **2. 成本与配额优化** | 聚合订阅 CLI、免费模型、API 与本地 LLM，同一会话内自由切换并自动降级。 |
| **3. 自主研发与运维** | 结合 VPS 工作区、文件管理与长期记忆，从写代码、测试到构建上线全流程自主完成。 |
| **4. 轻量与数据主权** | ASP.NET Core 10 + SQLite + Caddy 单进程；易移植到其他语言，生产 DB 严格隔离。 |

## 总体架构

为了省去每次 SSH 切 CLI 的麻烦并压低 API 费用，采用「Web 网关 + 子进程执行 + SSE + SQLite」的极简结构（同样易于用 Go / Rust / Python / Node.js 复刻）。

```mermaid
flowchart LR
  subgraph Client["客户端"]
    P["手机 (PWA)<br/>Passkey / Web Push"]
    W["PC 浏览器<br/>多会话"]
    M["邮件<br/>监控与备份"]
  end
  subgraph VPS["VPS"]
    C["Caddy (HTTPS)"]
    A["Hyperion<br/>ASP.NET Core 10"]
    D[("SQLite<br/>会话 / 记忆 / 待办")]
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
  VPS -.->|监控 / 备份| M
```

## 支持的提供商

| 类型 | 提供商 | 说明 |
|---|---|---|
| CLI | `antigravity` (agy) | 默认。自动拉取模型列表，限流时自动切模型重试 |
| CLI | `claude` | Claude Code（订阅额度），`--system-prompt` 注入 |
| CLI | `codex` | OpenAI Codex CLI（订阅额度），支持预热池 |
| CLI | `opencode` | **含免费模型**（`deepseek-v4.1-flash-free`、GLM、MiMo 等） |
| CLI | `dsh` | DeepSeek Harness（`--profile headless --json`） |
| CLI | `copilot` | GitHub Copilot CLI |
| HTTP | `deepseek` | DeepSeek API 直连（SSE、思考模式） |
| HTTP | `lmstudio` / `llamacpp` | 本地模型（OpenAI 兼容 `/v1/chat/completions`，零费用） |

※ DeepSeek 支持 **dsh CLI / DeepSeek API / OpenCode 免费模型** 三种方式。CLI 差异封装在 `IProviderAdapter` 与 `ICliOutputParser` 中，由黄金测试锁定。

## 核心设计

### 1. 同一会话中途切换提供商

会话历史由 **SQLite 统一保管**，而非依赖各 CLI 自身状态。每次请求都从 DB 拼装历史、长期记忆与项目配置注入新进程，因此同一任务中途可随时换模型继续；长对话由 `ConversationCompactionService` 自动压缩为交接摘要。

```mermaid
sequenceDiagram
  participant U as 用户
  participant A as Hyperion
  participant DB as SQLite
  U->>A: 发送任务（antigravity）
  A->>DB: 读取历史
  A->>A: 启动 antigravity → 回复
  A->>DB: 保存回复
  U->>A: 继续任务（切到 codex）
  A->>DB: 读取同一份历史
  A->>A: 启动 codex → 无缝承接上下文
```

### 2. 自动降级

```mermaid
flowchart LR
  AG[antigravity] -->|失败 / 限流| CL[claude] --> CX[codex] --> OC[opencode] --> DS[dsh]
```

- `ResilientCliExecutor` 统计失败（默认 3 次）或限流并进入冷却（常规 300s / 限流 900s）。
- Antigravity 遇到 429 / `RESOURCE_EXHAUSTED` 时按**模型粒度**切换；针对易静默卡死的 CLI 设有无输出看门狗（opencode 为 180s）。

### 3. 进程管理与权限隔离

- **单次执行**：一请求一进程，通过 `MaxConcurrentProcesses`（6）与后台额度（4）限流；仅 Codex 启用预热池。
- **执行配置**：管理员为 `Workspace`（可写），非管理员强制 `ReadOnly`。

### 4. 长期记忆与个人助手

- **检索与整合**：以 `memory/user_{id}/*.md` 为主本，SQLite FTS5 + 本地向量检索 RRF 融合；回复后自动提取并合并事实。
- **工具调用**：解析 `<tool_call>` 执行待办/笔记/记忆操作，到期由 `ReminderService` 发 Web Push。

### 5. 防中断四层机制

| 措施 | 机制 |
|---|---|
| **延迟重启** | `./restart.sh` 仅写标记文件，`DeferredRestartService` 等当前回复结束后再重启。 |
| **中断标注** | 停机时 `ShutdownCoordinator` 保存已生成内容并加注中断标记、发 Web Push（不计故障）。 |
| **完成规范** | `completion.md` 约束模型不以「正在运行」结尾，且执行 restart 后直接结束。 |
| **自动续跑** | 仅输出简短进度提示时，`ProgressOnlyReplyDetector` 自动补发 1 次继续请求。 |

## VPS 自主运维与安全

管理员模式下，手机发一句指令即可让 AI 在 VPS 上完成编码、测试、构建，并通过 systemd + Caddy 发布与维护站点（如 `0101.click`）。

```mermaid
flowchart LR
  M["手机下达需求"] --> A["Hyperion"] --> C["编码与测试"] --> S["systemd + Caddy 发布"] --> O["监控"]
  O -->|异常| E["邮件告警"] -->|发起修复| M
```

- **通知**：应用内 Web Push，VPS 监控与备份走邮件（无 SNS 依赖）。
- **安全**：Cookie + BCrypt / Passkey（WebAuthn）、CSRF 中间件、`SafePathResolver` 路径白名单、非管理员只读；生产 DB 与密钥隔离在仓库外。

## 优势与权衡

| 维度 | 说明 |
|---|---|
| **优势** | 订阅/免费/本地模型降本；免 SSH 手机可用；无厂商锁定；直连 VPS 自主研发运维；SQLite 单进程易移植 |
| **权衡** | 每次启进程有数秒首字延迟；需跟进上游 CLI 变更；受限于个人额度，不适合大型多租户商用；单节点架构 |

## 总结

Hyperion 适合**拥有 VPS 与多款 AI CLI（Antigravity / Claude / Codex / Copilot / OpenCode / DeepSeek / 本地模型），希望压低 API 成本、在手机和电脑上随时驱动自主研发与个人助手的开发者**。
