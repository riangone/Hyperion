# GEMINI.md

Guidance for Gemini / Antigravity CLI agents working in this repository.

- Project overview, commands and architecture: [CLAUDE.md](CLAUDE.md) (the single source of truth; keep this file short)
- Mandatory agent rules, especially database protection: [AGENTS.md](AGENTS.md)

## Essentials

- AI Chat is an ASP.NET Core 10 Minimal API app (HTMX + Tailwind CSS + DaisyUI front end, EF Core + SQLite) that runs multiple AI CLIs
  (`antigravity`/agy, `claude`, `codex`, `opencode`, `dsh`, `copilot`) and OpenAI-compatible HTTP providers (`deepseek`, `lmstudio`, `llamacpp`) from the browser.
- Build: `dotnet build AiChatApp`. Test: `dotnet test AiChatApp.Tests` (use `--filter` for targeted runs).
- Restart: `./restart.sh` only (deferred restart). Never start dotnet directly, and never use `--now`.
- Never delete, drop or wipe the database. The production DB lives outside the repository.
- This repository is public. Put environment-specific values in `AiChatApp/appsettings.Local.json` (gitignored), never in `appsettings.json`.
