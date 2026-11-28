# AiChatApp 改进计划执行报告（2026-10-25）

分支：`feature/hyperion-improvements`（未推送）· 测试 206/206 通过 · 服务已重启，向量检索已启用（见文末追加）。

## 各步骤结果

| 步骤 | 内容 | 结果 |
|---|---|---|
| 1 | 提交遗留改动、cookies.txt 取消跟踪、管理员密码加固 | 完成 |
| 2 | 核心模块测试 | 完成：测试从 27 个增加到 204 个 |
| 3 | 文档与目录整理 | 完成。设计文档移到 `docs/design/`；db 副本、临时脚本、merged 记忆转储移到 `_archive/`（已加入 gitignore，没有删除任何数据） |
| 4 | 稳定性 | 完成。空 catch 修复完毕，只剩 8 处有意忽略的 JsonException；后台任务全部有异常日志；加了 `/health` 和 `/api/health` |
| 5 | 可观测性和配额 | 完成，并修了 3 个问题：用量改成按时间窗口统计；Reviewer 打回的次数不再算作调用失败；额度可以配置 |
| 6 | CSRF | 完成。Origin/Referer 同源校验中间件统一覆盖 56 个写接口，不用改前端 |
| 7 | 拆分 CliExecutorService | 完成。拆成 IProviderAdapter；黄金测试保证启动参数和旧实现逐字节一致 |
| 8 | 拆分 index.html | 完成。从 5390 行降到 1353 行，JS/CSS 外部化；无头浏览器对比新旧两版，表现一致 |
| 9 | 记忆检索和多语言验证 | 完成。修复 FTS 召回为 0 的问题，加了可选的向量混合检索；验证闭环支持 pytest/npm/go/cargo |

## 重要发现
- **记忆检索对自然语言提问实际不起作用**：FTS5 MATCH 的隐式 AND 加上 trigram 分词器，导致整句提问命中 0 条。修复后，同样的真实数据能取到 200 个候选，耗时不超过 13ms。
- **上个会话留下的 Adapter 重构有一处回归**：未知 provider 一律拼 `--yolo`，claude 不支持这个参数。已修复，并补了测试。

## 追加：重启与向量检索（12:40–）

- **embedding 服务**：本机没有 llama.cpp / LM Studio，8080 端口还被 8 月遗留的 `python3 -m http.server` 占着。所以新写了 `tools/embedding-server/server.py`，基于已安装的 fastembed，使用 `paraphrase-multilingual-MiniLM-L12-v2`（384 维、220MB、约 50 种语言），以 systemd `aichat-embed.service` 常驻在 `127.0.0.1:8091/v1`，开机自启，内存上限 1.5G。
- **语义效果抽测**：「我喜欢喝咖啡」与「今日はコーヒーが飲みたい」的相似度为 0.85，与「服务器的磁盘快满了」只有 0.10。端到端测试里，用中文问「意大利面怎么做」能找回英文记忆 "pasta recipe"，两者没有任何字面重合。
- **修了 2 个启用后才会暴露的问题**：
  1. .NET 的 `PostAsJsonAsync` 用 chunked 方式发送请求体，服务端最初只认 Content-Length，结果每次请求都失败，并触发 2 分钟熔断。真实链路测试拦下了这个问题，已修复。
  2. 你有 2747 条记忆，而原先每次检索只补算 64 条向量，要聊 40 多次才能完全覆盖。新增 `EmbeddingWarmupService`，启动 15 秒后一次性补齐全部向量。
- **参数**：最长的 64 条一批实测要 13 秒，离原来 15 秒的超时太近。改为每批 32 条、超时 30 秒。
- **测试**：206/206 通过，新增 `BackfillAllAsync` 用例和真实服务端到端用例（服务不可用时自动跳过）。
- **重启**：由独立的 systemd 临时任务执行项目自带的 `restart.sh`，因为当前会话是服务的子进程，会随服务一起结束。健康检查和向量预热结果见邮件末尾。

## 仍需你决定
1. **合并分支** `feature/hyperion-improvements`（未推送）。
2. **清理 8080 端口**：上面那个 8 月遗留的 `http.server`（PID 561020，在 jump-jump-game 目录）。我没有动它。

## Commits
```
cfb0b77 docs(CLAUDE.md): document CSRF middleware, provider adapters, hybrid memory, multi-language verification, extracted frontend assets
9e51d42 fix(stats): windowed, configurable provider quotas; correct rejected-count label
fdf21c7 feat(harness): verification gate supports pytest, npm, go and cargo
1c6d236 feat(memory): fix FTS recall and add optional hybrid vector retrieval
eab1a2a refactor(ui): extract inline CSS/JS from index.html into css/app.css, js/app.js
0c3b732 feat(security): uniform Origin/Referer CSRF check for cookie-bearing writes
600e73f chore: archive root clutter and guard ProcessNoteChange background task
0fd7d51 refactor(cli): extract IProviderAdapter per provider from CliExecutorService
2457a4d feat(observability): add /api/stats/providers endpoint for latency, quota, and error rate tracking
0a27aa7 fix(stability): add logging to empty catches, manage background tasks via tracker, and add /health endpoints
2b75ca9 docs: organize design specifications into docs/design and align CLAUDE.md schema docs
e32d6e0 test(core): add unit tests for AiCollaboration, CliExecutor, ChatEndpoints, and MemorySearch
c2cebb4 chore(security): harden admin seeding and untrack cookies.txt
2af5bea feat(trading): update paper trading UI
1518f7f feat: add MCP client integration and dotnet test patch-verification gate
```
