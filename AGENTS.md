# AGENTS.md

Agent 行为约束与规则，所有 AI Agent 必须严格遵守。

## 数据库保护

**绝对禁止删除或清空数据库。**

- 不得执行 `rm AiChatApp/chat.db` 或任何删除 `.db` 文件的命令
- 不得执行 `DROP TABLE`、`DELETE FROM`（无 WHERE 条件）等破坏性 SQL
- 不得调用任何会清空或重建数据库的操作（如无条件 `EnsureDeleted()`）
- 如需重置数据库，必须**明确获得用户的逐字确认**后方可执行，且须提前备份

**生产数据库位置（2026-10-25 起）**：`/home/ubuntu/data/aichatapp/chat.db`，在 git 工作区之外，由 systemd drop-in
`/etc/systemd/system/aichatapp.service.d/database.conf` 通过 `ConnectionStrings__DefaultConnection` 指定。
`AiChatApp/chat.db`（appsettings.json 的默认值）只是本地开发用，不是生产数据。不得把数据库移回仓库目录。

- 2026-10-25 事故：在仓库里执行 `git checkout main && git merge --ff-only ...` 时，旧分支还跟踪着 `chat.db`，
  git 先覆盖、再删除了正在使用的数据库（并没有执行 `rm`）。**不要 checkout 到 `11b2a1e` 之前的提交或分支**
  （它们仍跟踪 `chat.db` 等运行时数据）；需要查看旧代码请用 `git show <rev>:<path>` 或 `git worktree add`。
- 备份：每天 03:30 cron 运行 `~/bin/backup-aichat-db.sh` → `~/backups/aichatapp/`（保留 14 天）。
  做任何有风险的操作（迁移、批量修改数据、git 分支操作）之前，先手动运行一次该脚本。
- 重启请用 `./restart.sh`（systemd `aichatapp.service`），不要直接启动 dotnet 进程。

数据库中存储着用户的聊天记录、记忆、技能和项目数据，一旦删除无法恢复。
