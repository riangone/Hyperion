using AiChatApp.Services.Infrastructure;
using Xunit;

namespace AiChatApp.Tests;

public class BackgroundChatJobRegistryTests
{
    [Fact]
    public void TryRegister_NewJob_SetsRunningStateAndFields()
    {
        var now = new DateTime(2026, 11, 27, 6, 0, 0, DateTimeKind.Utc);
        var reg = new BackgroundChatJobRegistry(TimeSpan.FromMinutes(30), () => now);

        var ok = reg.TryRegister(1, "req-1", 100, 200, "opencode", "Assistant", out var job);

        Assert.True(ok);
        Assert.NotNull(job);
        Assert.Equal(32, job.JobId.Length);
        Assert.Equal(1, job.UserId);
        Assert.Equal(100, job.SessionId);
        Assert.Equal(200, job.UserMessageId);
        Assert.Equal("opencode", job.Provider);
        Assert.Equal("Assistant", job.AgentName);
        Assert.Equal("running", job.Status);
        Assert.Equal(now, job.StartedAtUtc);
        Assert.Null(job.CompletedAtUtc);
        Assert.Null(job.AssistantMessageId);
    }

    [Fact]
    public void TryRegister_DuplicateClientRequestIdSameUser_ReturnsFalseAndExistingJob()
    {
        var reg = new BackgroundChatJobRegistry(TimeSpan.FromMinutes(30));

        Assert.True(reg.TryRegister(1, "req-dup", 10, 20, "claude", "Claude", out var first));
        Assert.False(reg.TryRegister(1, " req-dup ", 10, 21, "claude", "Claude", out var second));

        Assert.Same(first, second);
        Assert.Equal(first.JobId, second.JobId);
    }

    [Fact]
    public void TryRegister_SameClientRequestIdDifferentUsers_RegistersIndependently()
    {
        var reg = new BackgroundChatJobRegistry(TimeSpan.FromMinutes(30));

        Assert.True(reg.TryRegister(1, "shared-req", 10, 20, "claude", "Claude", out var user1Job));
        Assert.True(reg.TryRegister(2, "shared-req", 11, 21, "claude", "Claude", out var user2Job));

        Assert.NotEqual(user1Job.JobId, user2Job.JobId);
        Assert.Equal(1, user1Job.UserId);
        Assert.Equal(2, user2Job.UserId);
    }

    [Fact]
    public void TryRegister_NullOrEmptyClientRequestId_AllowsMultipleJobs()
    {
        var reg = new BackgroundChatJobRegistry(TimeSpan.FromMinutes(30));

        Assert.True(reg.TryRegister(1, null, 10, 20, "claude", "Claude", out var j1));
        Assert.True(reg.TryRegister(1, "", 10, 21, "claude", "Claude", out var j2));

        Assert.NotEqual(j1.JobId, j2.JobId);
    }

    [Fact]
    public void MarkCompleted_AndMarkFailed_UpdateStatusAndMetadata()
    {
        var now = new DateTime(2026, 11, 27, 6, 0, 0, DateTimeKind.Utc);
        var reg = new BackgroundChatJobRegistry(TimeSpan.FromMinutes(30), () => now);

        reg.TryRegister(1, "req-ok", 10, 20, "codex", "Codex", out var okJob);
        now = now.AddSeconds(12);
        Assert.True(reg.MarkCompleted(okJob.JobId, 30, "Final answer", 120, 80, 0));

        Assert.Equal("completed", okJob.Status);
        Assert.Equal(30, okJob.AssistantMessageId);
        Assert.Equal("Final answer", okJob.Content);
        Assert.Null(okJob.Error);
        Assert.Equal(120, okJob.PromptTokens);
        Assert.Equal(80, okJob.CompletionTokens);
        Assert.Equal(200, okJob.TotalTokens);
        Assert.Equal(now, okJob.CompletedAtUtc);

        reg.TryRegister(1, "req-fail", 10, 21, "codex", "Codex", out var failJob);
        now = now.AddSeconds(5);
        Assert.True(reg.MarkFailed(failJob.JobId, 31, "Timeout"));

        Assert.Equal("failed", failJob.Status);
        Assert.Equal(31, failJob.AssistantMessageId);
        Assert.Equal("Timeout", failJob.Error);
        Assert.Equal(now, failJob.CompletedAtUtc);
    }

    [Fact]
    public void GetForUser_AndListForUser_EnforceMultiUserIsolationAndOrdering()
    {
        var now = new DateTime(2026, 11, 27, 6, 0, 0, DateTimeKind.Utc);
        var reg = new BackgroundChatJobRegistry(TimeSpan.FromMinutes(30), () => now);

        reg.TryRegister(1, "u1-a", 100, 1, "gemini", "Gemini", out var u1Old);
        now = now.AddSeconds(10);
        reg.TryRegister(2, "u2-a", 200, 2, "claude", "Claude", out var u2Job);
        now = now.AddSeconds(10);
        reg.TryRegister(1, "u1-b", 101, 3, "opencode", "OpenCode", out var u1New);
        reg.MarkCompleted(u1Old.JobId, 10, "done", 1, 2, 3);

        // User 1 cannot access User 2's job
        Assert.Null(reg.GetForUser(1, u2Job.JobId));
        Assert.NotNull(reg.GetForUser(2, u2Job.JobId));
        Assert.False(reg.Acknowledge(1, u2Job.JobId));
        Assert.True(reg.Acknowledge(1, u1Old.JobId));
        Assert.True(u1Old.Acknowledged);

        // ListForUser returns only User 1's jobs, ordered by StartedAtUtc desc
        var allUser1 = reg.ListForUser(1);
        Assert.Equal(2, allUser1.Count);
        Assert.Equal(u1New.JobId, allUser1[0].JobId);
        Assert.Equal(u1Old.JobId, allUser1[1].JobId);

        // Filter by sessionId
        var session100 = reg.ListForUser(1, sessionId: 100);
        Assert.Single(session100);
        Assert.Equal(u1Old.JobId, session100[0].JobId);

        // Filter includeCompleted: false
        var runningOnly = reg.ListForUser(1, includeCompleted: false);
        Assert.Single(runningOnly);
        Assert.Equal(u1New.JobId, runningOnly[0].JobId);
    }

    [Fact]
    public void ExpiredCompletedJobs_ArePurged_AndClientRequestIdCanBeReused()
    {
        var now = new DateTime(2026, 11, 27, 6, 0, 0, DateTimeKind.Utc);
        var reg = new BackgroundChatJobRegistry(TimeSpan.FromMinutes(30), () => now);

        Assert.True(reg.TryRegister(1, "req-exp", 10, 20, "gemini", "Gemini", out var expiredJob));
        Assert.True(reg.TryRegister(1, "req-run", 10, 21, "gemini", "Gemini", out var runningJob));

        now = now.AddMinutes(1);
        reg.MarkCompleted(expiredJob.JobId, 30, "old reply", 1, 1, 2);

        // Before 30m retention elapses, completed job is still visible and deduplicated
        now = now.AddMinutes(29);
        Assert.NotNull(reg.GetForUser(1, expiredJob.JobId));
        Assert.False(reg.TryRegister(1, "req-exp", 10, 22, "gemini", "Gemini", out _));

        // At >= 30m after CompletedAtUtc, completed job is purged while running job remains
        now = now.AddMinutes(1);
        Assert.Null(reg.GetForUser(1, expiredJob.JobId));
        var remaining = reg.ListForUser(1);
        Assert.Single(remaining);
        Assert.Equal(runningJob.JobId, remaining[0].JobId);

        // Now clientRequestId can be registered again cleanly
        Assert.True(reg.TryRegister(1, "req-exp", 10, 23, "gemini", "Gemini", out var newJob));
        Assert.NotEqual(expiredJob.JobId, newJob.JobId);
    }
}
