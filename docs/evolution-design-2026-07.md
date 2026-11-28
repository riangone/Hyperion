# AiChatApp 进化设计书（Evolution Design）

- 版本：1.0（2026-07-04）
- 基线：`feature/hyperion-improvements`，执行档位（ExecutionProfile）已落地之后
- 定位：本文承接《改进优化详细设计书》。前者收敛的是**安全与资源边界**（止血），本文规划的是**平台能力的进化**——让 Hyperion 从"一个能调多种 CLI 的聊天壳"进化为"能自我评估、自我改进、主动工作的自治代理平台"。

---

## 0. 一句话结论

这个平台已经把"自进化发电厂"整座建好了——评估、A/B 分流、适应度追踪、晋升/回滚/变异全部接通并跑得通——但**总闸没合、仪表不可信、且只有一条产线接了电**。真正的进化不是再造新系统，而是**把已建成的闭环安全地通电、给它一个可信的评委、再把电送到所有产线**。

---

## 1. 现有自进化闭环的真实状态（先厘清资产）

代码审查确认，Loop 2（提示词进化）已经是端到端闭环，不是半成品：

| 环节 | 实现位置 | 状态 |
|------|----------|------|
| **分流**（champion vs challenger 按流量比） | `PipelineLoaderService.ResolveTemplateAsync` + `Evolution:ChallengerTraffic=0.3` | ✅ 已实现 |
| **归因**（每个 AgentStep 记录用了哪个 variant） | `AiCollaborationService:172,248` 写 `AgentStep.PromptVariantId` | ✅ 已实现 |
| **评估**（4 维打分入库） | `EvalService.EvaluateStepAsync` → `Evaluations` 表 | ✅ 已实现（但开关关闭） |
| **适应度**（按窗口聚合 variant / baseline 均分） | `PromptEvolutionService.GetVariantFitnessAsync` | ✅ 已实现 |
| **选择**（挑战者达标晋升、否则回滚） | `RunEvolutionTickAsync` c) 段 | ✅ 已实现 |
| **回归守护**（晋升后跌破历史基线即 rollback） | 同上 d) 段 | ✅ 已实现 |
| **变异**（champion 低迷时 AI 生成新挑战者） | `MutateTemplateAsync` | ✅ 已实现 |

**为什么它现在寸步不行**，三个真实卡点：

1. **总闸没合**：`AiSettings:Evolution:Enabled=false` 且 `EvalEnabled=false`。二者是**因果依赖**——不开 Eval 就没有 `Evaluations` 行，进化循环读到的适应度永远为空，`MutateTemplateAsync` 永远不触发。开一个不够，必须同时开。
2. **只有一条产线接了电**：只有**多智能体协作路径**（`CooperateAsync`）会 stamp variant + 触发 eval。占绝大多数流量的**单发/流式聊天**（`GetResponseAsync/GetResponseStreamAsync`）完全不评估、不参与进化。样本量上不去，`MinSamples=10` 的门槛迟迟够不着。
3. **仪表不可信**：`EvalService` 用**单个 provider 对单条输出打 0–1 绝对分**，无校准、无锚点、无位置/自偏好去偏。用它驱动自动晋升，等于让进化朝"评委的口味"漂移，而不是朝"真实质量"。

本文第 2–4 章分别解决这三个卡点，第 5–8 章规划更高层的进化。

---

## 2. 进化一：安全通电（把闭环真正跑起来）

### 2.1 目标
在**不影响用户可见延迟、不产生失控成本**的前提下，让评估→进化闭环从"关闭"进入"影子运行（shadow）"，再进入"受控自治"。

### 2.2 三段式灰度

**Stage A — 影子评估（只测量，不改变服务）**
- 打开 `EvalEnabled=true`，保持 `Evolution:Enabled=false`。
- 把 eval 从"内联触发"改为**队列化后台消费**（见 2.3），避免评估本身占用响应路径的 CLI 进程槽。
- 让**单发/流式聊天路径也 stamp + eval**（见 2.4），迅速积累样本。
- 产出：`Evaluations` 表开始填充，可以在 UI/日志观察"如果进化开着，会发生什么"。运行 1–2 周，确认打分分布合理、成本可控。

**Stage B — 受控进化（开闸，但人工确认晋升）**
- 打开 `Evolution:Enabled=true`，但把晋升动作改为**产出提案而非直接改状态**：挑战者达标时不直接置 `champion`，而是写一条 `ProactiveSuggestion`（"变体 X 在 Reviewer 阶段 12 次试验均分 0.82 vs 基线 0.74，建议晋升"），由管理员一键确认。
- 复用已有的 `ProactiveSuggestion` + `SuggestionAction` 机制（表已存在）。
- 回归守护（rollback）保持自动，因为"止损"比"冒进"安全。

**Stage C — 全自治**
- 积累足够的"人工确认与循环判断一致率"数据后，把晋升也交给循环自动执行，管理员只在回归/异常时收到通知。

### 2.3 评估队列化（成本与延迟隔离）

当前 `EvaluateStepAsync` 在协作路径内联 `await`（`AiCollaborationService:120`），意味着每个 agent step 后面立刻再花一次 CLI 调用打分，串行放大延迟与进程占用。

设计：
- 新增 `IEvalQueue`（内存 `Channel<EvalJob>` + `BackgroundService` 消费者），`EvaluateStepAsync` 调用改为 `_evalQueue.Enqueue(stepId, task, output, provider)`，立即返回。
- 消费者受独立并发闸门限制（`EvalSettings:MaxConcurrent`，默认 1–2），且**只用便宜模型**（`Evolution:JudgeProvider` 单独配置，可指向 lmstudio 本地模型，零 API 成本）。
- 评估失败/超时不影响主流程（已经是 try-catch，保持）。
- 成本护栏：`EvalSettings:DailyBudgetTokens`，超预算当天停止评估并告警。

### 2.4 让主聊天路径参与进化

当前只有 pipeline stage 有 `SystemPromptTemplate` → 有 variant。单发聊天用的是 `AiSettings:SystemPrompts:Default`（appsettings 里的 Hyperion 人格），不在进化范围内。

设计：
- 把 `SystemPrompts:Default` 也纳入 `PromptVariant` 体系——给它一个虚拟 `templatePath="__default_persona__"`，`GetResponseAsync/Stream` 在构建系统提示词时走 `ResolveTemplateAsync` 分流，并给 `AgentStep` 打 `PromptVariantId`。
- 这样**最高频的聊天流量**开始产生适应度信号，`MinSamples` 门槛几天就能到。
- 注意：单发聊天的 eval 任务量大，务必先完成 2.3 队列化 + 本地评委，否则成本失控。

### 2.5 验收
- Stage A：`Evaluations` 行数随聊天增长；p95 响应延迟无回归（评估已移出响应路径）。
- Stage B：管理员能在建议流里看到晋升提案并确认；回归自动回滚有日志。
- 每日评估 token 花费 ≤ 预算。

---

## 3. 进化二：可信评委（LLM-as-Judge 硬化）

自动晋升的前提是打分可信。当前 `EvalService` 的绝对打分有三个已知偏差，直接照搬会让进化跑偏。

### 3.1 从"绝对打分"改为"成对比较"
- 绝对分（0.82 vs 0.74）在 LLM 评委上噪声极大且不稳定；**成对偏好**（"A 和 B 哪个更好"）稳定得多。
- 设计：进化的核心比较改为 champion 输出 vs challenger 输出的**同题成对评判**。由于二者是对同一 stage input 的不同 variant 产物，`Evaluations` 已按 `PromptVariantId` 归因，可离线配对（同一 `task`/`MessageId` 下 champion step 与 challenger step 配对）送评委二选一，累计胜率替代均分驱动晋升。
- 绝对 4 维分保留用于 UI 展示与异常检测（如 Safety<0.5 直接拉黑该 variant），不作为唯一晋升依据。

### 3.2 去偏
- **位置偏差**：成对评判时随机交换 A/B 顺序，各评一次取一致结果；不一致记为平局。
- **自偏好偏差**：评委 provider 不得与被评 provider 相同（`GetClaudeValidationAsync` 之类交叉验证的思路已在 `MultiAiCouncilService` 出现，可复用）。
- **长度偏差**：prompt 中显式要求"不要因回答更长而更偏好它"。

### 3.3 黄金锚点集（Golden Set）
- 建一个小型人工标注集（20–50 条 `{task, 好的回答, 坏的回答}`），存 `pipelines/eval/golden/*.json`。
- 每次评委模型或评委 prompt 变更时，先在黄金集上跑，报告"评委与人工标注一致率"。一致率低于阈值（如 0.8）则拒绝启用该评委配置。
- 这把"评委本身"也纳入了可验证轨道——**评委不可信，则整个自进化不可信**，这是最高杠杆的一块投资。

### 3.4 与 MultiAiCouncil 的关系
`MultiAiCouncilService.DeliberateAsync` 已经实现了"Gemini 提案 → DeepSeek 精炼 → Claude 校验"的多模型议会，产出 `EvolutionProposal`。它目前无人调度。设计：把议会作为 3.1 成对评判之上的**争议裁决层**——当单评委对某次晋升给出的胜率落在灰区（如 0.45–0.55）时，升级到议会多模型投票，降低误晋升。

---

## 4. 进化三：把闭环推广到"记忆"和"技能"

提示词只是可进化对象之一。平台已有 `LongTermMemory`、`Skill`、`AgentProfile` 三类"可学习资产"，同样的 A/B + 适应度机制可以复用。

### 4.1 记忆的语义召回（用起已建的图）
- `MemoryGraphService` 已建标签邻接图 + `GetRelatedMemoriesAsync`（图上 N 跳扩散），但 `BuildSystemPromptAsync` 的记忆注入仍是关键词 LIKE。
- 进化：注入链路改为 **关键词命中种子 → 图上扩散 → 重排取 top-K**，得到"语义关联召回"而非字面匹配。叠加改进设计书 §9 的 FTS5 作为种子命中的召回层。
- 度量：给注入的每条记忆记一个"是否被后续回答实际使用"的弱信号（回答与记忆的 n-gram 重合），反哺记忆的 `UpdatedAt`/权重，形成 Ebbinghaus 式加固/衰减（commit 历史里已提及 active consolidation 的意图，此处补齐度量闭环）。

### 4.2 技能的适应度
- `Skill` 已有 `TriggerKeywords`、`BoundAgentRole`。`MultiAiCouncilService.GetLowPerformingSkillsProposalsAsync` 已经在找"低效技能"。
- 进化：给技能也建 `champion/challenger`，当某技能命中的会话评估分持续偏低时，走 `MutateTemplateAsync` 同款机制生成技能描述的挑战者版本，A/B 后晋升。技能与提示词共用一套 variant 基础设施。

---

## 5. 进化四：主动工作循环（ProjectPulse 从"哨兵"到"工程师"）

`ProjectPulseService` 已实现"Git 增量 → 起 worktree → 跑协作管道 → ledger 记账 → 孤儿回收"的闭环（近期 commit 已修复并发/孤儿问题），但 `ProactiveSettings:Enabled=false`，且目标只是"分析增量"。

### 5.1 目标进化：从"分析 commit"到"推进 goal"
- 已有 `Project.PulseGoal` 与 `ProjectPulseLedger.GoalStatus/GoalIterations/GoalNotes` 字段——**目标驱动的循环工程基建已就位**。
- 进化：Pulse 的每一拍不只是被动响应 commit，而是**朝 `PulseGoal` 主动推进一步**（读状态 → 规划下一步 → 在 worktree 执行 → 自评是否更接近目标 → 更新 ledger），受 `MaxGoalIterations` 限制。这就是一个真正的"后台自治工程师"。

### 5.2 安全前置（必须先于 5.1）
主动写代码的循环风险最高，开启前必须具备：
- **执行档位**：Pulse 走 `Workspace` 档，但**限定在 worktree 隔离目录**（已是现状），且开启前应支持"仅提 PR 不合并"模式——产出分支 + `ProactiveSuggestion`，人工 review 后合并，而非自动推 main。
- **预算与熔断**：单 goal 的累计 token/时长上限；连续 N 次自评未推进目标则自动暂停并告警。
- **可观测**：每次循环的 plan/diff/自评写入 ledger，UI 可回放（对应改进设计书 §11 指标）。

### 5.3 分阶段
- Phase 1：`Enabled=true` 但 `AutoFixEnabled=false`——只做哨兵分析，产出建议，不写代码。验证信号质量。
- Phase 2：目标驱动 + "仅提 PR"模式。
- Phase 3：低风险变更（格式化、测试补全、文档）自动合并，高风险仍需人工。

---

## 6. 进化五：Provider 抽象为插件契约

改进设计书 §8 提到把 160 行 `TryParseJsonElement` 解析器策略化。从"进化"视角看，这不只是重构——它决定平台**能多快吸收新出现的 agent CLI**。

- 现状：接一个新 CLI 要改 `SetupProcessInfo`（200 行 switch，且现在还要处理 ExecutionProfile 的每档位分支）、`TryParseJsonElement`（多方言）、`GetTimeoutSeconds`、`SupportsPreWarm` 四处。
- 进化：定义 `ICliProvider` 契约，把 **参数拼装（含各档位 flag）+ 输出解析 + 能力声明（是否支持只读/预热/流式）** collocate 在一个类里。`ProviderRegistry`（已存在）做发现与映射。
- 收益：新增 provider = 新增一个类 + 注册一行；ExecutionProfile 的档位映射从"散落在巨函数各分支"变成"每个 provider 自己声明它的 readonly flags"，安全审计面收敛到单点。
- 这是面向"AI CLI 生态快速演化"的适应性投资：谁能最快接入下一个强力 CLI，谁就领先。

---

## 7. 依赖关系与优先级

```
                 ┌─────────────────────────────┐
    [已完成] 执行档位 (ExecutionProfile) ────────┐
                 └─────────────────────────────┘  │ 是 §5 主动循环的安全前置
                                                   ▼
 §3 可信评委 ──必须先于──► §2 安全通电 ──产生数据──► §4 记忆/技能进化
 (Golden Set/成对/去偏)      (队列化+全路径eval)         (复用 variant 基建)
        │                                              
        └──────────► §5 主动工作循环（最高价值，最高风险，最后做）
 §6 Provider 插件化：独立轨道，任何时候可做，是 §2/§5 扩容的地基
```

| 优先级 | 项 | 理由 | 前置 |
|--------|-----|------|------|
| **P0** | §3 可信评委（Golden Set + 成对比较） | 没有它，通电=让平台朝噪声漂移 | 无 |
| **P0** | §2 Stage A 影子评估（队列化 + 本地评委 + 全路径 stamp） | 攒数据、验成本，零服务风险 | §3 |
| **P1** | §2 Stage B 受控进化（提案式晋升） | 人在环，安全开闸 | §2A、§3 |
| **P1** | §6 Provider 插件契约 | 扩展性地基，与档位审计收敛叠加 | 无 |
| **P2** | §4 记忆语义召回 | 用户可感知的质量提升 | FTS5（改进书§9） |
| **P2** | §5 主动工作循环（哨兵→PR→自动） | 平台的终极形态，风险最高 | 档位✓、可观测、预算熔断 |

---

## 8. 度量：怎么知道"进化"真的在发生

进化平台必须能证明自己在变好，否则就是在烧钱空转。核心指标（对应改进书 §11 的 Meter）：

- **闭环健康**：每周晋升次数、回归回滚次数、变异生成数；challenger 平均存活试验数。
- **质量趋势**：各 role 的滚动均分（或成对胜率）随周上升曲线；黄金集上评委与人工一致率（评委可信度看板）。
- **成本**：每次进化 tick 的评估 token 花费；每晋升一次的边际收益（分数提升 / token 花费）。
- **主动价值**（§5 上线后）：Pulse 提出的建议被人工采纳率；自动合并的低风险变更的事后回滚率。

一条硬规则：**任何自动晋升/自动合并，都必须在其对应看板上留下可回放的证据链**（用了哪个 variant、评委是谁、赢了多少、对比样本是什么）。不可解释的进化不允许自动生效。

---

## 附录：本次已落地的执行档位（进化的安全前提）

`ExecutionProfile{ReadOnly, Workspace, Privileged}` 已贯穿 `ICliExecutor → SetupProcessInfo → 预热池`。非管理员的聊天/流式/协作三条路径走 `ReadOnly`，各 provider 在该档去除自动批准/绕过沙箱标志（claude `--permission-mode plan`、codex `--sandbox read-only`、其余去除 `--dangerously-skip-permissions`/`--allow-all-tools`/`--yolo`）。这是 §5 主动写代码循环得以安全开启的前提——能力边界现在由进程档位保证，而非可绕过的正则。下一步硬化：非管理员 ReadOnly 请求指向一次性隔离工作目录（纵深防御）。
