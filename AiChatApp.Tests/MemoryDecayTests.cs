using AiChatApp.Data;
using AiChatApp.Models;
using AiChatApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AiChatApp.Tests;

public class MemoryDecayTests
{
    private static readonly DateTime T0 = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ApplyDecay_DoesNotRechargeSameDaysOnRepeatedRuns()
    {
        var m = new LongTermMemory { RelevanceScore = 100, LastAccessedAt = T0 };
        var now = T0.AddDays(5);

        Assert.True(MemoryConsolidationService.ApplyDecay(m, now));
        Assert.Equal(90, m.RelevanceScore);
        for (int i = 0; i < 10; i++) Assert.False(MemoryConsolidationService.ApplyDecay(m, now.AddHours(i)));
        Assert.Equal(90, m.RelevanceScore);

        // Next day charges only the new day.
        Assert.True(MemoryConsolidationService.ApplyDecay(m, now.AddDays(1)));
        Assert.Equal(88, m.RelevanceScore);
    }

    [Fact]
    public void ApplyDecay_CarriesFractionalRemainder()
    {
        var m = new LongTermMemory { RelevanceScore = 100, LastAccessedAt = T0 };
        MemoryConsolidationService.ApplyDecay(m, T0.AddDays(1.4)); // 2 points, checkpoint at +1d
        Assert.Equal(98, m.RelevanceScore);
        Assert.Equal(T0.AddDays(1), m.LastDecayedAt);
        MemoryConsolidationService.ApplyDecay(m, T0.AddDays(2.6)); // 1.6d since checkpoint -> 3 points
        Assert.Equal(95, m.RelevanceScore);
    }

    [Fact]
    public void ApplyDecay_RecentAccessResetsAnchor()
    {
        var m = new LongTermMemory { RelevanceScore = 50, LastAccessedAt = T0.AddDays(9), LastDecayedAt = T0.AddDays(3) };
        Assert.False(MemoryConsolidationService.ApplyDecay(m, T0.AddDays(9.5)));
        Assert.Equal(50, m.RelevanceScore);
    }

    [Fact]
    public async Task FileRoundTrip_KeepsDecayCheckpoint_AndDbAccessIsNotRolledBack()
    {
        using var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(conn));
        var sp = services.BuildServiceProvider();
        int userId;
        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Database.EnsureCreated();
            var u = new User { Username = "u", PasswordHash = "x" };
            db.Users.Add(u);
            db.SaveChanges();
            userId = u.Id;
        }

        var dir = Path.Combine(Path.GetTempPath(), "memdecay_" + Guid.NewGuid().ToString("N"));
        try
        {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["MemoryDir"] = dir }).Build();
            var fs = new MemoryFileService(cfg, sp);
            var mem = new LongTermMemory { UserId = userId, Content = "fact", Tags = "t", Relations = null, LastAccessedAt = T0, LastDecayedAt = T0.AddDays(2) };
            await fs.WriteAsync(mem);

            var parsed = await fs.ParseFileAsync(Path.Combine(dir, $"user_{userId}", mem.SourceFile!));
            Assert.NotNull(parsed);
            Assert.Equal(T0.AddDays(2), parsed!.LastDecayedAt);
            Assert.Null(parsed.Relations); // empty "relations:" must not swallow the next line

            // Recall bumps access in the DB only.
            var recalled = T0.AddDays(7);
            using (var scope = sp.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var row = await db.LongTermMemories.SingleAsync(m => m.SourceFile == mem.SourceFile);
                row.LastAccessedAt = recalled;
                row.AccessCount = 5;
                await db.SaveChangesAsync();
            }

            var stats = await fs.GetDbAccessStatsAsync(userId);
            Assert.Equal(recalled, stats[mem.SourceFile!].LastAccessedAt);

            // Writing the stale file copy back must not roll the DB access time/count back.
            await fs.WriteAsync(mem);
            using (var scope = sp.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var row = await db.LongTermMemories.SingleAsync(m => m.SourceFile == mem.SourceFile);
                Assert.Equal(recalled, row.LastAccessedAt);
                Assert.Equal(5, row.AccessCount);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
