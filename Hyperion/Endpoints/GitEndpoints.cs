using System.Security.Claims;
using Hyperion.Data;
using Hyperion.Services;
using Microsoft.EntityFrameworkCore;

namespace Hyperion.Endpoints;

public static class GitEndpoints
{
    public static void MapGitEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/git").RequireAuthorization();

        // POST /api/git/sessions/{sessionId}/worktree — create an isolated git worktree for a project session
        group.MapPost("/sessions/{sessionId:int}/worktree", async (
            int sessionId,
            AppDbContext db,
            GitWorktreeService gitService,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var dbUser = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (dbUser?.IsAdmin != true)
                return Results.Forbid();

            var session = await db.ChatSessions
                .Include(s => s.Project)
                .FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, ct);
            if (session == null)
                return Results.NotFound(new { error = "Session not found." });
            if (session.Project == null || string.IsNullOrWhiteSpace(session.Project.RootPath))
                return Results.BadRequest(new { error = "Session is not linked to a project." });

            if (!string.IsNullOrWhiteSpace(session.WorktreePath) && Directory.Exists(session.WorktreePath))
            {
                return Results.Ok(new
                {
                    worktreePath = session.WorktreePath,
                    branchName = session.BranchName,
                    alreadyExists = true
                });
            }

            var (success, info, error) = await gitService.CreateWorktreeAsync(session.Project.RootPath, session.Id, ct: ct);
            if (!success || info == null)
                return Results.BadRequest(new { error = string.IsNullOrWhiteSpace(error) ? "Failed to create worktree." : error });

            session.WorktreePath = info.WorktreePath;
            session.BranchName = info.BranchName;
            session.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            return Results.Ok(new
            {
                worktreePath = session.WorktreePath,
                branchName = session.BranchName,
                alreadyExists = false
            });
        }).DisableAntiforgery();

        // DELETE /api/git/sessions/{sessionId}/worktree?deleteBranch=false — remove session's worktree
        group.MapDelete("/sessions/{sessionId:int}/worktree", async (
            int sessionId,
            bool? deleteBranch,
            AppDbContext db,
            GitWorktreeService gitService,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var dbUser = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (dbUser?.IsAdmin != true)
                return Results.Forbid();

            var session = await db.ChatSessions
                .Include(s => s.Project)
                .FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, ct);
            if (session == null)
                return Results.NotFound(new { error = "Session not found." });
            if (string.IsNullOrWhiteSpace(session.WorktreePath))
                return Results.BadRequest(new { error = "Session does not have an active worktree." });

            var repoRoot = session.Project?.RootPath;
            if (!string.IsNullOrWhiteSpace(repoRoot))
            {
                var res = await gitService.RemoveWorktreeAsync(
                    repoRoot,
                    session.WorktreePath,
                    session.BranchName,
                    deleteBranch ?? false,
                    ct);
                if (!res.Success)
                    return Results.BadRequest(new { error = res.Error });
            }

            session.WorktreePath = null;
            session.BranchName = null;
            session.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            return Results.Ok(new { removed = true });
        });

        // POST /api/git/sessions/{sessionId}/worktree/merge — merge worktree branch into project's main repo
        group.MapPost("/sessions/{sessionId:int}/worktree/merge", async (
            int sessionId,
            AppDbContext db,
            GitWorktreeService gitService,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var dbUser = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (dbUser?.IsAdmin != true)
                return Results.Forbid();

            var session = await db.ChatSessions
                .Include(s => s.Project)
                .FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, ct);
            if (session == null)
                return Results.NotFound(new { error = "Session not found." });
            if (session.Project == null || string.IsNullOrWhiteSpace(session.Project.RootPath))
                return Results.BadRequest(new { error = "Session is not linked to a project." });
            if (string.IsNullOrWhiteSpace(session.BranchName))
                return Results.BadRequest(new { error = "Session does not have an active worktree branch." });

            var res = await gitService.MergeWorktreeBranchAsync(session.Project.RootPath, session.BranchName, ct);
            if (!res.Success)
                return Results.BadRequest(new { error = res.Error, output = res.Output });

            return Results.Ok(new { merged = true, output = res.Output });
        }).DisableAntiforgery();

        // GET /api/git/sessions/{sessionId}/diff — get structured git diff for the session's working directory
        group.MapGet("/sessions/{sessionId:int}/diff", async (
            int sessionId,
            AppDbContext db,
            GitWorktreeService gitService,
            ClaimsPrincipal user,
            CancellationToken ct) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var session = await db.ChatSessions
                .AsNoTracking()
                .Include(s => s.Project)
                .FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId, ct);
            if (session == null)
                return Results.NotFound(new { error = "Session not found." });

            var hasWorktree = !string.IsNullOrWhiteSpace(session.WorktreePath) && Directory.Exists(session.WorktreePath);
            var workingDir = hasWorktree ? session.WorktreePath! : session.Project?.RootPath;
            if (string.IsNullOrWhiteSpace(workingDir))
                return Results.BadRequest(new { error = "Session has no project or working directory." });

            var diff = await gitService.GetDiffAsync(workingDir, hasWorktree, ct);
            return Results.Ok(diff);
        });
    }
}
