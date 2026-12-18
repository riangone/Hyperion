using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Hyperion.Data;
using Hyperion.Extensions;
using Hyperion.Models;
using Hyperion.Services;
using Hyperion.Services.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Hyperion.Endpoints;

public static class ChatEndpoints
{
    internal static async Task<ChatSession> GetOrCreateSessionAsync(AppDbContext db, AiService? ai, int? sessionId, int? projectId, int userId, string requestedProvider, string userDefaultProvider, string content)
    {
        ChatSession? session = sessionId.HasValue
            ? await db.ChatSessions.FirstOrDefaultAsync(s => s.Id == sessionId && s.UserId == userId)
            : null;

        if (session == null) {
            session = new ChatSession {
                UserId = userId,
                ProjectId = projectId,
                Title = content.Length > 20 ? content[..20] + "..." : content,
                PreferredProvider = string.IsNullOrEmpty(requestedProvider)
                    ? (string.IsNullOrEmpty(userDefaultProvider) ? (ai?.DefaultProvider ?? "gemini") : userDefaultProvider)
                    : requestedProvider
            };
            db.ChatSessions.Add(session);
            await db.SaveChangesAsync();
        }
        return session;
    }

    internal static string ResolveProvider(ChatSession session, string requestedProvider, string userDefaultProvider, string aiDefaultProvider)
    {
        if (!string.IsNullOrEmpty(requestedProvider)) return requestedProvider;
        return session.PreferredProvider
            ?? (string.IsNullOrEmpty(userDefaultProvider) ? aiDefaultProvider : userDefaultProvider);
    }

    public static void MapChatEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").RequireAuthorization();

        // Chat Sessions
        group.MapPost("/chat/new", () => {
            return Results.Content($@"<div id='chat-box' data-session-id='' class='flex-1 overflow-y-auto p-4 md:p-6 space-y-8'>
                <div class='flex flex-col items-center justify-center h-full text-base-content/30 space-y-4'>
                    <div class='w-16 h-16 border-4 border-dashed border-current rounded-full opacity-20'></div>
                    <p class='text-xl font-medium text-center'>Ready for your questions.</p>
                </div>
            </div>", "text/html");
        }).DisableAntiforgery();

        group.MapGet("/chat/list", async (int? projectId, [FromQuery] int? page, [FromQuery] int? pageSize, AppDbContext db, ClaimsPrincipal user) => {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var p = page ?? 1;
            var ps = pageSize ?? 20;

            var query = db.ChatSessions.AsNoTracking().Where(s => s.UserId == userId);
            if (projectId.HasValue)
                query = query.Where(s => s.ProjectId == projectId);
            else
                query = query.Where(s => s.ProjectId == null);

            var sessions = await query.OrderByDescending(s => s.UpdatedAt)
                                     .Skip((p - 1) * ps)
                                     .Take(ps + 1)
                                     .ToListAsync();

            var hasMore = sessions.Count > ps;
            var sessionsToReturn = sessions.Take(ps).ToList();

            var html = string.Concat(sessionsToReturn.Select((s, index) => {
                var isLast = index == sessionsToReturn.Count - 1 && hasMore;
                var scrollAttr = isLast ? $@" hx-get='/api/chat/list?{(projectId.HasValue ? $"projectId={projectId}&" : "")}page={p + 1}&pageSize={ps}' hx-trigger='revealed' hx-swap='afterend'" : "";

                return $@"
                <div class='flex items-center group w-full mb-1 border-b border-base-200 pb-1' {scrollAttr}>
                    <button onclick='loadChatSession({s.Id})' class='btn btn-ghost btn-sm flex-1 justify-start overflow-hidden text-ellipsis whitespace-nowrap font-normal'>
                        <div class='flex flex-col items-start overflow-hidden'>
                            <span class='w-full text-ellipsis overflow-hidden text-left'>{s.Title}</span>
                            <span class='text-[10px] opacity-40 uppercase'>{s.UpdatedAt.GetRelativeTime()}</span>
                        </div>
                    </button>
                    <div class='flex flex-none gap-0.5 ml-1'>
                        <button onclick='editTitle({s.Id}, ""{s.Title.Replace("\"", "&quot;")}"")' class='btn btn-ghost btn-xs px-1 text-primary' title='Rename'>
                            <svg xmlns=""http://www.w3.org/2000/svg"" fill=""none"" viewBox=""0 0 24 24"" stroke-width=""1.5"" stroke=""currentColor"" class=""w-4 h-4""><path stroke-linecap=""round"" stroke-linejoin=""round"" d=""m16.862 4.487 1.687-1.688a1.875 1.875 0 1 1 2.652 2.652L10.582 16.07a4.5 4.5 0 0 1-1.897 1.13L6 18l.8-2.685a4.5 4.5 0 0 1 1.13-1.897l8.932-8.931Zm0 0L19.5 7.125M18 14v4.75A2.25 2.25 0 0 1 15.75 21H5.25A2.25 2.25 0 0 1 3 18.75V8.25A2.25 2.25 0 0 1 5.25 6H10"" /></svg>
                        </button>
                        <button onclick='deleteChat({s.Id})' class='btn btn-ghost btn-xs px-1 text-error' title='Delete'>
                            <svg xmlns=""http://www.w3.org/2000/svg"" fill=""none"" viewBox=""0 0 24 24"" stroke-width=""1.5"" stroke=""currentColor"" class=""w-4 h-4""><path stroke-linecap=""round"" stroke-linejoin=""round"" d=""m14.74 9-.346 9m-4.788 0L9.26 9m9.968-3.21c.342.052.682.107 1.022.166m-1.022-.165L18.16 19.673a2.25 2.25 0 0 1-2.244 2.077H8.084a2.25 2.25 0 0 1-2.244-2.077L4.772 5.79m14.456 0a48.108 48.172 0 0 0-3.478-.397m-12 .562c.34-.059.68-.114 1.022-.165m0 0a48.11 48.11 0 0 1 3.478-.397m7.5 0v-.916c0-1.18-.91-2.164-2.09-2.201a51.964 51.964 0 0 0-3.32 0c-1.18.037-2.09 1.022-2.09 2.201v.916m7.5 0a48.667 48.667 0 0 0-7.5 0"" /></svg>
                        </button>
                    </div>
                </div>";
            }));

            return Results.Content(html, "text/html");
        });

        group.MapGet("/chat/search", async ([FromQuery] string? q, [FromQuery] int? limit, [FromQuery] int? excludeSessionId, MemorySearchService searchService, ClaimsPrincipal user) => {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            if (string.IsNullOrWhiteSpace(q)) return Results.Ok(Array.Empty<object>());
            var hits = await searchService.SearchChatHistoryAsync(q, userId, excludeSessionId, Math.Clamp(limit ?? 10, 1, 50));
            return Results.Ok(hits.Select(h => new {
                sessionId = h.SessionId,
                sessionTitle = h.SessionTitle,
                messageId = h.MessageId,
                isAi = h.IsAi,
                snippet = h.Snippet,
                timestamp = h.Timestamp,
                score = h.Score
            }));
        });

        group.MapGet("/chat/sessions", async (int? limit, string? q, AppDbContext db, ClaimsPrincipal user) => {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var take = Math.Clamp(limit ?? 30, 1, 200);
            var query = db.ChatSessions
                .AsNoTracking()
                .Where(s => s.UserId == userId);

            if (!string.IsNullOrWhiteSpace(q))
            {
                var search = q.Trim().ToLower();
                query = query.Where(s => s.Title.ToLower().Contains(search));
            }

            var sessions = await query
                .OrderByDescending(s => s.UpdatedAt)
                .Take(take)
                .Select(s => new { s.Id, s.Title, provider = s.PreferredProvider, updatedAt = s.UpdatedAt })
                .ToListAsync();
            return Results.Ok(sessions);
        });

        group.MapDelete("/chat/{id}", async (int id, AppDbContext db, GitWorktreeService gitService, ClaimsPrincipal user) => {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var session = await db.ChatSessions.Include(s => s.Project).FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);
            if (session != null) {
                if (!string.IsNullOrWhiteSpace(session.WorktreePath) && !string.IsNullOrWhiteSpace(session.Project?.RootPath)) {
                    try {
                        await gitService.RemoveWorktreeAsync(session.Project.RootPath, session.WorktreePath, session.BranchName, deleteBranch: false);
                    } catch { /* best-effort cleanup */ }
                }
                db.ChatSessions.Remove(session);
                await db.SaveChangesAsync();
            }
            return Results.Ok();
        });

        group.MapGet("/chat/load/{id}", async (int id, AppDbContext db, ClaimsPrincipal user) => {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var session = await db.ChatSessions.AsNoTracking()
                .Include(s => s.Project)
                .FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);
            if (session == null) return Results.NotFound();

            const int pageSize = 20;
            var messages = await db.Messages.AsNoTracking()
                .Where(m => m.ChatSessionId == id)
                .Include(m => m.AgentSteps)
                .Include(m => m.Attachments)
                .OrderByDescending(m => m.Timestamp)
                .Take(pageSize)
                .ToListAsync();

            messages = messages.OrderBy(m => m.Timestamp).ToList();
            var lastAgentName = messages.LastOrDefault(m => m.IsAi && !string.IsNullOrEmpty(m.AgentName))?.AgentName ?? "";

            var messagesHtml = string.Concat(messages.Select((m, idx) => {
                List<AgentStep>? steps = null;
                if (m.IsAi) {
                    steps = m.AgentSteps.Any() ? m.AgentSteps : null;
                    if (steps == null && idx > 0)
                        steps = messages[idx - 1].AgentSteps.Any() ? messages[idx - 1].AgentSteps : null;
                }
                return HtmlUtils.RenderMessage(m, steps);
            }));

            var loadMoreBtn = "";
            if (messages.Count == pageSize) {
                var oldestId = messages.First().Id;
                var hasMore = await db.Messages.AnyAsync(m => m.ChatSessionId == id && m.Id < oldestId);
                if (hasMore) {
                    loadMoreBtn = HtmlUtils.RenderLoadMoreButton(id, oldestId);
                }
            }

            var projectIdAttr = session.ProjectId?.ToString() ?? "";
            var projectNameAttr = System.Net.WebUtility.HtmlEncode(session.Project?.Name ?? "");
            var projectPathAttr = System.Net.WebUtility.HtmlEncode(session.Project?.RootPath ?? "");
            var worktreePathAttr = System.Net.WebUtility.HtmlEncode(session.WorktreePath ?? "");
            var worktreeBranchAttr = System.Net.WebUtility.HtmlEncode(session.BranchName ?? "");
            var agentNameAttr = System.Net.WebUtility.HtmlEncode(lastAgentName);

            return Results.Content($@"<div id='chat-box' data-session-id='{id}' data-provider='{session.PreferredProvider}' data-title='{System.Net.WebUtility.HtmlEncode(session.Title)}' data-project-id='{projectIdAttr}' data-project-name='{projectNameAttr}' data-project-path='{projectPathAttr}' data-worktree-path='{worktreePathAttr}' data-worktree-branch='{worktreeBranchAttr}' data-agent-name='{agentNameAttr}' class='flex-1 overflow-y-auto p-4 md:p-6 space-y-8 custom-scrollbar'>
                {loadMoreBtn}
                <div id='message-list' class='space-y-8'>
                    {messagesHtml}
                </div>
                <script>renderMarkdown(); syncActiveSessionFromDom(); scrollToBottom();</script>
            </div>", "text/html");
        });

        group.MapGet("/chat/{id}/older-messages", async (int id, int beforeId, AppDbContext db, ClaimsPrincipal user) => {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var session = await db.ChatSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);
            if (session == null) return Results.NotFound();

            const int pageSize = 20;
            var messages = await db.Messages.AsNoTracking()
                .Where(m => m.ChatSessionId == id && m.Id < beforeId)
                .Include(m => m.AgentSteps)
                .Include(m => m.Attachments)
                .OrderByDescending(m => m.Timestamp)
                .Take(pageSize)
                .ToListAsync();

            messages = messages.OrderBy(m => m.Timestamp).ToList();

            var messagesHtml = string.Concat(messages.Select((m, idx) => {
                List<AgentStep>? steps = null;
                if (m.IsAi) {
                    steps = m.AgentSteps.Any() ? m.AgentSteps : null;
                    if (steps == null && idx > 0)
                        steps = messages[idx - 1].AgentSteps.Any() ? messages[idx - 1].AgentSteps : null;
                }
                return HtmlUtils.RenderMessage(m, steps);
            }));

            var loadMoreBtn = "";
            if (messages.Count == pageSize) {
                var oldestId = messages.First().Id;
                var hasMore = await db.Messages.AnyAsync(m => m.ChatSessionId == id && m.Id < oldestId);
                if (hasMore) {
                    loadMoreBtn = HtmlUtils.RenderLoadMoreButton(id, oldestId);
                }
            }

            return Results.Content($@"
                {loadMoreBtn}
                <div hx-swap-oob='afterbegin:#message-list'>
                    {messagesHtml}
                </div>
                <script>renderMarkdown();</script>
            ", "text/html");
        });

        group.MapPost("/chat/rename", async (HttpContext context, AppDbContext db, ClaimsPrincipal user) => {
            var form = await context.Request.ReadFormAsync();
            var id = int.Parse(form["id"]!);
            var title = form["title"].ToString();
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

            var session = await db.ChatSessions.FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);
            if (session != null) {
                session.Title = title;
                await db.SaveChangesAsync();
                context.Response.Headers.Append("HX-Trigger", "loadChatList");
            }
            return Results.Ok();
        }).DisableAntiforgery();

        // Provider circuit-breaker state (passive from real traffic + PATH/HTTP probes). Admin only.
        group.MapGet("/providers/health", (ProviderHealthService health, IConfiguration config) => {
            var known = new[] { config["AiSettings:DefaultProvider"] ?? "opencode", config["AiSettings:FallbackProvider"] ?? "" }
                .Where(p => p.Length > 0);
            foreach (var p in known) health.Snapshot(p); // make sure configured providers are listed even before first use
            return Results.Ok(health.SnapshotAll().Select(s => new {
                provider = s.Provider, state = s.State.ToString(), available = health.IsAvailable(s.Provider),
                consecutiveFailures = s.ConsecutiveFailures, lastSuccessUtc = s.LastSuccessUtc, lastFailureUtc = s.LastFailureUtc,
                lastError = s.LastError, cooldownUntilUtc = s.CooldownUntilUtc, probeOk = s.ProbeOk, probeDetail = s.ProbeDetail,
                avgLatencyMs = s.AvgLatencyMs is { } l ? Math.Round(l) : (double?)null
            }));
        }).RequireAuthorization("AdminOnly");

        // Unified models endpoint with capabilities metadata
        group.MapGet("/models", async (
            string? provider,
            bool? refresh,
            IServiceProvider sp,
            IConfiguration config,
            AntigravityModelRegistry reg,
            CliQuotaService quotaService) =>
        {
            var p = provider?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(p))
            {
                return Results.Ok(new { message = "Specify ?provider={name} (e.g. deepseek, opencode, antigravity, claude, codex, copilot, dsh, lmstudio, llamacpp)" });
            }

            var openAiProviders = sp.GetService<OpenAiCompatibleProviderRegistry>();
            if (openAiProviders != null && openAiProviders.TryGet(p, out var compatProvider) && compatProvider != null)
            {
                try
                {
                    if (refresh == true) compatProvider.InvalidateModelsCache();
                    return Results.Ok(await compatProvider.GetModelsWithDetailsAsync());
                }
                catch
                {
                    return Results.Ok(Array.Empty<object>());
                }
            }

            if (p is "antigravity" or "gemini")
            {
                try
                {
                    if (refresh == true) await reg.GetModelsAsync(forceRefresh: true);
                    var status = await reg.GetStatusAsync();
                    var defaultId = await reg.GetCliDefaultModelIdAsync();
                    return Results.Ok(status.Where(m => m.Reason != "rejected by CLI").Select(m => new {
                        value = m.Id,
                        label = m.Label,
                        available = m.Available,
                        exhaustedUntil = m.ExhaustedUntil,
                        isDefault = m.Id == defaultId,
                        capabilities = ProviderRegistry.GetCapabilities("antigravity", m.Id)
                    }));
                }
                catch
                {
                    return Results.Ok(Array.Empty<object>());
                }
            }

            if (p is "dsh" or "deepseek-dsh")
            {
                var defaultModel = config["AiSettings:DshDefaultModel"] ?? config["DeepSeek:DefaultModel"] ?? "deepseek-flash";
                return Results.Ok(ProviderRegistry.GetDshKnownModels().Select(m => new {
                    value = m.Value,
                    label = m.Label,
                    available = true,
                    isDefault = m.Value.Equals(defaultModel, StringComparison.OrdinalIgnoreCase),
                    variants = m.Variants,
                    capabilities = new { streaming = true, thinking = m.Thinking }
                }));
            }

            if (p == "opencode")
            {
                try
                {
                    if (refresh == true) await quotaService.GetAllAsync(forceRefresh: true);
                    var quota = await quotaService.GetAsync("OpenCode");
                    bool isAvailable = quota == null || quota.Status != "exhausted";
                    var defaultModel = config["AiSettings:OpenCodeDefaultModel"] ?? "opencode/deepseek-v4.1-flash-free";
                    return Results.Ok(ProviderRegistry.GetOpenCodeKnownModels().Select(m => new {
                        value = m.Value,
                        label = m.Label,
                        available = isAvailable,
                        isDefault = m.Value.Equals(defaultModel, StringComparison.OrdinalIgnoreCase),
                        variants = m.Variants,
                        capabilities = new { streaming = true, thinking = m.Thinking }
                    }));
                }
                catch
                {
                    return Results.Ok(Array.Empty<object>());
                }
            }

            if (p is "claude" or "claudecode")
            {
                try
                {
                    if (refresh == true) await quotaService.GetAllAsync(forceRefresh: true);
                    var quota = await quotaService.GetAsync("Claude");
                    bool isAvailable = quota == null || quota.Status != "exhausted";
                    var defaultModel = config["AiSettings:ClaudeDefaultModel"] ?? "sonnet";
                    return Results.Ok(ProviderRegistry.GetClaudeKnownModels().Select(m => new {
                        value = m.Value,
                        label = m.Label,
                        available = isAvailable,
                        isDefault = m.Value.Equals(defaultModel, StringComparison.OrdinalIgnoreCase),
                        variants = m.Variants,
                        capabilities = new { streaming = true, thinking = m.Thinking }
                    }));
                }
                catch
                {
                    return Results.Ok(Array.Empty<object>());
                }
            }

            if (p == "codex")
            {
                var models = new[]
                {
                    new { value = "o4-mini", label = "o4-mini", available = true, isDefault = true, capabilities = ProviderRegistry.GetCapabilities("codex", "o4-mini") },
                    new { value = "o3", label = "o3", available = true, isDefault = false, capabilities = ProviderRegistry.GetCapabilities("codex", "o3") }
                };
                return Results.Ok(models);
            }

            if (p == "copilot")
            {
                return Results.Ok(Array.Empty<object>());
            }

            return Results.Ok(Array.Empty<object>());
        });

        group.MapPost("/user/settings/provider", async (HttpContext context, AppDbContext db, ClaimsPrincipal user) => {
            var form = await context.Request.ReadFormAsync();
            var provider = form["provider"].ToString();
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var u = await db.Users.FindAsync(userId);
            if (u != null) {
                u.DefaultProvider = provider;
                await db.SaveChangesAsync();

                // Refresh cookie so DefaultProvider claim stays current in subsequent requests
                var claims = new List<Claim> {
                    new(ClaimTypes.Name, u.Username),
                    new(ClaimTypes.NameIdentifier, u.Id.ToString()),
                    new("IsAdmin", u.IsAdmin.ToString().ToLower()),
                    new("DefaultProvider", provider)
                };
                await context.SignInAsync(
                    CookieAuthenticationDefaults.AuthenticationScheme,
                    new ClaimsPrincipal(
                        new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
            }
            return Results.Ok();
        }).DisableAntiforgery();

        group.MapPost("/chat/settings/provider", async (HttpContext context, AppDbContext db, ClaimsPrincipal user) => {
            var form = await context.Request.ReadFormAsync();
            var id = int.Parse(form["id"]!);
            var provider = form["provider"].ToString();
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var session = await db.ChatSessions.FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);
            if (session != null) {
                session.PreferredProvider = provider;
                await db.SaveChangesAsync();
            }
            return Results.Ok();
        }).DisableAntiforgery();

        // Reattach to a stream whose connection dropped (mobile background, network switch, proxy cut).
        // Replay-only: never starts a generation. 404 = nothing in flight (finished >2 min ago or the service restarted),
        // in which case the client reloads the session from the DB.
        group.MapGet("/chat/stream/resume", async (string? rid, HttpContext context, InFlightChatRegistry inFlight, ClaimsPrincipal user) => {
            if (string.IsNullOrWhiteSpace(rid) || rid.Length > 100) return Results.BadRequest();
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var key = InFlightChatRegistry.BuildKey(userId, rid, null, "", null);
            if (!inFlight.TryGet(key, out var entry) || entry == null) return Results.NotFound();
            context.Response.Headers.Append("Content-Type", "text/event-stream");
            context.Response.Headers.Append("Cache-Control", "no-cache");
            context.Response.Headers.Append("X-Accel-Buffering", "no");
            await ReplayInFlightAsync(context, entry);
            return Results.Empty;
        });

        group.MapPost("/chat/stream", async (HttpContext context, AppDbContext db, AiService ai,
            MemoryConsolidationService consolidation, AttachmentService attachmentSvc, InFlightChatRegistry inFlight,
            ShutdownCoordinator shutdown, ClaimsPrincipal user) => {
            var form = await context.Request.ReadFormAsync();
            var content = form["content"].ToString();
            if (string.IsNullOrWhiteSpace(content))
                content = "";
            var provider = form["provider"].ToString();
            var model = form["model"].ToString();
            var variant = form["variant"].ToString();
            var thinkingStr = form["thinking"].ToString();
            bool thinking = thinkingStr == "true" || thinkingStr == "1";
            var sessionIdStr = form["sessionId"].ToString();
            var agentIdStr = form["agentId"].ToString();
            int? agentId = int.TryParse(agentIdStr, out var aid) ? aid : null;
            int? projectId = int.TryParse(form["projectId"].ToString(), out var postedProjectId) ? postedProjectId : null;
            int? sessionId = int.TryParse(sessionIdStr, out var id) ? id : null;
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var userDefaultProvider = user.FindFirstValue("DefaultProvider") ?? "";
            var attachmentIds = form["attachmentIds"].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s.Trim(), out var n) ? n : 0)
                .Where(n => n > 0).ToList();
            var attachmentContext = attachmentIds.Count > 0
                ? await attachmentSvc.BuildPromptContextAsync(attachmentIds, userId) : "";
            var enrichedContent = string.IsNullOrEmpty(attachmentContext) ? content : content + "\n" + attachmentContext;

            context.Response.Headers.Append("Content-Type", "text/event-stream");
            context.Response.Headers.Append("Cache-Control", "no-cache");
            context.Response.Headers.Append("X-Accel-Buffering", "no");

            // 同じ POST の自動再送（ブラウザ/ネットワーク層）は新しい生成を起動せず、進行中の生成を再生する
            var clientRequestId = form["clientRequestId"].ToString();
            var inFlightKey = InFlightChatRegistry.BuildKey(userId, clientRequestId, sessionIdStr, content, form["attachmentIds"].ToString());
            if (!inFlight.TryBegin(inFlightKey, out var inFlightEntry)) {
                await ReplayInFlightAsync(context, inFlightEntry);
                return;
            }

            // クライアントが切断しても生成は最後まで続けて応答を保存する（切断で応答が消え、再送で二重実行になるのを防ぐ）
            var writeLock = new SemaphoreSlim(1, 1);
            var clientGone = false;
            async Task SendFrame(string frame, bool record = true) {
                if (record) inFlightEntry.Append(frame);
                if (clientGone) return;
                await writeLock.WaitAsync();
                try {
                    await context.Response.WriteAsync(frame);
                    await context.Response.Body.FlushAsync();
                } catch (Exception) {
                    clientGone = true;
                } finally { writeLock.Release(); }
            }

            ChatSession session;
            Message uMsg;
            try {
                session = await GetOrCreateSessionAsync(db, ai, sessionId, projectId, userId, provider, userDefaultProvider, content);
                provider = ResolveProvider(session, provider, userDefaultProvider, ai.DefaultProvider);
                uMsg = new Message { ChatSessionId = session.Id, Content = content, IsAi = false };
                db.Messages.Add(uMsg);
                await db.SaveChangesAsync();
                if (attachmentIds.Count > 0) await attachmentSvc.LinkToMessageAsync(attachmentIds, uMsg.Id, userId);
                inFlightEntry.SessionId = session.Id;
                context.Response.Headers.Append("X-Session-Id", session.Id.ToString());
            } catch (Exception) {
                inFlight.Abandon(inFlightKey, inFlightEntry);
                await SendFrame($"data: [ERROR:セットアップエラー。もう一度お試しください。]\n\n", record: false);
                return;
            }

            try {
                using var replyGuard = shutdown.BeginReply(userId, session.Id, "stream");
                var streamSw = Stopwatch.StartNew();
                var fullResponse = new StringBuilder();
                string? streamError = null;
                using var keepAliveCts = new CancellationTokenSource();
                var keepAliveTask = Task.Run(async () => {
                    while (!keepAliveCts.IsCancellationRequested) {
                        await Task.Delay(15000, keepAliveCts.Token).ContinueWith(_ => { });
                        if (!keepAliveCts.IsCancellationRequested) await SendFrame(": ping\n\n", record: false);
                    }
                });

                try {
                    await foreach (var chunk in ai.GetResponseStreamAsync(enrichedContent, userId, session.Id, provider, agentId, string.IsNullOrEmpty(model) ? null : model, string.IsNullOrEmpty(variant) ? null : variant, thinking))
                    {
                        fullResponse.Append(chunk);
                        var data = chunk.Replace("\n", "\\n").Replace("\r", "\\r");
                        await SendFrame($"data: {data}\n\n");
                    }
                } catch (Exception ex) {
                    streamError = ex is TimeoutException ? "AI タイムアウト。もう一度お試しください。" : "AI 処理エラー。もう一度お試しください。";
                    await SendFrame($"data: [ERROR:{streamError}]\n\n");
                } finally {
                    keepAliveCts.Cancel();
                    await keepAliveTask;
                    streamSw.Stop();
                }

                string agentName = provider;
                // Stopped by a service restart: keep the partial text and mark it, instead of saving it as a normal reply.
                var interrupted = shutdown.IsShuttingDown;
                if (interrupted) streamError = null;
                var responseText = streamError != null
                    ? $"[Error: {streamError}]"
                    : AiResponseProcessor.RemoveDoubledResponse(fullResponse.ToString());
                if (interrupted) {
                    responseText = shutdown.AnnotateIfInterrupted(responseText);
                    await SendFrame($"data: \\n\\n{ShutdownCoordinator.InterruptedNotice}\n\n");
                }
                var aMsg = new Message { ChatSessionId = session.Id, Content = responseText, IsAi = true, AgentName = agentName };
                db.Messages.Add(aMsg);

                session.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();

                if (interrupted) {
                    await SendFrame("data: [DONE:0:0:0]\n\n");
                    await TrySendInterruptedPushAsync(context.RequestServices.GetService<WebPushService>(), userId, session.Id, responseText);
                } else if (streamError == null) {
                    var streamSteps = db.ChangeTracker.Entries<AgentStep>()
                        .Select(e => e.Entity).Where(s => s.MessageId == uMsg.Id).ToList();
                    var spt = streamSteps.Sum(s => s.PromptTokens);
                    var sct = streamSteps.Sum(s => s.CompletionTokens);
                    var stt = streamSteps.Sum(s => s.TotalTokens);
                    if (stt == 0) stt = spt + sct;
                    await SendFrame($"data: [DONE:{spt}:{sct}:{stt}]\n\n");

                    var sp = context.RequestServices;
                    var bgTracker = sp.GetService<IBackgroundTaskTracker>();

                    if (streamSw.Elapsed.TotalSeconds >= 15 || clientGone)
                    {
                        var webPush = sp.GetService<WebPushService>();
                        if (webPush != null)
                        {
                            var preview = BuildPushPreview(responseText);
                            var targetUrl = $"/?session={session.Id}";
                            if (bgTracker != null)
                                bgTracker.FireAndForget(() => webPush.SendNotificationAsync(userId, "AI 回复已完成", preview, targetUrl), $"WebPush reply notice for session {session.Id}");
                            else
                                _ = Task.Run(() => webPush.SendNotificationAsync(userId, "AI 回复已完成", preview, targetUrl));
                        }
                    }

                    if (session.Title.StartsWith("New Chat")) {
                        var capturedSessionId = session.Id;
                        var capturedContent = content;
                        var capturedResponse = responseText;
                        var capturedProvider = provider;
                        if (bgTracker != null)
                        {
                            bgTracker.FireAndForget(async () => {
                                using var scope = sp.CreateScope();
                                var titleAi = scope.ServiceProvider.GetRequiredService<AiService>();
                                var titleDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                                var s = await titleDb.ChatSessions.FindAsync(capturedSessionId);
                                if (s != null && s.Title.StartsWith("New Chat")) {
                                    s.Title = await titleAi.GenerateTitleAsync(capturedContent, capturedResponse, capturedProvider);
                                    await titleDb.SaveChangesAsync();
                                }
                            }, $"Generate title for session {capturedSessionId}");
                        }
                    }
                    if (bgTracker != null)
                        bgTracker.FireAndForget(() => consolidation.TryConsolidateAsync(content, responseText, userId), $"Consolidate memory for user {userId}");
                    else
                        _ = Task.Run(() => consolidation.TryConsolidateAsync(content, responseText, userId));
                }
            } finally {
                if (attachmentIds.Count > 0) await attachmentSvc.BurnFilesAsync(attachmentIds, userId);
                inFlight.Complete(inFlightKey, inFlightEntry, retain: !string.IsNullOrWhiteSpace(clientRequestId));
            }
        }).DisableAntiforgery();

        group.MapPost("/chat/background", async (
            HttpContext context,
            AppDbContext db,
            AiService ai,
            AttachmentService attachmentSvc,
            BackgroundChatJobRegistry jobs,
            IServiceScopeFactory scopeFactory,
            IBackgroundTaskTracker bgTracker,
            ShutdownCoordinator shutdown,
            ILoggerFactory loggerFactory,
            ClaimsPrincipal user) =>
        {
            var form = await context.Request.ReadFormAsync();
            var content = form["content"].ToString();
            if (string.IsNullOrWhiteSpace(content))
                content = "";

            var provider = form["provider"].ToString();
            var model = form["model"].ToString();
            var variant = form["variant"].ToString();
            var thinkingStr = form["thinking"].ToString();
            bool thinking = thinkingStr == "true" || thinkingStr == "1";
            var sessionIdStr = form["sessionId"].ToString();
            var agentIdStr = form["agentId"].ToString();
            int? agentId = int.TryParse(agentIdStr, out var aid) ? aid : null;
            int? projectId = int.TryParse(form["projectId"].ToString(), out var postedProjectId) ? postedProjectId : null;
            int? sessionId = int.TryParse(sessionIdStr, out var id) ? id : null;
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var userDefaultProvider = user.FindFirstValue("DefaultProvider") ?? "";
            var clientRequestId = form["clientRequestId"].ToString();

            var attachmentIds = form["attachmentIds"].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s.Trim(), out var n) ? n : 0)
                .Where(n => n > 0).ToList();

            if (string.IsNullOrWhiteSpace(content) && attachmentIds.Count == 0)
                return Results.BadRequest(new { error = "Message content is required." });

            if (jobs.TryGetByClientRequest(userId, clientRequestId, out var dupJob) && dupJob != null)
            {
                return Results.Json(new
                {
                    jobId = dupJob.JobId,
                    sessionId = dupJob.SessionId,
                    userMessageId = dupJob.UserMessageId,
                    status = dupJob.Status,
                    agentName = dupJob.AgentName,
                    provider = dupJob.Provider,
                    startedAtUtc = dupJob.StartedAtUtc
                }, statusCode: StatusCodes.Status202Accepted);
            }

            var attachmentContext = attachmentIds.Count > 0
                ? await attachmentSvc.BuildPromptContextAsync(attachmentIds, userId)
                : "";
            var enrichedContent = string.IsNullOrEmpty(attachmentContext) ? content : content + "\n" + attachmentContext;

            var titleSeed = string.IsNullOrWhiteSpace(content) ? "[attachment]" : content;
            var session = await GetOrCreateSessionAsync(db, ai, sessionId, projectId, userId, provider, userDefaultProvider, titleSeed);
            provider = ResolveProvider(session, provider, userDefaultProvider, ai.DefaultProvider);

            string agentName = provider;

            var uMsg = new Message { ChatSessionId = session.Id, Content = content, IsAi = false };
            db.Messages.Add(uMsg);
            await db.SaveChangesAsync();

            if (attachmentIds.Count > 0)
                await attachmentSvc.LinkToMessageAsync(attachmentIds, uMsg.Id, userId);

            if (!jobs.TryRegister(userId, clientRequestId, session.Id, uMsg.Id, provider, agentName, out var job))
            {
                // Concurrent duplicate arrived before registration completed; remove duplicate message row.
                db.Messages.Remove(uMsg);
                await db.SaveChangesAsync();
                return Results.Json(new
                {
                    jobId = job.JobId,
                    sessionId = job.SessionId,
                    userMessageId = job.UserMessageId,
                    status = job.Status,
                    agentName = job.AgentName,
                    provider = job.Provider,
                    startedAtUtc = job.StartedAtUtc
                }, statusCode: StatusCodes.Status202Accepted);
            }

            var capturedJobId = job.JobId;
            var capturedSessionId = session.Id;
            var capturedUserMsgId = uMsg.Id;
            var capturedContent = content;
            var capturedEnrichedContent = enrichedContent;
            var capturedProvider = provider;
            var capturedAgentName = agentName;
            var capturedAgentId = agentId;
            var capturedModel = string.IsNullOrEmpty(model) ? null : model;
            var capturedVariant = string.IsNullOrEmpty(variant) ? null : variant;
            var capturedThinking = thinking;
            var capturedAttachmentIds = attachmentIds.ToList();
            var bgLogger = loggerFactory.CreateLogger("Hyperion.BackgroundChat");

            // Registered before the task starts so a restart requested right now still waits for this reply.
            var bgReplyGuard = shutdown.BeginReply(userId, capturedSessionId, "background");
            bgTracker.FireAndForget(async () =>
            {
                using var replyGuard = bgReplyGuard;
                using var scope = scopeFactory.CreateScope();
                var bgDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var bgAi = scope.ServiceProvider.GetRequiredService<AiService>();
                var bgAttachmentSvc = scope.ServiceProvider.GetRequiredService<AttachmentService>();
                var bgConsolidation = scope.ServiceProvider.GetRequiredService<MemoryConsolidationService>();
                var bgWebPush = scope.ServiceProvider.GetService<WebPushService>();

                try
                {
                    var fullResponse = new StringBuilder();
                    string? streamError = null;

                    try
                    {
                        await foreach (var chunk in bgAi.GetResponseStreamAsync(
                            capturedEnrichedContent,
                            userId,
                            capturedSessionId,
                            capturedProvider,
                            capturedAgentId,
                            capturedModel,
                            capturedVariant,
                            capturedThinking))
                        {
                            fullResponse.Append(chunk);
                        }
                    }
                    catch (Exception ex)
                    {
                        bgLogger.LogError(ex, "Background chat generation failed for job {JobId}, session {SessionId}", capturedJobId, capturedSessionId);
                        streamError = ex is TimeoutException
                            ? "AI タイムアウト。もう一度お試しください。"
                            : "AI 処理エラー。もう一度お試しください。";
                    }

                    var bgSession = await bgDb.ChatSessions.FindAsync(capturedSessionId);

                    if (shutdown.IsShuttingDown)
                    {
                        var partial = shutdown.AnnotateIfInterrupted(AiResponseProcessor.RemoveDoubledResponse(fullResponse.ToString()));
                        var aMsg = new Message { ChatSessionId = capturedSessionId, Content = partial, IsAi = true, AgentName = capturedAgentName };
                        bgDb.Messages.Add(aMsg);
                        if (bgSession != null) bgSession.UpdatedAt = DateTime.UtcNow;
                        await bgDb.SaveChangesAsync();
                        jobs.MarkFailed(capturedJobId, aMsg.Id, ShutdownCoordinator.InterruptedNotice);
                        await TrySendInterruptedPushAsync(bgWebPush, userId, capturedSessionId, partial);
                    }
                    else if (streamError == null)
                    {
                        var responseText = AiResponseProcessor.RemoveDoubledResponse(fullResponse.ToString());
                        var aMsg = new Message
                        {
                            ChatSessionId = capturedSessionId,
                            Content = responseText,
                            IsAi = true,
                            AgentName = capturedAgentName
                        };
                        bgDb.Messages.Add(aMsg);
                        if (bgSession != null) bgSession.UpdatedAt = DateTime.UtcNow;
                        await bgDb.SaveChangesAsync();

                        var steps = bgDb.ChangeTracker.Entries<AgentStep>()
                            .Select(e => e.Entity)
                            .Where(s => s.MessageId == capturedUserMsgId)
                            .ToList();
                        var pt = steps.Sum(s => s.PromptTokens);
                        var ct = steps.Sum(s => s.CompletionTokens);
                        var tt = steps.Sum(s => s.TotalTokens);
                        if (tt == 0) tt = pt + ct;

                        jobs.MarkCompleted(capturedJobId, aMsg.Id, responseText, pt, ct, tt);

                        if (bgWebPush != null)
                        {
                            try
                            {
                                var preview = BuildPushPreview(responseText);
                                await bgWebPush.SendNotificationAsync(userId, "AI 回复已完成", preview, $"/?session={capturedSessionId}");
                            }
                            catch (Exception ex)
                            {
                                bgLogger.LogWarning(ex, "WebPush notification failed for completed background job {JobId}", capturedJobId);
                            }
                        }

                        if (bgSession != null && bgSession.Title.StartsWith("New Chat"))
                        {
                            try
                            {
                                bgSession.Title = await bgAi.GenerateTitleAsync(capturedContent, responseText, capturedProvider);
                                await bgDb.SaveChangesAsync();
                            }
                            catch (Exception ex)
                            {
                                bgLogger.LogWarning(ex, "Title generation failed for background session {SessionId}", capturedSessionId);
                            }
                        }

                        try
                        {
                            await bgConsolidation.TryConsolidateAsync(capturedContent, responseText, userId);
                        }
                        catch (Exception ex)
                        {
                            bgLogger.LogWarning(ex, "Memory consolidation failed for background job {JobId}", capturedJobId);
                        }
                    }
                    else
                    {
                        var aMsg = new Message
                        {
                            ChatSessionId = capturedSessionId,
                            Content = $"[Error: {streamError}]",
                            IsAi = true,
                            AgentName = capturedAgentName
                        };
                        bgDb.Messages.Add(aMsg);
                        if (bgSession != null) bgSession.UpdatedAt = DateTime.UtcNow;
                        await bgDb.SaveChangesAsync();

                        jobs.MarkFailed(capturedJobId, aMsg.Id, streamError);

                        if (bgWebPush != null)
                        {
                            try
                            {
                                await bgWebPush.SendNotificationAsync(userId, "AI 后台回复失败", streamError, $"/?session={capturedSessionId}");
                            }
                            catch (Exception ex)
                            {
                                bgLogger.LogWarning(ex, "WebPush notification failed for failed background job {JobId}", capturedJobId);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    bgLogger.LogError(ex, "Unhandled error in background chat job {JobId}", capturedJobId);
                    jobs.MarkFailed(capturedJobId, null, "AI 処理エラー。もう一度お試しください。");
                    if (bgWebPush != null)
                    {
                        try
                        {
                            await bgWebPush.SendNotificationAsync(userId, "AI 后台回复失败", "AI 処理エラー。もう一度お試しください。", $"/?session={capturedSessionId}");
                        }
                        catch { }
                    }
                }
                finally
                {
                    if (capturedAttachmentIds.Count > 0)
                    {
                        try
                        {
                            await bgAttachmentSvc.BurnFilesAsync(capturedAttachmentIds, userId);
                        }
                        catch (Exception ex)
                        {
                            bgLogger.LogWarning(ex, "Failed to burn attachments for background job {JobId}", capturedJobId);
                        }
                    }
                }
            }, $"Background chat job {capturedJobId} for session {capturedSessionId}");

            return Results.Json(new
            {
                jobId = job.JobId,
                sessionId = job.SessionId,
                userMessageId = job.UserMessageId,
                status = job.Status,
                agentName = job.AgentName,
                provider = job.Provider,
                startedAtUtc = job.StartedAtUtc
            }, statusCode: StatusCodes.Status202Accepted);
        }).DisableAntiforgery();

        group.MapGet("/chat/background/jobs", (int? sessionId, bool? includeCompleted, BackgroundChatJobRegistry jobs, ClaimsPrincipal user) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var list = jobs.ListForUser(userId, sessionId, includeCompleted ?? true);
            return Results.Ok(list.Select(j => j.ToSummaryDto()));
        });

        group.MapGet("/chat/background/jobs/{jobId}", (string jobId, BackgroundChatJobRegistry jobs, ClaimsPrincipal user) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var job = jobs.GetForUser(userId, jobId);
            if (job == null) return Results.NotFound();
            return Results.Ok(job.ToDetailDto());
        });

        group.MapPost("/chat/background/jobs/{jobId}/ack", (string jobId, BackgroundChatJobRegistry jobs, ClaimsPrincipal user) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            if (!jobs.Acknowledge(userId, jobId)) return Results.NotFound();
            return Results.Ok(new { jobId, acknowledged = true });
        }).DisableAntiforgery();
    }

    /// <summary>
    /// Stream an in-flight generation's SSE frames (from the start) to this request, with keep-alive pings
    /// while the generation is quiet so proxies and mobile browsers do not drop the replay connection.
    /// </summary>
    private static async Task ReplayInFlightAsync(HttpContext context, InFlightChat entry)
    {
        if (entry.SessionId is int sid) context.Response.Headers.Append("X-Session-Id", sid.ToString());
        var ct = context.RequestAborted;
        try {
            await using var frames = entry.ReplayAsync(ct).GetAsyncEnumerator(ct);
            while (true) {
                var next = frames.MoveNextAsync().AsTask();
                while (await Task.WhenAny(next, Task.Delay(15000, ct)) != next) {
                    ct.ThrowIfCancellationRequested();
                    await context.Response.WriteAsync(": ping\n\n", ct);
                    await context.Response.Body.FlushAsync(ct);
                }
                if (!await next) break;
                await context.Response.WriteAsync(frames.Current, ct);
                await context.Response.Body.FlushAsync(ct);
            }
        } catch (Exception) { /* replaying client disconnected */ }
    }

    private static async Task TrySendInterruptedPushAsync(WebPushService? webPush, int userId, int sessionId, string text)
    {
        if (webPush == null) return;
        try
        {
            await webPush.SendNotificationAsync(userId, "AI 回复被中断", BuildPushPreview(text), $"/?session={sessionId}")
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch { /* shutting down: best effort */ }
    }

    private static string BuildPushPreview(string responseText)
    {
        var stripped = AiPromptService.StripThinkingFromContent(responseText);
        var clean = Regex.Replace(stripped ?? "", @"\s+", " ").Trim();
        if (string.IsNullOrEmpty(clean)) return "点击查看完整回复";
        return clean.Length <= 90 ? clean : clean[..87].TrimEnd() + "...";
    }
}
