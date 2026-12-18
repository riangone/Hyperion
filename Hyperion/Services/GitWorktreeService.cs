using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Hyperion.Services;

public record GitWorktreeInfo(string WorktreePath, string BranchName);

public record GitOperationResult(bool Success, string Output, string Error);

public record GitDiffLine(string Type, int? OldLine, int? NewLine, string Content);

public record GitFileDiff(string Path, string Status, int Additions, int Deletions, List<GitDiffLine> Lines);

public record GitDiffResult(
    bool IsGitRepo,
    string WorkingDir,
    string Branch,
    bool IsWorktree,
    List<GitFileDiff> Files,
    string? Error = null);

public class GitWorktreeService
{
    private readonly ILogger<GitWorktreeService> _logger;
    private static readonly Regex HunkHeaderRegex = new(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@", RegexOptions.Compiled);
    private const long MaxUntrackedFileBytes = 200 * 1024;
    private const int MaxUntrackedLines = 500;

    public GitWorktreeService(ILogger<GitWorktreeService> logger)
    {
        _logger = logger;
    }

    public async Task<bool> IsGitRepositoryAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return false;

        var res = await RunGitAsync(path, ct, "rev-parse", "--is-inside-work-tree");
        return res.Success && res.Output.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string> GetCurrentBranchAsync(string path, CancellationToken ct = default)
    {
        var res = await RunGitAsync(path, ct, "rev-parse", "--abbrev-ref", "HEAD");
        return res.Success ? res.Output.Trim() : "";
    }

    public async Task<(bool Success, GitWorktreeInfo? Info, string Error)> CreateWorktreeAsync(
        string repoRoot, int sessionId, string? baseBranch = null, CancellationToken ct = default)
    {
        if (!await IsGitRepositoryAsync(repoRoot, ct))
            return (false, null, "Project directory is not a Git repository.");

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        var parentDir = Path.GetDirectoryName(fullRoot);
        if (string.IsNullOrWhiteSpace(parentDir))
            return (false, null, "Cannot determine parent directory for worktree.");

        var repoName = Path.GetFileName(fullRoot);
        var suffix = DateTime.UtcNow.ToString("MMddHHmmss");
        var branchName = $"hyperion/s-{sessionId}-{suffix}";
        var worktreesBase = Path.Combine(parentDir, ".hyperion-worktrees");
        Directory.CreateDirectory(worktreesBase);
        var worktreePath = Path.Combine(worktreesBase, $"{repoName}-s{sessionId}-{suffix}");

        var args = new List<string> { "worktree", "add", "-b", branchName, worktreePath };
        if (!string.IsNullOrWhiteSpace(baseBranch))
            args.Add(baseBranch.Trim());

        var res = await RunGitAsync(fullRoot, ct, args.ToArray());
        if (!res.Success)
        {
            _logger.LogWarning("Failed to create git worktree for session {SessionId}: {Error}", sessionId, res.Error);
            return (false, null, string.IsNullOrWhiteSpace(res.Error) ? res.Output : res.Error);
        }

        _logger.LogInformation("Created git worktree for session {SessionId} at {Path} (branch {Branch})", sessionId, worktreePath, branchName);
        return (true, new GitWorktreeInfo(worktreePath, branchName), string.Empty);
    }

    public async Task<GitOperationResult> RemoveWorktreeAsync(
        string repoRoot, string worktreePath, string? branchName = null, bool deleteBranch = false, CancellationToken ct = default)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        var res = await RunGitAsync(fullRoot, ct, "worktree", "remove", "--force", worktreePath);

        if (!res.Success && !Directory.Exists(worktreePath))
        {
            await RunGitAsync(fullRoot, ct, "worktree", "prune");
            res = new GitOperationResult(true, "Worktree pruned.", string.Empty);
        }

        if (res.Success && deleteBranch && !string.IsNullOrWhiteSpace(branchName))
        {
            var branchRes = await RunGitAsync(fullRoot, ct, "branch", "-D", branchName);
            if (!branchRes.Success)
                _logger.LogWarning("Worktree removed but failed to delete branch {Branch}: {Error}", branchName, branchRes.Error);
        }

        return res;
    }

    public async Task<GitOperationResult> MergeWorktreeBranchAsync(
        string repoRoot, string branchName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(branchName))
            return new GitOperationResult(false, string.Empty, "Branch name is required.");

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoRoot));
        var statusRes = await RunGitAsync(fullRoot, ct, "status", "--porcelain");
        if (!statusRes.Success)
            return new GitOperationResult(false, string.Empty, statusRes.Error);

        if (!string.IsNullOrWhiteSpace(statusRes.Output))
            return new GitOperationResult(false, string.Empty, "Main repository has uncommitted changes. Please commit or stash them before merging.");

        var mergeRes = await RunGitAsync(fullRoot, ct, "merge", "--no-ff", branchName, "-m", $"Merge branch '{branchName}'");
        if (!mergeRes.Success)
        {
            await RunGitAsync(fullRoot, ct, "merge", "--abort");
            return new GitOperationResult(false, mergeRes.Output, $"Merge failed (aborted): {mergeRes.Error}");
        }

        return mergeRes;
    }

    public async Task<GitDiffResult> GetDiffAsync(string workingDir, bool isWorktree = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
            return new GitDiffResult(false, workingDir ?? "", "", isWorktree, new(), "Working directory does not exist.");

        if (!await IsGitRepositoryAsync(workingDir, ct))
            return new GitDiffResult(false, workingDir, "", isWorktree, new(), "Not a Git repository.");

        var branch = await GetCurrentBranchAsync(workingDir, ct);
        var statusRes = await RunGitAsync(workingDir, ct, "status", "--porcelain=v1", "-uall");
        var statusMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var untrackedFiles = new List<string>();

        if (statusRes.Success && !string.IsNullOrWhiteSpace(statusRes.Output))
        {
            foreach (var rawLine in statusRes.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (rawLine.Length < 4) continue;
                var code = rawLine[..2];
                var filePath = rawLine[3..].Trim().Trim('"');
                if (filePath.Contains(" -> "))
                    filePath = filePath.Split(" -> ").Last().Trim('"');

                if (code == "??")
                {
                    statusMap[filePath] = "A";
                    untrackedFiles.Add(filePath);
                }
                else if (code.Contains('D'))
                {
                    statusMap[filePath] = "D";
                }
                else if (code.Contains('A'))
                {
                    statusMap[filePath] = "A";
                }
                else
                {
                    statusMap[filePath] = "M";
                }
            }
        }

        // Diff against HEAD (falls back to unstaged diff if repo has no commits yet)
        var diffRes = await RunGitAsync(workingDir, ct, "diff", "HEAD", "--no-color", "--unified=3");
        if (!diffRes.Success)
            diffRes = await RunGitAsync(workingDir, ct, "diff", "--no-color", "--unified=3");

        var files = ParseUnifiedDiff(diffRes.Output, statusMap);
        var seenPaths = new HashSet<string>(files.Select(f => f.Path), StringComparer.Ordinal);

        // Include untracked files as synthetic added diffs so new files can be reviewed too
        foreach (var relPath in untrackedFiles)
        {
            if (seenPaths.Contains(relPath)) continue;
            var fullPath = Path.Combine(workingDir, relPath);
            if (!File.Exists(fullPath)) continue;

            var fileInfo = new FileInfo(fullPath);
            if (fileInfo.Length > MaxUntrackedFileBytes)
            {
                files.Add(new GitFileDiff(relPath, "A", 0, 0, new List<GitDiffLine>
                {
                    new("hunk", null, null, $"@@ -0,0 +1 @@ (file too large: {fileInfo.Length / 1024} KB)")
                }));
                continue;
            }

            try
            {
                var bytes = await File.ReadAllBytesAsync(fullPath, ct);
                if (bytes.Contains((byte)0))
                {
                    files.Add(new GitFileDiff(relPath, "A", 0, 0, new List<GitDiffLine>
                    {
                        new("hunk", null, null, "@@ Binary file @@")
                    }));
                    continue;
                }

                var text = Encoding.UTF8.GetString(bytes);
                var rawLines = text.Replace("\r\n", "\n").Split('\n');
                var lines = new List<GitDiffLine>
                {
                    new("hunk", null, null, $"@@ -0,0 +1,{Math.Min(rawLines.Length, MaxUntrackedLines)} @@ (new file)")
                };
                int count = Math.Min(rawLines.Length, MaxUntrackedLines);
                for (int i = 0; i < count; i++)
                {
                    lines.Add(new GitDiffLine("add", null, i + 1, rawLines[i]));
                }
                if (rawLines.Length > MaxUntrackedLines)
                {
                    lines.Add(new GitDiffLine("hunk", null, null, $"... ({rawLines.Length - MaxUntrackedLines} more lines truncated)"));
                }
                files.Add(new GitFileDiff(relPath, "A", count, 0, lines));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Skipped untracked file {Path} during diff", relPath);
            }
        }

        return new GitDiffResult(true, workingDir, branch, isWorktree, files);
    }

    public static List<GitFileDiff> ParseUnifiedDiff(string diffText, Dictionary<string, string>? statusMap = null)
    {
        var files = new List<GitFileDiff>();
        if (string.IsNullOrWhiteSpace(diffText))
            return files;

        var rawLines = diffText.Replace("\r\n", "\n").Split('\n');
        string? currentPath = null;
        string currentStatus = "M";
        int additions = 0;
        int deletions = 0;
        var currentLines = new List<GitDiffLine>();
        int oldLine = 0;
        int newLine = 0;
        bool inHunk = false;

        void FlushCurrent()
        {
            if (currentPath == null) return;
            var status = statusMap != null && statusMap.TryGetValue(currentPath, out var mapped)
                ? mapped
                : currentStatus;
            files.Add(new GitFileDiff(currentPath, status, additions, deletions, currentLines));
            currentPath = null;
            currentStatus = "M";
            additions = 0;
            deletions = 0;
            currentLines = new List<GitDiffLine>();
            inHunk = false;
        }

        foreach (var line in rawLines)
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                FlushCurrent();
                var parts = line.Split(' ');
                if (parts.Length >= 4)
                {
                    var bPart = parts[^1];
                    currentPath = bPart.StartsWith("b/", StringComparison.Ordinal) ? bPart[2..] : bPart;
                }
                continue;
            }

            if (currentPath == null) continue;

            if (line.StartsWith("new file mode ", StringComparison.Ordinal))
            {
                currentStatus = "A";
                continue;
            }
            if (line.StartsWith("deleted file mode ", StringComparison.Ordinal))
            {
                currentStatus = "D";
                continue;
            }
            if (line.StartsWith("Binary files ", StringComparison.Ordinal))
            {
                currentLines.Add(new GitDiffLine("hunk", null, null, line));
                continue;
            }
            if (line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal) || line.StartsWith("index ", StringComparison.Ordinal))
            {
                continue;
            }

            var hunkMatch = HunkHeaderRegex.Match(line);
            if (hunkMatch.Success)
            {
                oldLine = int.Parse(hunkMatch.Groups[1].Value);
                newLine = int.Parse(hunkMatch.Groups[2].Value);
                inHunk = true;
                currentLines.Add(new GitDiffLine("hunk", null, null, line));
                continue;
            }

            if (!inHunk) continue;

            if (line.StartsWith('+'))
            {
                additions++;
                currentLines.Add(new GitDiffLine("add", null, newLine++, line[1..]));
            }
            else if (line.StartsWith('-'))
            {
                deletions++;
                currentLines.Add(new GitDiffLine("del", oldLine++, null, line[1..]));
            }
            else if (line.StartsWith(' '))
            {
                currentLines.Add(new GitDiffLine("context", oldLine++, newLine++, line[1..]));
            }
            else if (line.StartsWith("\\ No newline", StringComparison.Ordinal))
            {
                currentLines.Add(new GitDiffLine("hunk", null, null, line));
            }
        }

        FlushCurrent();
        return files;
    }

    private static async Task<GitOperationResult> RunGitAsync(string workingDir, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return new GitOperationResult(proc.ExitCode == 0, stdout, stderr.Trim());
        }
        catch (Exception ex)
        {
            return new GitOperationResult(false, string.Empty, ex.Message);
        }
    }
}
