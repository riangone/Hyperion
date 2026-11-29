---
title: "VPS 常驻自主 AI 研发平台「Hyperion」的设计与实现"
emoji: "🛰️"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "vps"]
published: false
---

:::message
日本語版：`zenn-ai-chat-architecture.ja.md` ／ 四语版：https://ai.0101.click/architecture.html
源码仓库：https://github.com/riangone/ai-chat
:::

## 核心理念

> **One Hub. Every AI CLI. Always On.**
> 一个中枢，调度所有 AI CLI，全天候常驻。

**把 VPS 变成「专属于自己的自主 AI 研发与运维中枢」。** 在网页或手机上，以最低成本切换使用多款 AI CLI 与模型（目标是个人版的 OpenAI dots / Meta Muse）。

- **1. 免 SSH，随时随地**：浏览器 / PWA 即可操作；关掉页面任务照常跑完，完成后 Web Push 通知。
- **2. 压低成本**：订阅 CLI 额度、免费模型、API、本地 LLM 可在同一会话中切换；额度用完自动降级。
- **3. 研发运维全托管**：AI 直接修改 VPS 上的代码，完成测试、构建和上线。
- **4. 轻量，数据自主**：ASP.NET Core 10 + SQLite 单进程，所有数据都留在自己的 VPS 上。

## 1. 整体架构

面向个人使用，不引入微服务或消息队列，采用 **ASP.NET Core 10 Minimal API + EF Core / SQLite + HTMX** 的单进程架构，HTTPS 由前置的 Caddy 处理。整体只有「Web 网关 + CLI 子进程 + SSE + SQLite」，也很容易用 Go、Python 等语言重写。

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

## 2. 支持的提供商

**CLI（订阅额度 / 免费额度）**

- `antigravity`（agy） — 默认。自动获取模型列表，额度用完时换模型重试
- `claude` — Claude Code（订阅额度）
- `codex` — OpenAI Codex CLI（订阅额度）
- `opencode` — **提供免费模型**（默认 `deepseek-v4.1-flash-free`）
- `dsh` — DeepSeek Harness（headless 模式）
- `copilot` — GitHub Copilot CLI

**HTTP API / 本地模型**

- `deepseek` — 直连 DeepSeek API（SSE）
- `lmstudio` / `llamacpp` — 本地模型（OpenAI 兼容，零费用）

DeepSeek 可通过 dsh、API、OpenCode 免费模型三种方式使用。各 CLI 的差异封装在 `IProviderAdapter` / `ICliOutputParser` 中，参数由黄金测试锁定。

## 3. 核心设计

### 3.1 会话中途切换提供商

会话历史保存在**应用的数据库**里，而不是 CLI 自己的会话中。每次请求都会启动新的 CLI 进程，并从数据库注入历史、长期记忆和项目设置，所以中途换成别的 CLI，上下文也不会断。长对话会自动压缩成交接摘要。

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

### 3.2 自动降级

```mermaid
flowchart LR
  AG[antigravity] -->|失败 / 限流| CL[claude] --> CX[codex] --> OC[opencode] --> DS[dsh]
```

- 连续失败 3 次或额度耗尽时，该提供商进入冷却（通常 300 秒，额度耗尽时 900 秒），请求转给下一个；发生降级时会在回复开头提示。
- Antigravity 遇到 429 / `RESOURCE_EXHAUSTED` 时，先在同一 CLI 内换模型。
- 针对可能无输出卡住的 CLI，设有无输出看门狗（opencode 为 180 秒）。

### 3.3 进程管理与权限

- 一个请求一个进程；并发上限 6，后台任务上限 4。预热池仅 Codex 支持。
- 管理员以可写的 `Workspace` 运行 CLI，其他用户一律 `ReadOnly`。权限靠执行配置隔离，而不是正则过滤。

### 3.4 记忆与助手

- 长期记忆以 `memory/user_{id}/*.md` 为准，结合 SQLite FTS5 与向量检索（RRF 融合）；每次回复后自动提取并合并新事实。
- 回复中的 `<tool_call>` 可创建待办、笔记和记忆，到期由 Web Push 提醒。

### 3.5 回复不中断

为防止 AI 自己执行重启导致回复丢失，或只回一句「正在执行」就结束，设置了 4 道保障。

- **延迟重启**：`restart.sh` 只写一个标记，等所有回复结束后才重启。
- **中断标注**：停机时保存已生成的内容并标注「已中断」，通过 Web Push 通知。
- **完成规则**：在提示词中要求「不以进度汇报结尾」「执行重启后不等待」。
- **自动续跑**：如果只返回简短的进度提示，自动追加一次「继续」请求。

## 4. 在 VPS 上自主运维

以管理员身份使用时，只需在手机上下指令，AI 就会在 VPS 上写代码、测试、构建，并通过 systemd + Caddy 上线。本站（0101.click）就是这样开发和运维的。加上长期记忆、待办和提醒，它也是日常的个人助手。

```mermaid
flowchart LR
  M["手机下达需求"] --> A["Hyperion"] --> C["编码与测试"] --> S["systemd + Caddy 发布"] --> O["监控"]
  O -->|异常| E["邮件告警"] -->|发起修复| M
```

## 5. 通知与安全

- **通知**：应用内用 Web Push（回复完成、提醒），VPS 监控与备份用邮件；暂无 SNS 集成。
- **认证**：Cookie + BCrypt、Passkey（WebAuthn），并校验 Origin 防御 CSRF。
- **权限**：文件操作限制在允许的目录内，非管理员只读。
- **密钥**：生产数据库和密钥放在仓库之外，开源发布也不会泄露。

## 6. 优势与权衡

**✅ 优势**

- 利用订阅额度、免费模型和本地 LLM，大幅降低 API 费用
- 无需 SSH，手机即可完成全部操作
- 不绑定单一模型或厂商
- 直接操作 VPS 上的代码，可托管研发与运维
- 单进程 + SQLite，小规格 VPS 也能跑，易于移植

**⚠️ 权衡**

- 每次都要启动进程，首字比直连 API 慢几秒
- 上游 CLI 更新后需要调整适配器
- 依赖个人 CLI 额度，不适合多人商用
- 单台 VPS + SQLite，无法横向扩展

## 7. 总结

Hyperion 是一个轻量中枢：让拥有 VPS 和多款 AI CLI 的开发者在压低 API 成本的同时，从手机或电脑把研发和运维交给 AI。由于上下文保存在应用侧，任务进行到一半也能自由切换 CLI。
