# ⑤ Goal 生命周期与预算护栏 — 详细设计书

- 版本:1.0(2026-07-04)
- 基线:`feature/hyperion-improvements`,`PulseGoal` 单次 pulse 内 goal 迭代循环(`PulseActionService.ExecuteAsync` 的 `maxGoalIterations` 循环 + `CheckGoalAchievedAsync` 独立 judge)已落地之后
- 定位:loop-gaps 系列第 5 冊。④(横断循环)负责全局预算熔断与评委可信度;本冊只解决 **goal 自身的生命周期**——目标何时开始、如何跨 pulse 延续、何时结束、单个目标最多花多少钱。可独立于 ①②③ 实施,且**应先于把 `ProactiveSettings:Enabled` 真正打开**。
- 读者:负责实现的 AI/工程师。所有文件路径、列名、配置键都是最终值,照写即可。

---

## 0. 一句话结论

现在的 goal 循环是"**被 commit 事件门控的、无记忆的、永不关闭的**"循环:judge 判定 achieved 之后下一个 commit 会让同一个目标重新跑一遍;目标没完成时必须干等外部 commit 才能续跑;而且每次 pulse 从 HEAD 新开分支,上一轮的成果根本不在下一轮的工作区里。本设计给 goal 加上**状态机(active → achieved / abandoned)**、**跨 pulse 的专属分支(进度连续性)**、**终身迭代预算**和**无 commit 续跑**,让循环真正做到"**由目标开始,由目标结束**",定时器只负责发现世界变了。

---

## 1. 现状问题(代码级确认)

| # | 问题 | 位置 | 后果 |
|---|------|------|------|
| P1 | goal 达成状态只写入单次运行的 ledger(`ProjectPulseLedger.GoalStatus`),`Project.PulseGoal` 永不关闭 | `PulseActionService.cs:175`(`hasGoal` 只看 `PulseGoal` 非空) | judge 判 achieved 后,下一个 commit 仍进入完整 goal 循环,同一目标反复烧钱 |
| P2 | 目标未完成(`max_iterations_reached`)时,循环不会主动续跑,必须等下一个外部 commit | `ProjectPulseService.cs:212`(`cursor.LastKnownHash == currentHash` 直接 return) | goal 进度被外部事件门控,与 goal 驱动理念相反 |
| P3 | 每次 pulse 都 `git worktree add -b pulse/… HEAD` 从当前 HEAD 新建分支 | `WorktreeManagerService.CreateAsync`(`worktree add -b {branch} … HEAD`)、`PulseActionService.cs:136` | 上一轮 goal 的改动留在旧 `pulse/*` 分支上,除非人工 merge,下一轮从零开始;judge 反馈(`lastJudgeNotes`)也只活在单次运行内 |
| P4 | 没有任何针对单个 goal 的成本上限 | 每次 pulse 最多 `MaxGoalIterations`(3)次迭代,但 pulse 次数无限 | 一个永远达不成的目标 = 永动烧钱机(每次迭代 ≈ 3 个 agent CLI 调用 + 4 维 eval + 1 次 judge 调用) |

---

## 2. 设计总览

### 2.1 Goal 状态机(存于 `Projects` 行)

```
                 PUT project (pulseGoal 非空且文本变化)
   (无目标) ────────────────────────────────────────▶ active
      ▲                                                 │
      │ PUT project (pulseGoal 清空)                     │
      ◀─────────────────────────────────────────────────┤
                                                        │
              judge 判定 achieved                        │
   achieved ◀───────────────────────────────────────────┤
      │                                                 │
      │ POST /goal/reopen                               │
      └────────────────────────────▶ active             │
                                                        │
              终身预算耗尽 / POST /goal/abandon           │
   abandoned ◀──────────────────────────────────────────┘
      │
      │ POST /goal/reopen
      └────────────────────────────▶ active
```

状态值(`Projects.PulseGoalStatus`,TEXT):

| 值 | 含义 | goal 循环是否进入 |
|----|------|------------------|
| `NULL` / `''` | 无目标 | 否(普通单轮 pulse) |
| `active` | 目标进行中 | **是** |
| `achieved` | 独立 judge 已确认达成 | 否(普通单轮 pulse) |
| `abandoned` | 预算耗尽或人工放弃 | 否(普通单轮 pulse) |

**核心不变式**:`PulseActionService` 进入 goal 模式的条件从"`PulseGoal` 非空"改为"`PulseGoal` 非空 **且** `PulseGoalStatus == "active"`"。这一行改动单独就修复 P1。

### 2.2 三个配套机制

1. **Goal 专属分支**(修 P3):目标生命周期内所有 pulse 复用同一分支 `Projects.PulseGoalBranch`,每次 pulse 开始时把主仓库最新 HEAD merge 进来。进度和 judge 反馈跨 pulse 累积。
2. **终身迭代预算**(修 P4):`Projects.PulseGoalIterationsUsed` 累计整个 goal 生命周期消耗的迭代次数(每次 `CooperateAsync` = 1 次),超过 `GoalTotalIterationBudget` 自动转 `abandoned` 并通知人工。
3. **无 commit 续跑**(修 P2):定时 tick 发现"无新 commit,但有 active goal 且上一轮以 `max_iterations_reached` 结束且预算未耗尽"时,发起 `SourceType="goal_resume"` 的 pulse。默认关闭(`GoalResumeEnabled=false`),预算护栏验证后再开。

---

## 3. 数据模型变更

### 3.1 `Projects` 新列(`AiChatApp/Models/Project.cs`)

```csharp
// ===== Goal 生命周期(loop-gaps ⑤)=====
// PulseGoal 非空时的状态机: "active" | "achieved" | "abandoned"。
// null/空 = 无目标。goal 循环只在 active 时进入。
public string? PulseGoalStatus { get; set; }

// 目标生命周期内累计消耗的迭代次数(每次 CooperateAsync 调用 = 1)。
// 在昂贵调用【之前】自增并落库,进程崩溃不产生免费迭代。
public int PulseGoalIterationsUsed { get; set; }

// 目标专属分支。首次 goal pulse 时创建(goal/{projectId}-{yyyyMMddHHmmss}),
// 之后所有 goal pulse / resume 复用,保证进度跨 pulse 累积。
public string? PulseGoalBranch { get; set; }

// 最近一次独立 judge 的意见。跨 pulse 传递反馈用(resume 时作为首轮 lastJudgeNotes 种子)。
public string? PulseGoalLastNotes { get; set; }

public DateTime? PulseGoalSetAt { get; set; }
public DateTime? PulseGoalCompletedAt { get; set; }   // achieved/abandoned 的时刻
```

> 设计取舍:不新建 `ProjectGoal` 表。单项目同时只有一个目标,历史已由 `ProjectPulseLedger`(每次 pulse 的 `GoalStatus`/`GoalIterations`/`GoalNotes`)完整记录,再建表是重复。将来若需多目标并行再拆表。

### 3.2 `ProjectPulseLedger`(`AiChatApp/Models/ProjectPulseLedger.cs`)

无新列。扩展两个字段的**取值约定**(更新类内注释):

- `SourceType` 新增值 `"goal_resume"`(无新 commit 的续跑)。现有 `"git_commit"` 不变。
- `GoalStatus` 新增值:
  - `"budget_exhausted"` — 本次运行中(或运行前检查时)终身预算耗尽,goal 转 abandoned
  - `"merge_conflict"` — 把主仓库 HEAD merge 进 goal 分支时冲突,本次 pulse 中止待人工处理

### 3.3 Schema 补列(`AiChatApp/Extensions/ApplicationExtensions.cs` 的 `InitializeDatabaseAsync`)

在现有 `Projects.PulseGoal` 补列段(约 447 行附近)之后追加,完全沿用现有 `PRAGMA table_info` → `ALTER TABLE` 模式:

```sql
ALTER TABLE Projects ADD COLUMN PulseGoalStatus TEXT;
ALTER TABLE Projects ADD COLUMN PulseGoalIterationsUsed INTEGER NOT NULL DEFAULT 0;
ALTER TABLE Projects ADD COLUMN PulseGoalBranch TEXT;
ALTER TABLE Projects ADD COLUMN PulseGoalLastNotes TEXT;
ALTER TABLE Projects ADD COLUMN PulseGoalSetAt DATETIME;
ALTER TABLE Projects ADD COLUMN PulseGoalCompletedAt DATETIME;
```

**回填**(补列后无条件执行一次,幂等):

```sql
UPDATE Projects
SET PulseGoalStatus = 'active', PulseGoalSetAt = CURRENT_TIMESTAMP
WHERE PulseGoal IS NOT NULL AND TRIM(PulseGoal) <> ''
  AND (PulseGoalStatus IS NULL OR PulseGoalStatus = '');
```

---

## 4. 配置项(`appsettings.json` → `ProactiveSettings`)

```jsonc
"ProactiveSettings": {
  // ……现有键不变……
  "MaxGoalIterations": 3,            // 既存:单次 pulse 内迭代上限(含义不变)
  "GoalTotalIterationBudget": 12,    // 新增:单个 goal 生命周期迭代总预算。<=0 时按 12 处理
  "GoalResumeEnabled": false,        // 新增:无 commit 续跑总开关。默认 false(安全灰度)
  "GoalResumeCooldownMinutes": 30    // 新增:两次 resume 之间的最小间隔。<=0 时按 30 处理
}
```

读取方式与现有代码一致(`_configuration.GetValue<...>("ProactiveSettings:X")` + 兜底默认值),不引入 Options 类(与 `PulseActionService` 现状保持同风格)。

---

## 5. `PulseActionService.ExecuteAsync` 变更

### 5.1 进入条件与预算预检(替换 `PulseActionService.cs:175-178`)

```csharp
var totalBudget = _configuration.GetValue<int?>("ProactiveSettings:GoalTotalIterationBudget") is int b && b > 0 ? b : 12;

// goal 模式 = 目标非空 && 状态 active(P1 修复点)
var hasGoal = !string.IsNullOrWhiteSpace(project.PulseGoal)
              && project.PulseGoalStatus == "active";

if (hasGoal && project.PulseGoalIterationsUsed >= totalBudget)
{
    // 预算已耗尽:goal 转 abandoned,本次按普通单轮 pulse 继续执行
    await TransitionGoalAsync(project, "abandoned",
        $"Goal budget exhausted ({project.PulseGoalIterationsUsed}/{totalBudget} iterations). Review branch '{project.PulseGoalBranch}'.", ct);
    hasGoal = false;
}

// 单次 pulse 的迭代上限 = min(每 pulse 上限, 剩余终身预算)
var perPulseMax = Math.Max(1, _configuration.GetValue<int?>("ProactiveSettings:MaxGoalIterations") ?? 3);
var maxGoalIterations = hasGoal
    ? Math.Max(1, Math.Min(perPulseMax, totalBudget - project.PulseGoalIterationsUsed))
    : 1;
```

### 5.2 分支策略(修 P3,替换 `PulseActionService.cs:136-137` 与 `:151`)

```csharp
string branchName;
bool reuseGoalBranch = hasGoal && !string.IsNullOrEmpty(project.PulseGoalBranch);

if (hasGoal)
{
    branchName = reuseGoalBranch
        ? project.PulseGoalBranch!
        : $"goal/{project.Id}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
}
else
{
    branchName = $"pulse/{DateTime.UtcNow:yyyyMMdd-HHmmss}-{ledger.Id}";   // 现状不变
}
ledger.BranchName = branchName;
await _db.SaveChangesAsync(ct);
```

worktree 创建(在既有 `GetProjectLock` 临界区内):

```csharp
if (reuseGoalBranch)
{
    worktreePath = await _worktreeManager.CreateFromExistingBranchAsync(project.RootPath, branchName, ct);

    // 把主仓库最新进展 merge 进 goal 分支(newHash 即本次 pulse 检测到的 HEAD;
    // goal_resume 时 newHash == 当前 HEAD,merge 为 no-op)
    var mergeOk = await MergeIntoWorktreeAsync(worktreePath, newHash);
    if (!mergeOk)
    {
        // merge --abort 已在 MergeIntoWorktreeAsync 内执行
        ledger.Status = "failed";
        ledger.GoalStatus = "merge_conflict";
        ledger.ResultSummary = $"Merging {newHash[..8]} into goal branch '{branchName}' conflicted. Resolve manually, then re-trigger. Goal remains active.";
        ledger.CompletedAt = DateTime.UtcNow;
        await _worktreeManager.RemoveAsync(project.RootPath, worktreePath, branchName, deleteBranch: false, ct);
        worktreePath = null;
        await _db.SaveChangesAsync(ct);
        await NotifyAsync(project.Id, "Project Pulse - Goal Merge Conflict",
            $"Goal branch '{branchName}' conflicts with latest commits. Manual resolution required.", "pulse_goal", ledger.Id, ct);
        await UpdateCursorAsync(project.Id, newHash, ct);   // 游标仍推进,避免同一冲突反复触发
        return;
    }
}
else
{
    worktreePath = await _worktreeManager.CreateAsync(project.RootPath, branchName, ct);  // 现状
    if (hasGoal)
    {
        project.PulseGoalBranch = branchName;
        await _db.SaveChangesAsync(ct);
    }
}
```

新增私有辅助 `MergeIntoWorktreeAsync(worktreePath, commitHash)`:在 worktree 目录执行 `git merge --no-edit {commitHash}`,退出码非 0 时执行 `git merge --abort` 并返回 false。实现风格照抄现有 `CommitWorktreeChangesAsync`(`ProcessStartInfo` + 日志)。

**分支清理规则**:goal 分支在 `active` 期间**永不删除**(`RemoveAsync` 一律 `deleteBranch: false`,worktree 本身照常移除)。`achieved`/`abandoned` 后分支保留,供人工 review/merge;通知里附分支名。

### 5.3 迭代循环内的预算计账与反馈种子(修改 `:180-261` 循环)

- 循环开始前,种子化跨 pulse 反馈:`string? lastJudgeNotes = hasGoal ? project.PulseGoalLastNotes : null;`(替换现在的 `= null`)。
- **每次迭代进入时、调用 `CooperateAsync` 之前**:

```csharp
if (hasGoal)
{
    project.PulseGoalIterationsUsed++;
    await _db.SaveChangesAsync(ct);   // 先扣费后干活:崩溃不产生免费迭代
}
```

- 每次 judge 返回后(无论 achieved 与否):`project.PulseGoalLastNotes = reasoning;`(与 ledger 一起在循环外统一 save 亦可,但 achieved/中断分支较多,建议 judge 返回处立即赋值、依赖后续 SaveChanges 落库)。

### 5.4 终态迁移(循环结束后)

在现有 `ledger.GoalStatus = goalStatus` 写入点(`:267` 与 `:288`)之后追加:

```csharp
if (hasGoal)
{
    switch (goalStatus)
    {
        case "achieved":
            await TransitionGoalAsync(project, "achieved",
                $"Goal achieved after {project.PulseGoalIterationsUsed} total iteration(s) on branch '{branchName}'. {lastJudgeNotes}", ct);
            break;
        case "max_iterations_reached" when project.PulseGoalIterationsUsed >= totalBudget:
            goalStatus = "budget_exhausted";               // ledger 上也如实记录
            ledger.GoalStatus = goalStatus;
            await TransitionGoalAsync(project, "abandoned",
                $"Goal budget exhausted ({totalBudget} iterations) without achievement. Review branch '{branchName}'.", ct);
            break;
        // max_iterations_reached 且预算未尽:goal 保持 active,等下次 commit 或 resume
    }
}
```

新增私有方法 `TransitionGoalAsync(Project project, string newStatus, string reason, CancellationToken ct)`:

1. **防写覆盖**:从 `_db` 重新加载该 `Projects` 行,若 `PulseGoal` 文本与本次运行开始时的快照不一致(用户中途改了目标),则只记日志、**不写状态**,直接返回。
2. 写 `PulseGoalStatus = newStatus`、`PulseGoalCompletedAt = DateTime.UtcNow`、`PulseGoalLastNotes = reason`,SaveChanges。
3. 发 SignalR `ProactiveMessage`(group `project-{id}`,`Type = "pulse_goal"`,Title 按状态:`"Project Pulse - Goal Achieved"` / `"Project Pulse - Goal Abandoned"`)。
4. 写一条 `ProactiveSuggestion`(复用现有表;`UserId = project.UserId`,内容 = reason + 分支名 + "reopen 可重新激活"),让达成/放弃出现在既有建议流里。

> 注:`ExecuteAsync` 入参 `project` 是 `ProjectPulseService` 中**另一个 DI scope 的 DbContext** 加载的实体(见 `ProjectPulseService.cs:146` 与 `:163-167` 的注释),不能直接靠 `_db.SaveChangesAsync` 持久化它的属性变更。实现时统一改为:`ExecuteAsync` 开头用 `_db` 按 `project.Id` 重新加载一份 tracked 实体(含 `PulseGoal*` 字段),后续所有 goal 字段读写都走这份实体;入参 `project` 仅用于 `RootPath`/`Name`/`Agents` 等只读信息。**这是本设计最容易踩的坑,务必执行。**

### 5.5 `BuildAgentTask` 适配 resume(修改 `:338-369`)

新增参数 `bool isResume`。`isResume == true` 时 diff 段替换为:

```
No new external commits. You are RESUMING work toward the long-term goal on the same branch.
Your previous progress is already present in the worktree. Focus on the judge feedback below.
```

其余(goal 段、iteration 计数、judge 反馈注入)不变。注意 iteration 展示改为全生命周期口径:`This is iteration {project.PulseGoalIterationsUsed} of a lifetime budget of {totalBudget}`(替代现在的 `{iteration}/{maxIterations}`,让 agent 知道真实预算压力)。

---

## 6. `ProjectPulseService` 变更(无 commit 续跑,修 P2)

`ProcessProjectAsync`(`ProjectPulseService.cs:212-216`)的"无新 commit 即 return"处插入:

```csharp
if (cursor.LastKnownHash == currentHash)
{
    if (await ShouldResumeGoalAsync(project, db, ct))
    {
        var resumeKey = $"{currentHash[..8]}:resume-iter{/* project.PulseGoalIterationsUsed */0}";
        // SourceKey 含 IterationsUsed:同一进度状态只会尝试一次(撞唯一索引
        // IX_ProjectPulseLedgers_Dedup 即视为已处理),迭代推进后 key 变化才允许下一次 resume
        await pulseAction.ExecuteAsync(project, resumeKey, currentHash, currentHash,
            sourceType: "goal_resume", ct);
        return;
    }
    _logger.LogDebug("No new commits for project {Name}.", project.Name);
    return;
}
```

`ShouldResumeGoalAsync(project, db, ct)` 返回 true 需**全部**满足:

1. `GoalResumeEnabled == true`(配置);
2. `project.PulseGoal` 非空且 `PulseGoalStatus == "active"`;
3. `PulseGoalIterationsUsed < GoalTotalIterationBudget`;
4. 该项目最近一条 goal 相关 ledger(`GoalStatus IS NOT NULL`,按 `CreatedAt` 降序第一条)的 `GoalStatus == "max_iterations_reached"`(achieved/budget_exhausted/merge_conflict/failed 都不自动续跑——merge_conflict 和 failed 需人工介入或新 commit);
5. 距该条 ledger 的 `CompletedAt` 已过 `GoalResumeCooldownMinutes` 分钟。

**`PulseActionService.ExecuteAsync` 签名变更**:追加可选参数 `string sourceType = "git_commit"`,方法内所有硬编码 `"git_commit"`(`:62`、`:89`、`:120`)改用该参数。`oldHash == newHash` 时 `GetDiffSummaryAsync` 返回空,`diffSummary` 置为 `"(no new commits — goal resume)"`,并以 `sourceType == "goal_resume"` 作为 `BuildAgentTask` 的 `isResume` 依据。

**手动触发**(`TriggerProjectPulseAsync`,含 `/trigger` 端点):管理员显式触发时,`ShouldResumeGoalAsync` 的条件 1(总开关)和 5(冷却)**豁免**,条件 2/3/4 仍强制。实现:给 `ProcessProjectAsync` 加 `bool manualTrigger = false` 参数向下传递。

---

## 7. `WorktreeManagerService` 变更

新增方法(与 `CreateAsync` 同风格):

```csharp
/// goal 分支続行用: 既存ブランチから worktree を作る(-b を付けない)。
/// ブランチが存在しない場合は InvalidOperationException(呼び出し側で新規作成パスに
/// フォールバックさせるため、握りつぶさない)。
public async Task<string> CreateFromExistingBranchAsync(string repoRootPath, string branchName, CancellationToken ct)
```

实现:`git worktree add "{worktreePath}" {branchName}`(无 `-b`)。其余(路径计算 `ComputeWorktreePath`、错误处理、日志)与 `CreateAsync` 相同。

调用侧兜底:`PulseActionService` 捕获该异常(分支被人工删除的情况)后,清空 `project.PulseGoalBranch`、按"首次 goal pulse"路径新建分支,并记 Warning 日志。

---

## 8. API 变更

### 8.1 `PUT /api/projects/{id}`(`ProjectService.UpdateProjectAsync`,`ProjectService.cs:80-89`)

语义扩展(全部在 `UpdateProjectAsync` 内实现):

| 输入 | 动作 |
|------|------|
| `pulseGoal` 与现值相同(含都为空) | 现状不变,不碰生命周期字段 |
| `pulseGoal` 非空且文本变化(新设或改写) | `PulseGoalStatus="active"`,`PulseGoalIterationsUsed=0`,`PulseGoalBranch=null`(新目标从新分支开始),`PulseGoalLastNotes=null`,`PulseGoalSetAt=now`,`PulseGoalCompletedAt=null` |
| `pulseGoal` 清空(原来非空) | `PulseGoal=null` 且全部 `PulseGoal*` 字段置 null/0 |

### 8.2 新端点组(加入 `PulseEndpoints.cs`,路由 `/api/projects/{projectId}/goal`,`RequireAuthorization()`,所有权校验照抄现有 `pulse-ledger` 端点)

- `GET /` → `200 { goal, status, iterationsUsed, budget, branch, lastNotes, setAt, completedAt }`(budget 取配置值;无目标时 `goal=null,status=null`)。
- `POST /reopen`(`AdminOnly`)→ 仅当 `status ∈ {achieved, abandoned}`:置 `active`、`IterationsUsed=0`(重新给满预算)、`CompletedAt=null`;**保留** `PulseGoalBranch`(在原有进度上继续)。否则 `409`。
- `POST /abandon`(`AdminOnly`)→ 仅当 `status == active`:置 `abandoned`、`CompletedAt=now`、`LastNotes="Manually abandoned."`。否则 `409`。

两个 mutation 端点成功后都发一条 SignalR `ProactiveMessage`(`Type="pulse_goal"`)。

---

## 9. 边界情况与并发

| 场景 | 处理 |
|------|------|
| 运行中用户改了/清了 goal | `TransitionGoalAsync` 的防写覆盖(§5.4-1):状态写入前重读并比对 goal 文本,不一致则放弃写入。本次运行仍照旧完成(用的是快照) |
| resume 与新 commit 同 tick 到达 | `ProcessProjectAsync` 先判 commit(hash 不等走 commit 路径),resume 只在无新 commit 分支,天然互斥 |
| 同项目并发 pulse | 既有 `WorktreeManagerService.GetProjectLock(projectId)` 信号量已串行化 worktree 段;goal 字段读写都发生在锁内或其后,无需新锁 |
| `thresholdFailed`(eval 不达标提前 break) | 迭代已扣费(§5.3 先扣后跑);goal 保持 `active`,ledger 记 `failed`。ledger `GoalStatus` 为 `in_progress`,不满足 resume 条件 4,故不会自动重试,等下次 commit——符合"质量门失败需要新信息再试"的直觉 |
| judge 输出解析失败 | 现状(视为未达成)不变;照常扣费 |
| goal 分支被人工删除 | `CreateFromExistingBranchAsync` 抛异常 → 清 `PulseGoalBranch` → 走新建分支路径(§7) |
| `KeepFailedBranches=false` | 仅影响非 goal 的 `pulse/*` 分支;goal 分支按 §5.2 规则永不自动删除 |
| 项目删除 | goal 字段随 `Projects` 行删除;分支/worktree 残留由既有 reconciliation 与人工清理,现状不变 |
| resume 风暴 | 四重护栏:总开关默认关、冷却时间、SourceKey 含 IterationsUsed 的唯一索引去重、终身预算上限 |

---

## 10. 实施顺序与灰度

1. **步骤 1(纯止血,可独立发布)**:§3 schema + §5.1 进入条件(状态门控)+ §5.4 终态迁移 + §8.1 PUT 语义。效果:achieved/abandoned 后不再重复烧钱。`GoalResumeEnabled` 保持 false。
2. **步骤 2**:§5.2/§7 goal 专属分支 + §5.3 预算计账 + §5.5 提示词适配 + §8.2 API。效果:进度跨 pulse 累积、预算硬上限生效。
3. **步骤 3(最后)**:§6 resume。打开 `GoalResumeEnabled=true` 前,先用 `/trigger` 手动验证 resume 路径(手动触发豁免总开关)。

每步完成后运行 `dotnet build AiChatApp` 确认编译,并按 §11 场景验证。

## 11. 验收标准

以下场景全部通过(可用 `sqlite3 AiChatApp/chat.db` 直接改库伪造状态,配合 `POST /api/projects/{id}/pulse-ledger/trigger` 驱动):

1. **A1 达成即关闭**:设 goal → 跑一次 pulse 让 judge 返回 achieved(可用琐碎目标如"README 首行加一句话")→ `Projects.PulseGoalStatus='achieved'`,产生 ProactiveSuggestion;再 commit 一次并 trigger → 新 ledger 的 `GoalStatus='not_set'`(走了普通单轮),**没有** goal 迭代。
2. **A2 预算耗尽**:把 `PulseGoalIterationsUsed` 手动改到 `GoalTotalIterationBudget - 1`,goal 设为不可能达成 → 跑一次 pulse → 状态转 `abandoned`,ledger `GoalStatus='budget_exhausted'`,收到通知;再 trigger → 普通单轮。
3. **A3 进度连续**:goal 第一次 pulse 后记下 `PulseGoalBranch`;再 commit 并 trigger → 新 ledger `BranchName` 相同,且该分支上能看到两次 pulse 的提交依次叠加。
4. **A4 resume**:上一轮 `max_iterations_reached`、无新 commit、开关开、冷却已过 → tick 产生 `SourceType='goal_resume'` 的 ledger;同一进度下第二个 tick **不**产生第二条(唯一索引去重)。
5. **A5 改目标重置**:PUT 换新 goal 文本 → `IterationsUsed=0`、`Branch=null`、状态 `active`;下次 pulse 开新 `goal/*` 分支。
6. **A6 merge 冲突**:在主仓库提交与 goal 分支冲突的改动 → pulse 以 `GoalStatus='merge_conflict'` 失败、goal 仍 `active`、游标已推进、收到通知;人工解决后 trigger 可继续。
7. **回归**:无 goal 项目的 pulse 行为与现状完全一致(分支命名 `pulse/*`、单轮、ledger 字段同前)。

## 12. 范围外(留给其他设计书)

- 全局(跨 goal、跨项目)每日成本熔断、token 计量 → ④C(本冊的终身迭代预算是它的子集先行)
- judge 可信度校准、多模型仲裁 → ④B
- eval 队列化 → evolution-design §2.3
- goal 分支的自动 PR / 自动合并 → 明确**不做**,人工 review-merge 是本设计的终点
