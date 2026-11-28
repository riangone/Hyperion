namespace AiChatApp.Services.Infrastructure;

/// <summary>
/// Marks CLI runs started in the current async flow as background work (eval, memory, compaction, pulse...),
/// which CliExecutorService caps at CliSettings.MaxConcurrentBackgroundProcesses so it can't starve chat.
/// </summary>
public static class CliWorkload
{
    private static readonly AsyncLocal<bool> Current = new();

    public static bool IsBackground => Current.Value;

    public static IDisposable Background()
    {
        var scope = new Scope(Current.Value);
        Current.Value = true;
        return scope;
    }

    private sealed class Scope(bool previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
