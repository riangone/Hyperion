using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace AiChatApp.Services.Infrastructure;

public sealed class BackgroundChatJob
{
    internal readonly object SyncRoot = new();

    public string JobId { get; init; } = string.Empty;
    public int UserId { get; init; }
    public int SessionId { get; init; }
    public int UserMessageId { get; init; }
    public int? AssistantMessageId { get; internal set; }
    public string Provider { get; init; } = string.Empty;
    public string AgentName { get; init; } = string.Empty;
    public string Status { get; internal set; } = "running";
    public string? Content { get; internal set; }
    public string? Error { get; internal set; }
    public int PromptTokens { get; internal set; }
    public int CompletionTokens { get; internal set; }
    public int TotalTokens { get; internal set; }
    public DateTime StartedAtUtc { get; init; }
    public DateTime? CompletedAtUtc { get; internal set; }
    public string? ClientRequestId { get; init; }
    public bool Acknowledged { get; internal set; }

    public object ToSummaryDto()
    {
        lock (SyncRoot)
        {
            return new
            {
                jobId = JobId,
                sessionId = SessionId,
                userMessageId = UserMessageId,
                assistantMessageId = AssistantMessageId,
                provider = Provider,
                agentName = AgentName,
                status = Status,
                error = Error,
                promptTokens = PromptTokens,
                completionTokens = CompletionTokens,
                totalTokens = TotalTokens,
                startedAtUtc = StartedAtUtc,
                completedAtUtc = CompletedAtUtc,
                acknowledged = Acknowledged
            };
        }
    }

    public object ToDetailDto()
    {
        lock (SyncRoot)
        {
            return new
            {
                jobId = JobId,
                sessionId = SessionId,
                userMessageId = UserMessageId,
                assistantMessageId = AssistantMessageId,
                provider = Provider,
                agentName = AgentName,
                status = Status,
                content = Content,
                error = Error,
                promptTokens = PromptTokens,
                completionTokens = CompletionTokens,
                totalTokens = TotalTokens,
                startedAtUtc = StartedAtUtc,
                completedAtUtc = CompletedAtUtc,
                acknowledged = Acknowledged
            };
        }
    }
}

/// <summary>
/// Tracks asynchronous /api/chat/background jobs per user with clientRequestId deduplication
/// and automatic expiration of completed/failed jobs.
/// </summary>
public sealed class BackgroundChatJobRegistry
{
    private readonly ConcurrentDictionary<string, BackgroundChatJob> _jobs = new();
    private readonly ConcurrentDictionary<string, string> _clientRequestIndex = new();
    private readonly object _registerLock = new();
    private readonly TimeSpan _completedRetention;
    private readonly Func<DateTime> _utcNow;

    [ActivatorUtilitiesConstructor]
    public BackgroundChatJobRegistry() : this(TimeSpan.FromMinutes(30), null) { }

    public BackgroundChatJobRegistry(TimeSpan completedRetention)
        : this(completedRetention, null) { }

    internal BackgroundChatJobRegistry(TimeSpan completedRetention, Func<DateTime>? utcNow)
    {
        _completedRetention = completedRetention < TimeSpan.Zero ? TimeSpan.Zero : completedRetention;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    private static string BuildClientRequestKey(int userId, string clientRequestId)
        => $"{userId}:rid:{clientRequestId.Trim()}";

    public bool TryGetByClientRequest(int userId, string? clientRequestId, out BackgroundChatJob? job)
    {
        job = null;
        if (string.IsNullOrWhiteSpace(clientRequestId)) return false;

        lock (_registerLock)
        {
            CleanupExpiredLocked();
            var reqKey = BuildClientRequestKey(userId, clientRequestId);
            if (_clientRequestIndex.TryGetValue(reqKey, out var jobId)
                && _jobs.TryGetValue(jobId, out var existing)
                && existing.UserId == userId)
            {
                job = existing;
                return true;
            }
            return false;
        }
    }

    public bool TryRegister(
        int userId,
        string? clientRequestId,
        int sessionId,
        int userMessageId,
        string provider,
        string agentName,
        out BackgroundChatJob job)
    {
        var trimmedRequestId = string.IsNullOrWhiteSpace(clientRequestId) ? null : clientRequestId.Trim();

        lock (_registerLock)
        {
            CleanupExpiredLocked();

            if (trimmedRequestId != null)
            {
                var reqKey = BuildClientRequestKey(userId, trimmedRequestId);
                if (_clientRequestIndex.TryGetValue(reqKey, out var existingJobId)
                    && _jobs.TryGetValue(existingJobId, out var existingJob)
                    && existingJob.UserId == userId)
                {
                    job = existingJob;
                    return false;
                }
            }

            var created = new BackgroundChatJob
            {
                JobId = Guid.NewGuid().ToString("N"),
                UserId = userId,
                SessionId = sessionId,
                UserMessageId = userMessageId,
                Provider = provider,
                AgentName = agentName,
                Status = "running",
                StartedAtUtc = _utcNow(),
                ClientRequestId = trimmedRequestId
            };

            _jobs[created.JobId] = created;
            if (trimmedRequestId != null)
            {
                _clientRequestIndex[BuildClientRequestKey(userId, trimmedRequestId)] = created.JobId;
            }

            job = created;
            return true;
        }
    }

    public bool MarkCompleted(
        string jobId,
        int assistantMessageId,
        string content,
        int promptTokens,
        int completionTokens,
        int totalTokens)
    {
        if (!_jobs.TryGetValue(jobId, out var job)) return false;

        lock (job.SyncRoot)
        {
            job.AssistantMessageId = assistantMessageId;
            job.Content = content;
            job.Error = null;
            job.PromptTokens = promptTokens;
            job.CompletionTokens = completionTokens;
            job.TotalTokens = totalTokens > 0 ? totalTokens : promptTokens + completionTokens;
            job.Status = "completed";
            job.CompletedAtUtc = _utcNow();
        }
        return true;
    }

    public bool MarkFailed(string jobId, int? assistantMessageId, string error)
    {
        if (!_jobs.TryGetValue(jobId, out var job)) return false;

        lock (job.SyncRoot)
        {
            job.AssistantMessageId = assistantMessageId;
            job.Error = error;
            job.Status = "failed";
            job.CompletedAtUtc = _utcNow();
        }
        return true;
    }

    public BackgroundChatJob? GetForUser(int userId, string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return null;
        CleanupExpired();
        if (!_jobs.TryGetValue(jobId, out var job)) return null;
        return job.UserId == userId ? job : null;
    }

    public IReadOnlyList<BackgroundChatJob> ListForUser(int userId, int? sessionId = null, bool includeCompleted = true)
    {
        CleanupExpired();

        var result = new List<BackgroundChatJob>();
        foreach (var job in _jobs.Values)
        {
            if (job.UserId != userId) continue;
            if (sessionId.HasValue && job.SessionId != sessionId.Value) continue;

            string status;
            lock (job.SyncRoot)
            {
                status = job.Status;
            }

            if (!includeCompleted && status != "running") continue;
            result.Add(job);
        }

        result.Sort((a, b) => b.StartedAtUtc.CompareTo(a.StartedAtUtc));
        return result;
    }

    public bool Acknowledge(int userId, string jobId)
    {
        var job = GetForUser(userId, jobId);
        if (job == null) return false;

        lock (job.SyncRoot)
        {
            job.Acknowledged = true;
        }
        return true;
    }

    private void CleanupExpired()
    {
        lock (_registerLock)
        {
            CleanupExpiredLocked();
        }
    }

    private void CleanupExpiredLocked()
    {
        var now = _utcNow();
        foreach (var kvp in _jobs)
        {
            var job = kvp.Value;
            bool expired;
            lock (job.SyncRoot)
            {
                expired = job.Status != "running"
                    && job.CompletedAtUtc.HasValue
                    && (now - job.CompletedAtUtc.Value) >= _completedRetention;
            }

            if (expired && _jobs.TryRemove(kvp.Key, out _))
            {
                if (!string.IsNullOrWhiteSpace(job.ClientRequestId))
                {
                    var reqKey = BuildClientRequestKey(job.UserId, job.ClientRequestId);
                    _clientRequestIndex.TryRemove(new KeyValuePair<string, string>(reqKey, job.JobId));
                }
            }
        }
    }
}
