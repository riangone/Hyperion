---
name: dotnet-silent-build
description: Use this skill whenever executing dotnet build or dotnet test commands in an AI chat context. Applies silent flags and redirects output to log files to prevent chat clutter while preserving full diagnostic data for debugging.
version: 1.0.0
category: workflow
tags: [dotnet, cli, build, test, workflow, logging]
---

# DotNet Silent Build & Test

Optimized CLI execution pattern for .NET projects in AI-assisted development workflows.

## When to Use

- Running `dotnet build` in an AI chat environment
- Running `dotnet test` in an AI chat environment
- Any `dotnet` CLI command that produces verbose output in a chat context
- When you need to verify build/test results without flooding the conversation

## Do Not Use When

- Running commands in a CI/CD pipeline (full output is needed there)
- Debugging a specific build failure where real-time output is required
- The user explicitly asks to see full command output

## Standard Commands

### Build

```bash
dotnet build -v q --nologo > build.log 2>&1
```

### Test

```bash
dotnet test -v q --nologo > test.log 2>&1
```

### Check Result

```bash
echo $?
```

- Exit code `0` = success
- Exit code non-zero = failure, read the corresponding `.log` file

## Flag Reference

| Flag | Purpose |
|------|---------|
| `-v q` | Quiet verbosity — suppresses most build/test progress output |
| `--nologo` | Suppresses the .NET copyright and version banner |
| `> file.log 2>&1` | Redirects both stdout and stderr to a log file |

## Workflow

1. Execute the silent command
2. Check exit code with `echo $?`
3. Report only the final status (pass/fail + summary counts) to the user
4. If failure: read the `.log` file to locate the specific error, then present a focused diagnosis

## Why This Pattern

- **Chat hygiene**: Verbose build output (hundreds of lines) makes conversations unreadable
- **Data preservation**: Full diagnostic output is retained in the log file for later inspection
- **Efficiency**: AI agents can still parse logs when needed, without burdening the main conversation

## Example Reporting

### Success
```
Build: passed (0 warnings, 0 errors)
Tests: 437 passed, 0 failed
```

### Failure
```
Build: FAILED
Error: Services/PdfFontLoader.cs(69,12): CS0103: The name 'fontCache' does not exist
```

## Limitations
- Use this skill only when the task clearly matches the scope described above.
- Do not suppress output when the user needs to see real-time progress.
- If log files accumulate, clean them up or add to `.gitignore`.
