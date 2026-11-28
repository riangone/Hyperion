---
title: "告别 SSH，在手机与浏览器中切换调用 VPS 上的多个 AI CLI：AiChatPro 的设计与实现"
emoji: "🚀"
type: "tech"
topics: ["dotnet", "ai", "cli", "pwa", "architecture"]
published: false
---

## 前言：为什么不直接调 API，而是把 VPS 上的多个 CLI 做成 Web 应用？

在日常开发中，VPS 上往往同时装了好几个 AI CLI 工具：

- **Antigravity / Gemini CLI**
- **Claude Code**
- **Codex CLI**
- **GitHub Copilot CLI**
- **OpenCode / DSH**
- 以及本地推理的 **LM Studio / llama.cpp**

但原生使用它们有一个很明显的痛点：**每次都必须打开终端 SSH 连上 VPS**。在电脑前还好，出门在外想用手机查点资料、看一眼仓库代码、甚至让 AI 改个小问题，在手机上敲 SSH 几乎不可用。

另一个常见疑问是：「为什么不直接调用官方 API 写个套壳站？」核心原因只有一个——**省钱**。

- **按量 API 计费**：一旦进入 Agent 模式，长上下文 + 多轮代码读写会让 Token 账单飙升。
- **订阅制 CLI / 免费额度**：直接复用已有的订阅计划或 CLI 免费通道，无需为 API 额外买单，还能直接操作 VPS 上的本地文件与 Git 仓库。

这就是 **AiChatPro（AiChatApp）** 的初衷：**不通过 SSH，在 Web、手机、电脑上随时切换调用 VPS 上的多个 AI CLI**。项目基于 ASP.NET Core 10 Minimal API + SQLite 构建，单机即可稳定运行。

---

## 整体架构图（客户端、VPS 服务器与多 CLI 的关系）

客户端（PC 浏览器 / 手机 PWA）通过 HTTPS 连接到 VPS 上的 Caddy 反向代理，再由 ASP.NET Core 后端统一调度 VPS 上的各类 CLI 进程与本地模型。

```mermaid
flowchart LR
    subgraph Client["客户端（PC / 手机 / 平板）"]
        Web["Web 浏览器 / PWA"]
        Push["Web Push 通知 / Passkey 登录"]
    end

    subgraph VPS["VPS（Linux / systemd）"]
        Caddy["Caddy\nHTTPS 终结与反向代理"]
        subgraph App["AiChatPro (ASP.NET Core 10 :5000)"]
            API["Minimal API / SSE 流式输出"]
            Res["ResilientCliExecutor\n健康检查与自动降级"]
            Exec["CliExecutorService\nAdapter + OutputParser + 并发控制"]
            Mem["对话压缩 & 本地向量记忆检索"]
        end

        subgraph CLIs["VPS 上的多个 CLI（复用订阅/免费额度）"]
            C1["Antigravity / Gemini CLI"]
            C2["Claude Code"]
            C3["Codex / Copilot CLI"]
            C4["OpenCode / DSH"]
        end

        subgraph Local["本地模型 / 兼容接口"]
            L1["LM Studio / llama.cpp"]
            L2["DeepSeek API (可选)"]
        end

        subgraph Storage["数据持久化与代码工作区"]
            DB[("SQLite\nchat.db / embeddings.db")]
            WS["项目工作目录\n/home/ubuntu/ws/..."]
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

这套架构的最大优势在于：**AI CLI 与项目代码同处一台 VPS**。你在手机浏览器里发出的指令，会直接交给 VPS 上对应项目的 CLI 进程执行。

---

## 核心设计 1：多 CLI 统一抽象（Adapter + OutputParser）

不同 CLI 的命令行参数、模型标志、标准输出格式（纯文本、JSON Lines、流式事件）各不相同。代码通过 **Adapter + OutputParser** 两层抽象把差异完全隔离：

```mermaid
flowchart TD
    A["AiService\n会话历史与项目配置解析"] --> B["ResilientCliExecutor\n熔断器 & 自动降级链"]
    B --> C["CliExecutorService\n进程池 / 并发数限制"]
    C --> D1["IProviderAdapter\n拼装 CLI 参数与权限模式"]
    C --> D2["ICliOutputParser\n解析 stdout 增量文本与 Token"]
    D1 --> E["Antigravity / Claude / Codex / Copilot / OpenCode / DSH"]
    E --> D2
```

- **`IProviderAdapter`**：为 Antigravity、Claude、Codex、Copilot、OpenCode、DSH 分别实现适配器，并根据用户角色自动注入 `ExecutionProfile.Workspace`（管理员可写）或 `ExecutionProfile.ReadOnly`（普通用户只读）。
- **`ICliOutputParser`**：将不同 CLI 的 stdout 统一转换为文本流、模型名与 Token 统计，通过 SSE 实时推送到前端。
- **并发与资源保护**：通过 `CliSettings` 限制最大并发进程数（`MaxConcurrentProcesses: 6`、后台任务 `4`、预热池 `2`），防止 VPS 内存被打满。

前端聊天框底部直接提供 **Provider / Model / Variant（思考深度）** 切换器，普通聊天和项目聊天保持一致，随时切换底层 CLI。

---

## 核心设计 2：CLI 异常与额度耗尽时的自动降级

订阅制 CLI 难免遇到限流、额度用尽或偶发无响应。`ResilientCliExecutor` 作为装饰器包裹在执行器外层，配合 `ProviderHealthService` 实现熔断与自动降级：

```mermaid
sequenceDiagram
    actor User as 手机 / PC
    participant API as AiChatPro API
    participant Res as ResilientCliExecutor
    participant Health as ProviderHealthService
    participant P1 as 首选 CLI (如 Antigravity)
    participant P2 as 备选 CLI (如 Claude / DSH)

    User->>API: 发送消息 (SSE)
    API->>Res: ExecuteStreamAsync()
    Res->>Health: 检查 P1 健康状态
    alt P1 可用
        Res->>P1: 启动进程
        P1--xRes: 报错 / 额度耗尽（未输出任何内容）
        Res->>Health: 记录失败（进入冷却期）
    end
    Res->>P2: 按 FallbackChain 切换下一个 CLI
    P2-->>Res: 流式输出回答
    Res-->>User: 实时渲染（绝不拼接半截回答）
```

关键安全规则：**只要已经向用户输出了任意字符，就不再触发降级**，避免出现两个模型回答拼在一起的怪象。普通失败冷却 300 秒，额度耗尽冷却 900 秒，恢复后自动切回。

---

## 核心设计 3：面向全端（Web / 手机 / 平板）的完整特性

除了多 CLI 切换，项目还围绕「脱离 SSH 的日常移动办公/开发」补齐了完整生态：

| 模块 | 核心代码文件 | 能力说明 |
|---|---|---|
| **PWA 与响应式界面** | `wwwroot/manifest.json`, `sw.js`, `index.html` | 支持安装到手机主屏；DaisyUI Drawer 抽屉布局适配手机与平板 |
| **后台执行与 Web Push** | `BackgroundChatJobRegistry.cs`, `WebPushService.cs` | 长任务在 VPS 后台持续运行，手机锁屏/切后台不丢结果，完成后 VAPID 推送提醒 |
| **Passkey 无密码登录** | `PasskeyService.cs`, `AuthEndpoints.cs` | 支持 WebAuthn，手机面容/指纹一键登录 |
| **项目工作区（Project）** | `ProjectEndpoints.cs`, `ProjectService.cs` | 为每个项目绑定 VPS 上的 `RootPath` 与默认 Provider/Model |
| **Web 文件管理器** | `FileManagerEndpoints.cs` | 在白名单目录（`/home/ubuntu/ws`）内浏览/编辑文件（写操作仅限管理员） |
| **CLI 历史会话查看** | `CliEndpoints.cs` | 只读浏览 VPS 上 Antigravity / Claude / Codex / Copilot 的本地会话日志 |

---

## 核心设计 4：长对话压缩与本地向量记忆

由于 CLI 每次调用本质上是无状态进程，系统在服务端补齐了上下文与记忆管理：

1. **滚动摘要压缩（`ConversationCompactionService`）**：当对话超过阈值（如 9,000 字符）时，后台自动将早期消息折叠为摘要，兼顾上下文连续性与速度；对本地小模型（LM Studio / llama.cpp）还支持单独配置更紧凑的预算。
2. **本地向量长期记忆（`MemorySearchService`）**：调用本地 Embedding 服务（`paraphrase-multilingual-MiniLM-L12-v2`）与 SQLite 缓存（`memory-embeddings.db`），按语义召回相关历史记忆注入系统提示词。
3. **内置助手工具（`AssistantToolService`）**：通过解析响应中的 `<tool_call>`，支持在聊天中直接创建待办（Todo）、保存笔记（Note）与写入长期记忆。

---

## 安全与运维实践

- **权限隔离**：非管理员用户禁止代码修改指令，且 CLI 强制运行在 `ReadOnly` 模式。
- **反代真实 IP 与登录限流**：在 Caddy 之后通过 `UseForwardedHeaders` 还原客户端 IP，登录接口限制每分钟 10 次防爆破。
- **CSRF 防护**：`OriginCsrfMiddleware` 对所有写请求校验同源 `Origin`。
- **生产数据库仓库外隔离**：生产 SQLite 数据库存放在 Git 工作区外的 `/home/ubuntu/data/aichatapp/chat.db`，由 systemd drop-in 注入连接串，配合每日定时备份，彻底避免 git 切换分支误删数据。

---

## 总结

AiChatPro 把 **VPS 上多个订阅制 CLI 的低成本与本地代码操作能力**，封装成了 **PC、手机、平板随时可用的 Web / PWA 体验**。无需 SSH、不花昂贵的按量 API 费用、还能享受自动降级、后台任务推送与长期记忆——非常适合已经在 VPS 上重度使用 AI CLI 的开发者。
