# AGENTS.md

Behavioral rules for every AI agent working in this repository. They are mandatory.

## Database protection

**Never delete or wipe the database.**

- Do not run `rm AiChatApp/chat.db` or any command that deletes a `.db` file
- Do not run destructive SQL such as `DROP TABLE` or `DELETE FROM` without a `WHERE` clause
- Do not call anything that wipes or recreates the database (e.g. an unconditional `EnsureDeleted()`)
- A database reset requires the user's **explicit, word-for-word confirmation** and a backup taken beforehand

**Production database location (since 2026-10-25)**: `/home/ubuntu/data/aichatapp/chat.db`, outside the git working tree. It is set through
`ConnectionStrings__DefaultConnection` in the systemd drop-in `/etc/systemd/system/aichatapp.service.d/database.conf`.
`AiChatApp/chat.db` (the `appsettings.json` default) is for local development only and holds no production data. Never move the database back into the repository.

- Incident on 2026-10-25: running `git checkout main && git merge --ff-only ...` in the repository, while an old branch still tracked `chat.db`,
  made git overwrite and then delete the live database (no `rm` was involved). **Do not check out commits or branches older than `11b2a1e`**
  (they still track `chat.db` and other runtime data). To look at old code use `git show <rev>:<path>` or `git worktree add`.
- Backups: cron runs `~/bin/backup-aichat-db.sh` daily at 03:30 → `~/backups/aichatapp/` (kept for 14 days).
  Run that script manually before any risky operation (migrations, bulk data changes, git branch operations).
- Restart with `./restart.sh` (systemd `aichatapp.service`). Never start the dotnet process directly.

The database stores users' chat history, memories, skills and project data. Once deleted it cannot be recovered.
