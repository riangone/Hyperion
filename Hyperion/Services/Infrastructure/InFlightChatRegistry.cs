using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Hyperion.Services.Infrastructure;

/// <summary>
/// 進行中の /api/chat/stream 生成を (ユーザー, セッション, 本文) で登録する。
/// ブラウザ/ネットワーク層が同じ POST を自動再送した場合（2026-11 に送信ボタンを押していないのに
/// 同じユーザー発言が2件保存され、CLI が2本並走した事故）、2本目は新しい生成を起動せず、
/// 進行中の生成のSSE出力を最初から再生して購読する。
/// </summary>
public sealed class InFlightChatRegistry
{
    private readonly ConcurrentDictionary<string, InFlightChat> _entries = new();
    private readonly TimeSpan _retainAfterCompletion;

    public InFlightChatRegistry() : this(TimeSpan.FromMinutes(2)) { }
    public InFlightChatRegistry(TimeSpan retainAfterCompletion) => _retainAfterCompletion = retainAfterCompletion;

    /// <summary>
    /// clientRequestId（送信ごとにフロントが採番）があればそれで一意に識別。無い旧クライアントは本文で識別する
    /// （この場合は進行中のみ重複扱い。完了後に同じ本文を送り直すのは利用者の意図的な再試行なので通す）。
    /// </summary>
    public static string BuildKey(int userId, string? clientRequestId, string? sessionId, string content, string? attachmentIds)
    {
        if (!string.IsNullOrWhiteSpace(clientRequestId)) return $"{userId}:rid:{clientRequestId.Trim()}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{content}\u0000{attachmentIds}")));
        return $"{userId}:{sessionId ?? ""}:{hash}";
    }

    /// <summary>新規なら登録して true（owner）。既に同じキーが進行中/直後なら false と既存エントリ。</summary>
    public bool TryBegin(string key, out InFlightChat entry)
    {
        var created = new InFlightChat();
        entry = _entries.GetOrAdd(key, created);
        return ReferenceEquals(entry, created);
    }

    /// <summary>
    /// Look up an in-flight (or just completed) generation without creating one.
    /// Used by the resume endpoint so a reconnect never starts a new generation.
    /// </summary>
    public bool TryGet(string key, out InFlightChat? entry) => _entries.TryGetValue(key, out entry);

    /// <summary>生成完了。再送が完了直後に届いても結果を返せるよう一定時間保持してから削除。</summary>
    public void Complete(string key, InFlightChat entry, bool retain = true)
    {
        entry.Complete();
        if (!retain || _retainAfterCompletion <= TimeSpan.Zero) { _entries.TryRemove(new(key, entry)); return; }
        _ = Task.Delay(_retainAfterCompletion).ContinueWith(_ => _entries.TryRemove(new(key, entry)));
    }

    /// <summary>セットアップ失敗等で何も生成していない場合は即削除（再試行を妨げない）。</summary>
    public void Abandon(string key, InFlightChat entry)
    {
        entry.Complete();
        _entries.TryRemove(new(key, entry));
    }
}

public sealed class InFlightChat
{
    private readonly object _lock = new();
    private readonly List<string> _frames = new();
    private TaskCompletionSource _changed = NewSignal();
    private bool _completed;

    public int? SessionId { get; set; }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>SSE フレーム（"data: ...\n\n" 等そのまま）を追記。</summary>
    public void Append(string frame)
    {
        TaskCompletionSource signal;
        lock (_lock)
        {
            if (_completed) return;
            _frames.Add(frame);
            signal = _changed;
            _changed = NewSignal();
        }
        signal.TrySetResult();
    }

    public void Complete()
    {
        TaskCompletionSource signal;
        lock (_lock)
        {
            if (_completed) return;
            _completed = true;
            signal = _changed;
        }
        signal.TrySetResult();
    }

    /// <summary>これまでのフレームを先頭から返し、完了まで新しいフレームを待って返す。</summary>
    public async IAsyncEnumerable<string> ReplayAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var index = 0;
        while (true)
        {
            string[] batch;
            bool completed;
            Task wait;
            lock (_lock)
            {
                batch = _frames.Skip(index).ToArray();
                index = _frames.Count;
                completed = _completed;
                wait = _changed.Task;
            }
            foreach (var f in batch) yield return f;
            if (completed) yield break;
            await wait.WaitAsync(ct);
        }
    }
}
