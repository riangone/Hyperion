namespace AiChatApp.Services.Memory;

/// <summary>Runs <see cref="HybridMemoryRanker.BackfillAllAsync"/> once shortly after startup (no-op when embeddings are disabled).</summary>
public sealed class EmbeddingWarmupService : BackgroundService
{
    private readonly HybridMemoryRanker _ranker;
    private readonly ILogger<EmbeddingWarmupService> _logger;

    public EmbeddingWarmupService(HybridMemoryRanker ranker, ILogger<EmbeddingWarmupService> logger)
    {
        _ranker = ranker; _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_ranker.Enabled) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); // let migrations/startup finish first
            await _ranker.BackfillAllAsync(stoppingToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger.LogError(ex, "Embedding warm-up failed; on-demand backfill still applies"); }
    }
}
