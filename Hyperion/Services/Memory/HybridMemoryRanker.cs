using Hyperion.Data;
using Hyperion.Models;
using Hyperion.Services.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Hyperion.Services.Memory;

/// <summary>
/// Optional semantic layer for MemorySearchService. Embeds the prompt, scores the user's memories that
/// already have cached vectors, and fuses that ranking with the keyword ranking via Reciprocal Rank Fusion.
/// Memories without vectors are backfilled in the background (bounded batch, single-flight), so the first
/// searches after enabling are keyword-dominated and improve as the cache fills. Any failure → keyword-only.
/// </summary>
public sealed class HybridMemoryRanker
{
    private readonly IEmbeddingProvider _embed;
    private readonly EmbeddingCache _cache;
    private readonly IServiceScopeFactory _scopes;
    private readonly IBackgroundTaskTracker? _tracker;
    private readonly ILogger<HybridMemoryRanker> _logger;
    private readonly SemaphoreSlim _backfillGate = new(1, 1);
    private readonly int _backfillBatch;
    private readonly double _minSimilarity;
    internal const int RrfK = 60;

    public HybridMemoryRanker(IEmbeddingProvider embed, EmbeddingCache cache, IServiceScopeFactory scopes,
        IConfiguration config, ILogger<HybridMemoryRanker> logger, IBackgroundTaskTracker? tracker = null)
    {
        _embed = embed; _cache = cache; _scopes = scopes; _logger = logger; _tracker = tracker;
        _backfillBatch = config.GetValue("Memory:Embedding:BackfillBatch", 64);
        _minSimilarity = config.GetValue("Memory:Embedding:MinSimilarity", 0.35);
    }

    public bool Enabled => _embed.Enabled;

    internal static long Stamp(DateTime updatedAt) => updatedAt.Ticks;

    internal static long SkillStamp(Skill s)
    {
        // Deterministic FNV-1a 64-bit hash so cache invalidates whenever Name/Description/TriggerKeywords change.
        var text = $"{s.Name}\n{s.TriggerKeywords}\n{s.Description}";
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            foreach (var c in text)
            {
                hash ^= c;
                hash *= 1099511628211UL;
            }
            return (long)hash;
        }
    }

    public async Task<List<int>?> RankSkillsAsync(string prompt, IReadOnlyList<Skill> skills, int take, CancellationToken ct = default)
    {
        if (!_embed.Enabled || string.IsNullOrWhiteSpace(prompt) || skills.Count == 0) return null;

        var have = new List<(int Id, float[] Vec)>();
        var missing = new List<(Skill Skill, long Stamp)>();
        foreach (var s in skills)
        {
            var stamp = SkillStamp(s);
            if (_cache.TryGetSkill(s.Id, _embed.ModelId, stamp, out var v)) have.Add((s.Id, v));
            else missing.Add((s, stamp));
        }

        if (missing.Count > 0)
        {
            var toEmbed = missing.Take(32).ToList();
            var texts = toEmbed.Select(x => string.IsNullOrWhiteSpace(x.Skill.TriggerKeywords)
                ? $"{x.Skill.Name}: {x.Skill.Description}"
                : $"{x.Skill.Name} [{x.Skill.TriggerKeywords}]: {x.Skill.Description}").ToList();
            var vecs = await _embed.EmbedAsync(texts, ct);
            if (vecs != null)
            {
                var items = new List<(int Id, long Stamp, float[] Vec)>(toEmbed.Count);
                for (int i = 0; i < toEmbed.Count && i < vecs.Length; i++)
                {
                    items.Add((toEmbed[i].Skill.Id, toEmbed[i].Stamp, vecs[i]));
                    have.Add((toEmbed[i].Skill.Id, vecs[i]));
                }
                _cache.PutSkills(items, _embed.ModelId);
            }
        }

        if (have.Count == 0) return null;

        var q = await _embed.EmbedAsync(new[] { prompt }, ct);
        if (q is null || q.Length == 0) return null;
        var qv = q[0];

        return have.Select(h => (h.Id, Sim: Cosine(qv, h.Vec)))
            .Where(x => x.Sim >= _minSimilarity)
            .OrderByDescending(x => x.Sim)
            .Take(take)
            .Select(x => x.Id)
            .ToList();
    }

    internal static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 0;
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    /// <summary>RRF: score(d) = Σ 1/(k + rank_i(d)). Order-only, so keyword scores and cosines need no calibration.</summary>
    internal static List<int> Fuse(IReadOnlyList<int> keywordRanked, IReadOnlyList<int> vectorRanked, int take) =>
        FuseMany(take, keywordRanked, vectorRanked);

    /// <summary>Reciprocal-rank fusion over any number of ranked ID lists (keyword / vector / temporal channels).</summary>
    internal static List<int> FuseMany(int take, params IReadOnlyList<int>[] rankedLists)
    {
        var score = new Dictionary<int, double>();
        foreach (var list in rankedLists)
            for (int i = 0; i < list.Count; i++) score[list[i]] = score.GetValueOrDefault(list[i]) + 1.0 / (RrfK + i + 1);
        return score.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(take).Select(kv => kv.Key).ToList();
    }

    /// <summary>
    /// Returns memory IDs ranked by vector similarity (≥ MinSimilarity), or null when the semantic layer is
    /// unavailable. <paramref name="stamps"/> is (Id, UpdatedAt) for every eligible memory of the user.
    /// </summary>
    public async Task<List<int>?> RankAsync(string prompt, int userId, IReadOnlyList<(int Id, DateTime UpdatedAt)> stamps, int take, CancellationToken ct = default)
    {
        if (!_embed.Enabled || string.IsNullOrWhiteSpace(prompt)) return null;

        var missing = new List<(int Id, DateTime UpdatedAt)>();
        var have = new List<(int Id, float[] Vec)>();
        foreach (var s in stamps)
        {
            if (_cache.TryGet(s.Id, _embed.ModelId, Stamp(s.UpdatedAt), out var v)) have.Add((s.Id, v));
            else missing.Add(s);
        }
        if (missing.Count > 0) ScheduleBackfill(userId, missing);
        if (have.Count == 0) return null;

        var q = await _embed.EmbedAsync(new[] { prompt }, ct);
        if (q is null) return null;
        var qv = q[0];

        return have.Select(h => (h.Id, Sim: Cosine(qv, h.Vec)))
            .Where(x => x.Sim >= _minSimilarity)
            .OrderByDescending(x => x.Sim)
            .Take(take)
            .Select(x => x.Id)
            .ToList();
    }

    /// <summary>
    /// Embeds every memory (all users) that has no current vector, batch by batch. Used once at startup so
    /// large memory stores don't need dozens of searches before the semantic layer covers them. Each batch
    /// takes the same single-flight gate as on-demand backfill; stops early if the provider fails.
    /// </summary>
    public async Task<int> BackfillAllAsync(CancellationToken ct = default)
    {
        if (!_embed.Enabled) return 0;
        List<(int Id, int UserId, DateTime UpdatedAt)> all;
        using (var scope = _scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            all = (await db.LongTermMemories.AsNoTracking()
                    .Select(m => new { m.Id, m.UserId, m.UpdatedAt }).ToListAsync(ct))
                .Select(m => (m.Id, m.UserId, m.UpdatedAt)).ToList();
        }
        var missing = all.Where(m => !_cache.TryGet(m.Id, _embed.ModelId, Stamp(m.UpdatedAt), out _)).Select(m => m.Id).ToList();
        int done = 0;
        foreach (var batch in missing.Chunk(Math.Max(1, _backfillBatch)))
        {
            ct.ThrowIfCancellationRequested();
            await _backfillGate.WaitAsync(ct);
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var rows = await db.LongTermMemories.AsNoTracking()
                    .Where(m => batch.Contains(m.Id))
                    .Select(m => new { m.Id, m.Content, m.Tags, m.UpdatedAt })
                    .ToListAsync(ct);
                if (rows.Count == 0) continue;
                var vecs = await _embed.EmbedAsync(rows.Select(r => string.IsNullOrWhiteSpace(r.Tags) ? r.Content : $"[{r.Tags}] {r.Content}").ToList(), ct);
                if (vecs is null) { _logger.LogWarning("Embedding warm-up stopped after {Done}/{Total}: provider unavailable", done, missing.Count); return done; }
                _cache.Put(rows.Select((r, i) => (r.Id, Stamp(r.UpdatedAt), vecs[i])), _embed.ModelId);
                done += rows.Count;
            }
            finally { _backfillGate.Release(); }
        }
        _logger.LogInformation("Embedding warm-up: {Done} embedded, {Cached} already cached ({Total} memories)", done, all.Count - missing.Count, all.Count);
        return done;
    }

    private void ScheduleBackfill(int userId, List<(int Id, DateTime UpdatedAt)> missing)
    {
        if (!_backfillGate.Wait(0)) return; // one backfill at a time
        var batch = missing.Take(_backfillBatch).Select(m => m.Id).ToList();
        async Task Run()
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var rows = await db.LongTermMemories.AsNoTracking()
                    .Where(m => m.UserId == userId && batch.Contains(m.Id))
                    .Select(m => new { m.Id, m.Content, m.Tags, m.UpdatedAt })
                    .ToListAsync();
                if (rows.Count == 0) return;
                var vecs = await _embed.EmbedAsync(rows.Select(r => string.IsNullOrWhiteSpace(r.Tags) ? r.Content : $"[{r.Tags}] {r.Content}").ToList());
                if (vecs is null) return;
                _cache.Put(rows.Select((r, i) => (r.Id, Stamp(r.UpdatedAt), vecs[i])), _embed.ModelId);
                _logger.LogInformation("Embedded {Count} memories for user {UserId} ({Remaining} still pending)", rows.Count, userId, missing.Count - rows.Count);
            }
            finally { _backfillGate.Release(); }
        }
        if (_tracker != null) _tracker.FireAndForget(Run, $"Embed memory backfill for user {userId}", _ => { });
        else _ = Task.Run(async () => { try { await Run(); } catch (Exception ex) { _logger.LogError(ex, "Embedding backfill failed"); } });
    }
}
