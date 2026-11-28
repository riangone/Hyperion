using AiChatApp.Data;
using AiChatApp.Models;
using AiChatApp.Services;
using AiChatApp.Services.Memory;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiChatApp.Tests;

public class HybridMemorySearchTests
{
    // ---------- FTS query building ----------

    [Fact]
    public void BuildFtsMatchQuery_OrsTermsAndDropsShortOnes()
    {
        var q = MemorySearchService.BuildFtsMatchQuery("how do I configure the antigravity model fallback?");
        Assert.Contains("\"antigravity\"", q);
        Assert.Contains(" OR ", q);
        Assert.DoesNotContain("\"do\"", q); // < 3 chars cannot match a trigram index
        Assert.DoesNotContain("\"i\"", q);
        Assert.DoesNotContain(" AND ", q);
    }

    [Fact]
    public void BuildFtsMatchQuery_SplitsCjkRunsIntoTrigrams()
    {
        var q = MemorySearchService.BuildFtsMatchQuery("怎么配置antigravity的模型回退");
        Assert.Contains("\"antigravity\"", q);
        Assert.Contains("\"模型回\"", q);
        Assert.Contains("\"型回退\"", q);
        Assert.Contains("\"怎么配\"", q);
        Assert.DoesNotContain("\"的\"", q);
    }

    [Fact]
    public void BuildFtsMatchQuery_EmptyAndSyntaxSafe()
    {
        Assert.Equal("", MemorySearchService.BuildFtsMatchQuery("  ?! "));
        Assert.Equal("", MemorySearchService.BuildFtsMatchQuery("a b"));
        var q = MemorySearchService.BuildFtsMatchQuery("NEAR(\"x\" AND) OR* abc\"def");
        Assert.DoesNotContain("*", q);
        Assert.DoesNotContain("(", q);
        Assert.Equal(0, q.Count(c => c == '"') % 2); // balanced quotes
    }

    // ---------- fusion math ----------

    [Fact]
    public void Fuse_RewardsAgreementBetweenRankings()
    {
        var fused = HybridMemoryRanker.Fuse(new[] { 1, 2, 3 }, new[] { 3, 4, 1 }, 3);
        Assert.Equal(new[] { 1, 3 }, fused.Take(2).OrderBy(x => x).ToArray()); // in both lists
        Assert.Equal(3, fused.Count);
    }

    [Fact]
    public void Cosine_Basics()
    {
        Assert.Equal(1.0, HybridMemoryRanker.Cosine(new[] { 1f, 2f }, new[] { 2f, 4f }), 6);
        Assert.Equal(0.0, HybridMemoryRanker.Cosine(new[] { 1f, 0f }, new[] { 0f, 1f }), 6);
        Assert.Equal(0.0, HybridMemoryRanker.Cosine(new[] { 1f }, new[] { 1f, 2f }));
    }

    // ---------- cache ----------

    [Fact]
    public void EmbeddingCache_PersistsAndInvalidatesOnStampChange()
    {
        var path = Path.Combine(Path.GetTempPath(), $"emb-{Guid.NewGuid():N}.db");
        try
        {
            var cfg = Cfg(("Memory:Embedding:CachePath", path));
            var c1 = new EmbeddingCache(cfg);
            Assert.False(File.Exists(path)); // no I/O until used
            c1.Put(new[] { (7, 100L, new[] { 0.5f, -1f }) }, "m");
            var c2 = new EmbeddingCache(cfg); // fresh instance reads from disk
            Assert.True(c2.TryGet(7, "m", 100L, out var v));
            Assert.Equal(new[] { 0.5f, -1f }, v);
            Assert.False(c2.TryGet(7, "m", 101L, out _)); // memory edited → stale
            Assert.False(c2.TryGet(7, "other-model", 100L, out _));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    // ---------- end-to-end SearchAsync on a real trigram FTS table ----------

    private sealed class FakeEmbedder : IEmbeddingProvider
    {
        // 3-dim "topics": [deploy, cooking, music]
        public bool Enabled => true;
        public string ModelId => "fake";
        public int Calls;
        public Task<float[][]?> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<float[][]?>(texts.Select(t =>
            {
                t = t.ToLowerInvariant();
                return new[]
                {
                    t.Contains("ship") || t.Contains("release") || t.Contains("deploy") || t.Contains("上线") ? 1f : 0f,
                    t.Contains("recipe") || t.Contains("cook") ? 1f : 0f,
                    t.Contains("guitar") ? 1f : 0f,
                };
            }).ToArray());
        }
    }

    private static IConfiguration Cfg(params (string, string)[] kv) =>
        new ConfigurationBuilder().AddInMemoryCollection(kv.ToDictionary(x => x.Item1, x => (string?)x.Item2)).Build();

    private static (SqliteConnection, DbContextOptions<AppDbContext>) Db()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var opts = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(conn).Options;
        using var db = new AppDbContext(opts);
        db.Database.EnsureCreated();
        // Same SQL as Migrations/*_InitialCreate.cs (EnsureCreated does not run raw migration SQL).
        db.Database.ExecuteSqlRaw(@"CREATE VIRTUAL TABLE IF NOT EXISTS LongTermMemoriesFts USING fts5(Content, Tags, content='LongTermMemories', content_rowid='Id', tokenize='trigram');");
        db.Database.ExecuteSqlRaw(@"CREATE TRIGGER IF NOT EXISTS tbl_memories_ai AFTER INSERT ON LongTermMemories BEGIN INSERT INTO LongTermMemoriesFts(rowid, Content, Tags) VALUES (new.Id, new.Content, new.Tags); END;");
        db.Users.AddRange(new User { Id = 1, Username = "u1", PasswordHash = "h" }, new User { Id = 2, Username = "u2", PasswordHash = "h" });
        db.LongTermMemories.AddRange(
            new LongTermMemory { Id = 1, UserId = 1, Content = "antigravity model fallback uses AiSettings:AntigravityFallbackModels", Tags = "antigravity" },
            new LongTermMemory { Id = 2, UserId = 1, Content = "Our release checklist: run dotnet test, then ship via restart.sh", Tags = "ops" },
            new LongTermMemory { Id = 3, UserId = 1, Content = "Favourite pasta recipe with garlic", Tags = "food" },
            new LongTermMemory { Id = 4, UserId = 2, Content = "antigravity secret of another user", Tags = "antigravity" });
        db.SaveChanges();
        return (conn, opts);
    }

    [Fact]
    public async Task SearchAsync_NaturalLanguageQuestion_NowFindsMemory_AndIsolatesUsers()
    {
        var (conn, opts) = Db();
        using var _ = conn;
        using var db = new AppDbContext(opts);
        var svc = new MemorySearchService(db, null!);
        // Previously the cleaned prompt was an implicit AND of every word → 0 rows.
        var res = await svc.SearchAsync("how do I configure the antigravity model fallback?", userId: 1, maxResults: 1);
        Assert.Single(res);
        Assert.Equal(1, res[0].Id);
        Assert.DoesNotContain(res, m => m.UserId != 1);
    }

    [Fact]
    public async Task SearchAsync_Hybrid_SurfacesSemanticMatchWithNoKeywordOverlap()
    {
        var (conn, opts) = Db();
        using var _ = conn;
        var cachePath = Path.Combine(Path.GetTempPath(), $"emb-{Guid.NewGuid():N}.db");
        try
        {
            var cfg = Cfg(("Memory:Embedding:CachePath", cachePath));
            var embed = new FakeEmbedder();
            var cache = new EmbeddingCache(cfg);
            var sc = new ServiceCollection();
            sc.AddDbContext<AppDbContext>(o => o.UseSqlite(conn));
            using var sp = sc.BuildServiceProvider();
            var ranker = new HybridMemoryRanker(embed, cache, sp.GetRequiredService<IServiceScopeFactory>(), cfg, NullLogger<HybridMemoryRanker>.Instance);

            // Prime the cache synchronously (what background backfill does).
            using (var db0 = new AppDbContext(opts))
            {
                var rows = db0.LongTermMemories.AsNoTracking().ToList();
                var vecs = (await embed.EmbedAsync(rows.Select(r => r.Content).ToList()))!;
                cache.Put(rows.Select((r, i) => (r.Id, HybridMemoryRanker.Stamp(r.UpdatedAt), vecs[i])), "fake");
            }

            using var db = new AppDbContext(opts);
            var svc = new MemorySearchService(db, null!, ranker);
            // "deploy" / "上线" share no trigram with memory #2's text, only meaning.
            var res = await svc.SearchAsync("我们怎么上线 deploy?", userId: 1, maxResults: 1);
            Assert.Single(res);
            Assert.Equal(2, res[0].Id);

            // Keyword-only cannot find it: refined score is 0 (would be filtered out).
            var mem2 = db.LongTermMemories.AsNoTracking().Single(m => m.Id == 2);
            mem2.AccessCount = 0;
            Assert.Equal(0, MemorySearchService.CalculateRefinedScore(mem2, "我们怎么上线 deploy?"));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(cachePath); }
    }

    [Fact]
    public async Task RankAsync_DisabledOrEmptyCache_ReturnsNull_AndSchedulesBackfill()
    {
        var (conn, opts) = Db();
        using var _ = conn;
        var cachePath = Path.Combine(Path.GetTempPath(), $"emb-{Guid.NewGuid():N}.db");
        try
        {
            var cfg = Cfg(("Memory:Embedding:CachePath", cachePath));
            var embed = new FakeEmbedder();
            var cache = new EmbeddingCache(cfg);
            var sc = new ServiceCollection();
            sc.AddDbContext<AppDbContext>(o => o.UseSqlite(conn));
            using var sp = sc.BuildServiceProvider();
            var ranker = new HybridMemoryRanker(embed, cache, sp.GetRequiredService<IServiceScopeFactory>(), cfg, NullLogger<HybridMemoryRanker>.Instance);

            List<(int, DateTime)> stamps;
            using (var db0 = new AppDbContext(opts))
                stamps = db0.LongTermMemories.Where(m => m.UserId == 1).Select(m => new { m.Id, m.UpdatedAt }).AsEnumerable().Select(m => (m.Id, m.UpdatedAt)).ToList();

            Assert.Null(await ranker.RankAsync("deploy", 1, stamps, 10)); // nothing cached yet → keyword-only
            for (int i = 0; i < 50 && !cache.TryGet(2, "fake", HybridMemoryRanker.Stamp(stamps.First(s => s.Item1 == 2).Item2), out var _v); i++)
                await Task.Delay(50);
            var ranked = await ranker.RankAsync("deploy", 1, stamps, 10);
            Assert.NotNull(ranked);
            Assert.Equal(2, ranked![0]);
            Assert.DoesNotContain(4, ranked); // other user's memory never embedded for user 1
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(cachePath); }
    }
    [Fact]
    public async Task BackfillAllAsync_EmbedsEveryMissingMemory_ThenIsIdempotent()
    {
        var (conn, opts) = Db();
        using var _ = conn;
        var cachePath = Path.Combine(Path.GetTempPath(), $"emb-{Guid.NewGuid():N}.db");
        try
        {
            var cfg = Cfg(("Memory:Embedding:CachePath", cachePath), ("Memory:Embedding:BackfillBatch", "2"));
            var embed = new FakeEmbedder();
            var cache = new EmbeddingCache(cfg);
            var sc = new ServiceCollection();
            sc.AddDbContext<AppDbContext>(o => o.UseSqlite(conn));
            using var sp = sc.BuildServiceProvider();
            var ranker = new HybridMemoryRanker(embed, cache, sp.GetRequiredService<IServiceScopeFactory>(), cfg, NullLogger<HybridMemoryRanker>.Instance);

            Assert.Equal(4, await ranker.BackfillAllAsync()); // all users, batches of 2
            Assert.Equal(2, embed.Calls);
            using (var db = new AppDbContext(opts))
                foreach (var m in db.LongTermMemories.AsNoTracking().ToList())
                    Assert.True(cache.TryGet(m.Id, "fake", HybridMemoryRanker.Stamp(m.UpdatedAt), out var _v));
            Assert.Equal(0, await ranker.BackfillAllAsync());
            Assert.Equal(2, embed.Calls);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(cachePath); }
    }

    /// <summary>Runs against the real local embeddings server when it is up (tools/embedding-server); skips otherwise.</summary>
    [Fact]
    public async Task RealEmbeddingServer_EndToEnd_WhenAvailable()
    {
        const string baseUrl = "http://127.0.0.1:8091/v1";
        using (var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(2) })
        {
            try { (await probe.GetAsync(baseUrl + "/models")).EnsureSuccessStatusCode(); }
            catch { return; } // server not running → nothing to verify
        }
        var (conn, opts) = Db();
        using var _ = conn;
        var cachePath = Path.Combine(Path.GetTempPath(), $"emb-{Guid.NewGuid():N}.db");
        try
        {
            var cfg = Cfg(("Memory:Embedding:Enabled", "true"), ("Memory:Embedding:BaseUrl", baseUrl),
                ("Memory:Embedding:Model", "sentence-transformers/paraphrase-multilingual-MiniLM-L12-v2"),
                ("Memory:Embedding:CachePath", cachePath));
            var sc = new ServiceCollection();
            sc.AddDbContext<AppDbContext>(o => o.UseSqlite(conn));
            sc.AddHttpClient(OpenAiCompatibleEmbeddingProvider.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
            using var sp = sc.BuildServiceProvider();
            var embed = new OpenAiCompatibleEmbeddingProvider(sp.GetRequiredService<IHttpClientFactory>(), cfg, NullLogger<OpenAiCompatibleEmbeddingProvider>.Instance);
            var ranker = new HybridMemoryRanker(embed, new EmbeddingCache(cfg), sp.GetRequiredService<IServiceScopeFactory>(), cfg, NullLogger<HybridMemoryRanker>.Instance);

            Assert.Equal(4, await ranker.BackfillAllAsync());
            using var db = new AppDbContext(opts);
            var svc = new MemorySearchService(db, null!, ranker);
            // Paraphrase with no shared trigram with memory #3 ("Favourite pasta recipe with garlic").
            var res = await svc.SearchAsync("晚饭想做意大利面，有什么做法？", userId: 1, maxResults: 1);
            Assert.Single(res);
            Assert.Equal(3, res[0].Id);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(cachePath); }
    }
}
