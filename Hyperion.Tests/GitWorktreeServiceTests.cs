using System.Diagnostics;
using Hyperion.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hyperion.Tests;

public class GitWorktreeServiceTests
{
    [Fact]
    public void ParseUnifiedDiff_ParsesModifiedAndAddedFilesWithLineNumbers()
    {
        const string diff = """
diff --git a/src/App.cs b/src/App.cs
index 1234567..89abcde 100644
--- a/src/App.cs
+++ b/src/App.cs
@@ -10,4 +10,5 @@ public class App
     public void Run()
     {
-        Console.WriteLine("old");
+        Console.WriteLine("new");
+        Console.WriteLine("extra");
     }
diff --git a/src/NewFile.cs b/src/NewFile.cs
new file mode 100644
index 0000000..1111111
--- /dev/null
+++ b/src/NewFile.cs
@@ -0,0 +1,2 @@
+namespace Demo;
+public class NewFile {}
""";

        var files = GitWorktreeService.ParseUnifiedDiff(diff);

        Assert.Equal(2, files.Count);

        var appFile = files[0];
        Assert.Equal("src/App.cs", appFile.Path);
        Assert.Equal("M", appFile.Status);
        Assert.Equal(2, appFile.Additions);
        Assert.Equal(1, appFile.Deletions);
        Assert.Contains(appFile.Lines, l => l.Type == "del" && l.OldLine == 12 && l.Content.Contains("old"));
        Assert.Contains(appFile.Lines, l => l.Type == "add" && l.NewLine == 12 && l.Content.Contains("new"));
        Assert.Contains(appFile.Lines, l => l.Type == "add" && l.NewLine == 13 && l.Content.Contains("extra"));

        var newFile = files[1];
        Assert.Equal("src/NewFile.cs", newFile.Path);
        Assert.Equal("A", newFile.Status);
        Assert.Equal(2, newFile.Additions);
        Assert.Equal(0, newFile.Deletions);
    }

    [Fact]
    public async Task WorktreeLifecycle_CreateDiffAndRemove_WorksEndToEnd()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"hyperion-wt-test-{Guid.NewGuid():N}");
        var repoDir = Path.Combine(tempRoot, "demo-repo");
        Directory.CreateDirectory(repoDir);

        try
        {
            await RunGit(repoDir, "init");
            await RunGit(repoDir, "config", "user.email", "test@example.com");
            await RunGit(repoDir, "config", "user.name", "Test User");
            await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "line1\nline2\n");
            await RunGit(repoDir, "add", ".");
            await RunGit(repoDir, "commit", "-m", "initial");

            var svc = new GitWorktreeService(NullLogger<GitWorktreeService>.Instance);
            Assert.True(await svc.IsGitRepositoryAsync(repoDir));

            var (ok, info, err) = await svc.CreateWorktreeAsync(repoDir, sessionId: 42);
            Assert.True(ok, err);
            Assert.NotNull(info);
            Assert.True(Directory.Exists(info!.WorktreePath));
            Assert.StartsWith("hyperion/s-42-", info.BranchName);

            // Modify tracked file and add untracked file inside the isolated worktree
            await File.WriteAllTextAsync(Path.Combine(info.WorktreePath, "README.md"), "line1\nline2-edited\n");
            await File.WriteAllTextAsync(Path.Combine(info.WorktreePath, "notes.txt"), "hello world\n");

            var diff = await svc.GetDiffAsync(info.WorktreePath, isWorktree: true);
            Assert.True(diff.IsGitRepo);
            Assert.True(diff.IsWorktree);
            Assert.Equal(info.BranchName, diff.Branch);
            Assert.Contains(diff.Files, f => f.Path == "README.md" && f.Status == "M" && f.Additions == 1 && f.Deletions == 1);
            Assert.Contains(diff.Files, f => f.Path == "notes.txt" && f.Status == "A" && f.Additions >= 1);

            // Main repo remains completely clean
            var mainDiff = await svc.GetDiffAsync(repoDir, isWorktree: false);
            Assert.Empty(mainDiff.Files);

            // Cleanup worktree
            var removeRes = await svc.RemoveWorktreeAsync(repoDir, info.WorktreePath, info.BranchName, deleteBranch: true);
            Assert.True(removeRes.Success, removeRes.Error);
            Assert.False(Directory.Exists(info.WorktreePath));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task RunGit(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {await p.StandardError.ReadToEndAsync()}");
    }
}
