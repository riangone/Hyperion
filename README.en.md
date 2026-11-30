# Hyperion

[日本語](README.md) | **English**

> One Hub. Every AI CLI. Always On.

A self-hosted Web & PWA interface for orchestrating multiple AI CLI tools (`antigravity`, `claude`, `codex`, `copilot`, `opencode`, `dsh`, etc.) and local LLMs on your VPS — no SSH required. Use your existing CLI subscriptions from desktop or mobile browsers to save API costs.

> 🚧 Hyperion is still being actively developed, so expect bugs, design mistakes and rough edges. If you spot a problem or have an idea, please [open an issue](https://github.com/riangone/Hyperion/issues).

## Features

- **Multi-CLI Orchestration**: Switch seamlessly between multiple AI CLIs on the same server, with unified streaming output, concurrency control, and automatic fallback chains (`ResilientCliExecutor`).
- **Cross-Device Web & PWA**: Mobile-friendly responsive UI (HTMX + Tailwind CSS + DaisyUI) with PWA installability and RFC 8291/8292 Web Push notifications.
- **Security**: Cookie auth (BCrypt), WebAuthn / Passkey (FIDO2), optional email two-factor login, CSRF origin enforcement, and role-based access control.
- **Workspace & File Manager**: Project-scoped sessions, built-in Web File Manager with configurable `AllowedRoots`.
- **Context Compaction & Memory**: Automatic conversation compaction and optional local vector embedding memory.

## Quick Start

### Prerequisites
- .NET 10 SDK
- At least one AI CLI installed and authenticated in `PATH` (e.g., `antigravity`, `claude`, `codex`, `opencode`, etc.)

### 1. Configure
Put environment-specific values in `Hyperion/appsettings.Local.json` (gitignored) or environment variables, not in `appsettings.json`:
- `ConnectionStrings:DefaultConnection`: SQLite database path (default: `Data Source=chat.db`).
- `Fido2:RPID` & `Fido2:Origins`: Your domain for Passkey login.
- `FileManager:AllowedRoots`: Whitelisted directories for the Web File Manager.
- `WebPush:VapidPublicKey` / `VapidPrivateKey` / `VapidSubject`: Optional VAPID keys for Web Push.

### 2. Database Schema
EF Core Migrations are applied automatically on startup. A reference SQLite schema (table definitions only, no data) is also available at [`docs/schema.sql`](docs/schema.sql).

### 3. Build & Run
```bash
dotnet build
dotnet test
dotnet run --project Hyperion
```
Open `http://localhost:5000` in your browser.
