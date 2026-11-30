---
title: "VPS 常驻自主 AI 研发平台「Hyperion」的设计与实现"
emoji: "🛰️"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "vps"]
published: false
---

:::message
日本語版：`zenn-ai-chat-architecture.ja.md` ／ 四语版：https://ai.0101.click/architecture.html
源码仓库：https://github.com/riangone/Hyperion
:::

:::message
🚧 Hyperion 仍在持续维护更新，难免有 bug、设计上的错误和不完善的地方。发现问题或有改进建议，欢迎在 [GitHub Issues](https://github.com/riangone/Hyperion/issues) 提出。
:::


## 核心理念

> **One Hub. Every AI CLI. Always On.**
> 一个中枢，调度所有 AI CLI，全天候常驻。

**把 VPS 变成你自己的 AI 开发与运维助手**。用浏览器或手机，就能切换使用 VPS 上装好的多个 AI CLI。用的是订阅额度和免费模型，能省下 API 费用（目标是个人版的 OpenAI dots / Meta Muse）。

- **1. 不用 SSH，随时随地**：打开浏览器或手机 App 就能用。关掉页面 AI 也会继续干活，做完会推送通知。
- **2. 用足已付的订阅**：以已经付费的订阅额度为主，免费模型和本地模型也能在同一个对话里切换。不用再额外按量付 API 费；额度用完会自动换下一个 AI。
- **3. 从开发到上线都交给 AI**：AI 直接修改 VPS 上的代码，并完成测试和上线。
- **4. 轻量，数据在自己手里**：只有一个程序加一个 SQLite 数据库文件。数据不会离开你的 VPS。

### Hyperion 也是个人 AI 智能体

Hyperion 是调度多个 AI CLI 的中枢，同时也是专属于你的个人 AI 智能体（パーソナル AI エージェント）。

- **记得你**：有长期记忆、待办和笔记，换了对话或换了 AI 也能延续你的偏好和来龙去脉。
- **自己动手**：不只是回答，还会在 VPS 上改代码、跑测试、上线。
- **在你的 VPS 上常驻**：关掉页面也继续干活，做完用 Web Push 通知你。

它不是只会回答问题的聊天工具，而是会记住、会执行、会汇报的 AI。

## 1. 整体架构

结构很简单：手机或电脑的浏览器连到 VPS 上的 Hyperion，Hyperion 启动 AI CLI，再把输出实时显示到页面上。

- **请求路径**：浏览器 → Caddy（负责 HTTPS 的 Web 服务器）→ Hyperion → AI CLI
- **程序本体**：ASP.NET Core 10，一个进程跑完，不拆分服务，也不用消息队列
- **数据存放**：对话、用户、待办存在 SQLite；长期记忆存成 Markdown 文件
- **换语言实现**：做的事情只是“启动 CLI，把输出推到页面”，用 Go、Python 也能做出来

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

## 2. 可以用哪些 AI

**CLI（订阅额度 / 免费额度）**

- `antigravity`（agy） — 默认 AI。额度用完时，自动换同一 CLI 的其他模型重试
- `claude` — Claude Code，用订阅额度
- `codex` — OpenAI Codex CLI，用订阅额度
- `opencode` — **有免费模型**（默认 `deepseek-v4.1-flash-free`）
- `dsh` — DeepSeek 的 CLI（DeepSeek Harness）
- `copilot` — GitHub Copilot CLI

**HTTP API / 本地模型**

- `deepseek` — 直接调用 DeepSeek API（按用量付费）
- `lmstudio` / `llamacpp` — 在自己机器上运行的本地模型（免费）

DeepSeek 有三种用法：dsh、API、OpenCode 的免费模型。要接入新的 CLI，只需为它写一个适配器（负责拼参数、读输出的小模块）。

## 3. 主要机制

### 3.1 中途换 AI，对话照样接着聊

对话记录保存在 Hyperion 的数据库里，而不是各个 CLI 里。每次调用 AI，都会把之前的对话、记忆和项目设置一起交给它，所以中途换成别的 AI，也能接着上文继续。对话太长时，会自动把前面的部分压缩成摘要。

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

### 3.2 额度用完，自动换下一个 AI

```mermaid
flowchart LR
  AG[antigravity] -->|失败 / 限流| CL[claude] --> CX[codex] --> OC[opencode] --> DS[dsh]
```

- 连续失败 3 次或额度用完的 AI 会暂停一段时间（一般 5 分钟，额度用完时 15 分钟），请求交给下一个 AI。换成了哪个 AI，会在回复开头注明。
- Antigravity 额度用完时，会先换同一 CLI 的其他模型试试。
- CLI 一直没有输出、卡住不动时，到时间（opencode 为 3 分钟）就强制结束，交给下一个 AI。

### 3.3 并发与权限

- 每次请求启动一个 CLI，做完就退出。最多同时运行 6 个（后台任务最多 4 个）。能提前启动、减少等待的只有 Codex。
- 只有管理员使用时，AI 才能修改文件；其他用户只能读。

### 3.4 记忆与待办

- 自动从对话中记下重要信息，之后只把相关的记忆交给 AI。记忆按用户保存为 Markdown 文件。
- 说一句“加到待办”“记一下”，AI 就会帮你登记，到期时推送提醒。

### 3.5 不让回复半途而废

为了防止 AI 自己重启程序导致回复丢失，或者只回一句“正在执行”就停下，做了下面 4 件事：

- **回复完再重启**：`restart.sh` 不会马上重启，而是等所有进行中的回复结束后再重启。
- **中断了也保留并通知**：被打断的回复会保存已有内容并标注“已中断”，同时推送通知。
- **不准只报进度**：在提示词里要求 AI 不要只汇报进度就结束。
- **停了就自动继续**：如果只回了一句简短的进度说明，会自动让它再继续一次。

## 4. 在 VPS 上能做什么

管理员只要在手机上说一句，AI 就会在 VPS 上写代码、跑测试，一直做到上线。我的网站 [0101.click](https://0101.click/) 就是这样开发和运维的。加上记忆、待办和提醒，日常也能当个人助理用。

```mermaid
flowchart LR
  M["手机下达需求"] --> A["Hyperion"] --> C["编码与测试"] --> S["systemd + Caddy 发布"] --> O["监控"]
  O -->|异常| E["邮件告警"] -->|发起修复| M
```

## 5. 通知与安全

- **通知**：回复完成和待办到期，通过浏览器推送（Web Push）通知；VPS 监控和备份结果通过邮件通知。暂不支持 SNS。
- **登录**：密码（可选邮件验证码两步验证），或 Passkey（指纹 / 面容）。其他网站伪造的请求会被拒绝。
- **权限**：AI 只能访问允许的文件夹；非管理员只读。
- **机密信息**：正式数据库和密钥都放在仓库之外，所以公开代码也不会泄露。

## 6. 优点与不足

**✅ 优点**

- 用订阅额度、免费模型和本地模型，基本不用付 API 费用
- 不用 SSH，一部手机就能用
- 不绑定任何一家 AI 公司
- AI 能直接操作 VPS 上的代码，开发和运维都能交给它
- 一个程序加 SQLite，便宜的 VPS 也能跑，也容易用其他语言重写

**⚠️ 不足**

- 每次都要启动 CLI，比直接调用 API 晚几秒才开始回复
- CLI 改了用法，这边的对接代码也要跟着改
- 依赖个人订阅额度，不适合多人商用
- 按一台 VPS 设计，不能靠加服务器来分担负载

## 7. 总结

Hyperion 让你不用 SSH，就能在手机和电脑上切换使用 VPS 上的多个 AI CLI。对话记录保存在程序这边，任务做到一半也能随时换 AI。既省 API 费用，又能把开发和运维交给 AI。

---

作者网站：[0101.click](https://0101.click/)
