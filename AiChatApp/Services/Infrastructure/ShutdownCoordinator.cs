using System.Collections.Concurrent;

namespace AiChatApp.Services.Infrastructure;

/// <summary>
/// Tracks chat replies that are still being generated and the app's shutdown state.
/// - DeferredRestartService waits until <see cref="ActiveReplies"/> is 0 before restarting.
/// - On ApplicationStopping, <see cref="SignalShutdown"/> kills running CLI processes (via <see cref="ShutdownToken"/>)
///   so in-flight replies end quickly and are saved with <see cref="InterruptedNotice"/> instead of looking complete.
/// </summary>
public sealed class ShutdownCoordinator
{
    public const string InterruptedNotice = "⚠️ 服务重启，回复被中断。请发送「继续」让 AI 接着完成。";

    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<long, ActiveReply> _replies = new();
    private long _nextId;

    public sealed record ActiveReply(int UserId, int SessionId, string Kind, DateTime StartedAtUtc);

    public CancellationToken ShutdownToken => _cts.Token;
    public bool IsShuttingDown => _cts.IsCancellationRequested;
    public int ActiveReplies => _replies.Count;
    public IReadOnlyCollection<ActiveReply> Snapshot() => _replies.Values.ToList();

    public void SignalShutdown()
    {
        if (_cts.IsCancellationRequested) return;
        try { _cts.Cancel(); } catch (AggregateException) { /* registered kill callbacks are best-effort */ }
    }

    /// <summary>
    /// Called from ApplicationStopping: kill running CLIs, then block (bounded) until in-flight replies are saved.
    /// Background chat jobs are fire-and-forget, so without this wait the host would exit before they persist.
    /// </summary>
    public bool SignalShutdownAndWait(TimeSpan timeout)
    {
        SignalShutdown();
        var deadline = DateTime.UtcNow + timeout;
        while (ActiveReplies > 0 && DateTime.UtcNow < deadline) Thread.Sleep(100);
        return ActiveReplies == 0;
    }

    /// <summary>Register a reply in progress; dispose when it has been saved.</summary>
    public IDisposable BeginReply(int userId, int sessionId, string kind)
    {
        var id = Interlocked.Increment(ref _nextId);
        _replies[id] = new ActiveReply(userId, sessionId, kind, DateTime.UtcNow);
        return new Releaser(this, id);
    }

    /// <summary>Appends the interruption notice when the reply ended because the service is stopping.</summary>
    public string AnnotateIfInterrupted(string text)
    {
        if (!IsShuttingDown) return text;
        return string.IsNullOrWhiteSpace(text) ? InterruptedNotice : text.TrimEnd() + "\n\n" + InterruptedNotice;
    }

    private sealed class Releaser(ShutdownCoordinator owner, long id) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner._replies.TryRemove(id, out _);
        }
    }
}
