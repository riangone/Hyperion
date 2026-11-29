---
title: "不用 SSH，从网页和手机调用 VPS 上的多个 AI CLI：AI Chat 的设计与实现"
emoji: "🛰️"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "vps"]
published: false
---

:::message
日本語版：`zenn-ai-chat-architecture.ja.md`／中日韩英四语切换版：https://ai.0101.click/architecture.html
源代码：https://github.com/riangone/ai-chat
:::

## 前言：为什么用"VPS 上的多个 CLI"而不是 API

VPS 上会慢慢装上好几个 AI CLI：Antigravity（agy）、Claude Code、Codex、OpenCode、DeepSeek Harness（dsh）等。但每次都要 SSH 登录、再挑一个 CLI 来用，很麻烦，用手机基本没法用。

**AI Chat** 就是为了解决这个问题做的自托管 Web 聊天应用。出发点有四个：

| 动机 | 内容 |
|---|---|
| 不用 SSH | 在浏览器里直接调用 VPS 上的 CLI |
| 切换多个 CLI | 不同任务擅长的模型不同；额度用尽时自动切换到其他 CLI |
| 节省成本 | 不走按量计费的 API，而是用满已订阅的套餐和 CLI 的免费额度 |
| 随处可用 | PWA，Web、手机、电脑同一个界面；长任务在服务器端跑完，结束后用 Web Push 通知 |

后端是 ASP.NET Core 10（Minimal API）+ EF Core + SQLite，前端是 HTMX + Tailwind CSS + DaisyUI。核心只是"以子进程启动 CLI 并转发标准输入输出"，所以**也很容易移植到 Node.js、Python、Go 等其他语言**。

## 整体结构

```mermaid
flowchart LR
  subgraph Client["客户端"]
    P["手机 (PWA)"]
    W["电脑浏览器"]
  end
  subgraph VPS["VPS"]
    C["Caddy (HTTPS)"]
    A["AI Chat<br/>ASP.NET Core 10"]
    D[("SQLite<br/>会话·记忆·待办")]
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
```

- 端点共 12 个模块（认证、聊天、记忆、技能、CLI、项目、待办、笔记、文件、通知、附件、输入历史）。
- 回复通过 SSE 流式返回；也可以"后台执行"，关掉页面也会继续跑，完成后推送 Web Push。

## 支持的提供商

| 类型 | 提供商 | 说明 |
|---|---|---|
| CLI | `antigravity`（agy） | 默认。通过 `antigravity models` 自动获取模型列表 |
| CLI | `claude` / `claudecode` | Claude Code |
| CLI | `codex` | OpenAI Codex CLI |
| CLI | `opencode` | **有免费模型**（默认 `opencode/deepseek-v4.1-flash-free`） |
| CLI | `dsh` | DeepSeek Harness，`dsh --profile headless --json` |
| CLI | `copilot` | GitHub Copilot CLI |
| HTTP | `deepseek` | 直连 DeepSeek API（SSE） |
| HTTP | `lmstudio` / `llamacpp` | 本地模型（OpenAI 兼容 `/v1/chat/completions`） |

DeepSeek 有三种用法：**dsh CLI、DeepSeek API、OpenCode 的免费模型**。

各 CLI 的差异（参数、走 stdin 还是参数、JSON 输出格式）都封装在 `IProviderAdapter` 和 `ICliOutputParser` 里。参数列表由 `ProviderAdapterGoldenTests` 按字节固定，改动了没注意到的话测试会报出来。

## 核心设计 1：同一个聊天中途更换提供商

同一个聊天（任务）进行到一半，也可以随时换 CLI、API 或模型继续做。

能做到这一点，是因为**会话历史存在应用自己的数据库里，而不是 CLI 自己的会话里**。每个 CLI 每次请求都作为新进程启动，提示词里每次都会注入从数据库拼出来的历史、长期记忆和项目设置。换成哪个 CLI，拿到的上下文都一样。

```mermaid
sequenceDiagram
  participant U as 用户
  participant A as AI Chat
  participant DB as SQLite
  U->>A: 提出任务（antigravity）
  A->>DB: 读取历史
  A->>A: 启动 antigravity 生成回复
  A->>DB: 保存回复
  U->>A: 继续任务（切换到 codex）
  A->>DB: 读取同一份历史
  A->>A: 启动 codex 接着回复
```

对话很长时，`ConversationCompactionService` 会把它压缩成"交接备忘"格式（Goal / Constraints / Decisions / Tried / Current state / Open items），换过去的模型也能知道之前的来龙去脉。

## 核心设计 2：自动降级

```mermaid
flowchart LR
  AG[antigravity] -->|失败·额度用尽| CL[claude] --> CX[codex] --> OC[opencode] --> DS[dsh]
```

- `ResilientCliExecutor` 统计失败次数，超过 `FailureThreshold`（3 次）或检测到额度用尽时，让该提供商冷却一段时间（普通 300 秒，额度用尽 900 秒）。
- 顺序由 `AiSettings:Resilience:FallbackChain` 决定（默认 `antigravity → claude → codex → opencode → dsh`）。发生降级时会在回复开头标明。
- Antigravity 检测到 429 / `RESOURCE_EXHAUSTED` 时，会**按模型**切换到别的模型。
- 针对 opencode 这类可能一直没输出卡住的 CLI，有无输出看门狗（`FirstOutputTimeoutSeconds`，opencode 为 180 秒）。

降级和"核心设计 1"用的是同一套机制，所以接手的 CLI 同样能拿到之前的上下文。

## 核心设计 3：进程管理

- 所有提供商都是单次调用（一次请求一个进程）。
- 并发数由 `MaxConcurrentProcesses` 限制，后台任务另有单独的上限（`MaxConcurrentBackgroundProcesses`）。
- 非管理员的请求一律带上 `ExecutionProfile.ReadOnly`。权限隔离靠的是这个执行配置，而不是正则检查。

## 核心设计 4：记忆与助手功能

- **长期记忆**：`memory/user_{id}/*.md` 是正本，数据库里的 `LongTermMemories` 是检索用的镜像。用 SQLite FTS5（trigram），可选再加向量检索（本地 embedding 服务），用 RRF 融合排序；也能理解"上周""2026-10"这类时间表达。
- **自动整合**：回复后提取值得记住的事实，与相似的已有记忆合并（累加佐证次数 `EvidenceCount`）。
- **助手操作**：从回复中的 `<tool_call>` 执行创建待办、保存笔记、保存记忆。带截止时间的待办由 `ReminderService` 用 Web Push 提醒。

## 部署到 VPS 之后能做什么

### 专属个人助手

长期记忆、待办、笔记、提醒、Web Push 都有了，可以自建一个类似 OpenAI dots、Meta Muse 那样"记得你、随时能叫出来"的助手。数据全部留在自己的 VPS 上。

### 让 AI 负责开发、部署、上线和维护

以管理员身份使用时，CLI 可以在 VPS 的项目目录里写代码、构建、测试，一直做到用 systemd 和 Caddy 部署上线。

```mermaid
flowchart LR
  M["从手机下指令"] --> A["AI Chat"] --> C["CLI 写代码<br/>构建·测试"]
  C --> S["systemd + Caddy 上线"]
  S --> O["监控"]
  O -->|异常| E["邮件通知"]
  E -->|让 AI 修复| M
```

这台 VPS 上包括本站（0101.click）在内的多个 Web 应用和服务，都是按这个流程开发、部署和维护的。

## 通知

- 应用内：**Web Push**（回复完成、待办提醒）。VAPID 密钥放在 `appsettings.Local.json`。
- VPS 运维侧：监控和备份的**邮件通知**。
- 目前还没有对接 Slack / LINE / Telegram 等 SNS。

## 安全

- Cookie 认证 + BCrypt，Passkey（FIDO2）。
- 校验 Origin / Referer 的 CSRF 中间件。
- 文件操作经 `SafePathResolver` 限制在 `FileManager:AllowedRoots` 之内。
- 非管理员使用只读执行配置。

## 不足

- CLI 的输出格式一变，解析器就要跟着改。
- 订阅的使用条款和 CLI 的免费额度可能会变。
- 通知渠道只有 Web Push 和邮件。
- 前提是一台 VPS + SQLite，不适合多人使用。

## 总结

AI Chat 是一个很薄的中转层，目的是"不用 SSH、在任何设备上、低成本地使用 VPS 上的 CLI"。上下文由应用保存，所以同一个任务中途可以随意换 CLI，额度用尽时的自动降级也顺理成章。部署到 VPS 上之后，它既可以当个人助手，也可以作为让 AI 开发和运维站点、服务的平台。
