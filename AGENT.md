# AGENT.md

The rules for AI agents live in [AGENTS.md](AGENTS.md); read and follow that file. Project guidance is in [CLAUDE.md](CLAUDE.md).

## Database protection (summary)

**Never delete or wipe the database.**

- Do not run `rm AiChatApp/chat.db` or any command that deletes a `.db` file
- Do not run destructive SQL such as `DROP TABLE` or `DELETE FROM` without a `WHERE` clause
- Do not call anything that wipes or recreates the database (e.g. an unconditional `EnsureDeleted()`)
- A database reset requires the user's **explicit, word-for-word confirmation** and a backup taken beforehand

The database stores users' chat history, memories, skills and project data. Once deleted it cannot be recovered.
