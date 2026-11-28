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

public class MemoryDedupTests
{
    private const string Fact = "AiChatApp runs under the ubuntu user as systemd unit aichatapp.service and invokes opencode run for every request.";

    [Fact]
    public void NearDuplicate_CatchesRephrasedAndTruncatedCopies()
    {
        Assert.True(MemorySimilarity.IsNearDuplicate(Fact, Fact + " "));
        Assert.True(MemorySimilarity.IsNearDuplicate(Fact, Fact.Replace("for every request", "for each request")));
        Assert.True(MemorySimilarity.IsNearDuplicate(Fact, Fact[..90])); // truncated copy is subsumed
        Assert.True(MemorySimilarity.IsNearDuplicate("用户偏好使用简体中文回答技术问题，并且喜欢先看代码再看解释。", "用户偏好使用简体中文回答技术问题，喜欢先看代码再看解释。"));
    }

    [Fact]
    public void NearDuplicate_KeepsDistinctFacts()
    {
        Assert.False(MemorySimilarity.IsNearDuplicate(Fact, "The production database lives at /home/ubuntu/data/aichatapp/chat.db outside the repo."));
        // A short name contained in a long text is not a duplicate (containment floor).
        Assert.False(MemorySimilarity.IsNearDuplicate("AiChatApp", Fact));
    }

    [Fact]
    public void Diversify_FillsSlotsWithDistinctFacts()
    {
        var ranked = new[] { Fact, Fact, Fact + "!", "Backups run daily at 03:30 via cron to ~/backups/aichatapp.", Fact[..100], "User prefers concise answers with code first." };
        var picked = MemorySimilarity.Diversify(ranked, s => s, 5);
        Assert.Equal(3, picked.Count);
        Assert.Equal(Fact, picked[0]);
    }

    [Fact]
    public void Cluster_GroupsOnlyDuplicates()
    {
        var clusters = MemorySimilarity.Cluster(new string?[] { Fact, "unrelated fact about backups at 03:30 every day", Fact + " ok" });
        var c = Assert.Single(clusters);
        Assert.Equal(new[] { 0, 2 }, c.OrderBy(i => i));
    }

    [Theory]
    [InlineData("please rewrite this function", "write", false)]
    [InlineData("it overwrites the file", "write", false)]
    [InlineData("Write a short story", "write", true)]
    [InlineData("can you write: a poem", "write", true)]
    [InlineData("この文章を直して", "文章", true)]
    [InlineData("refactor this", "refactor", true)]
    public void SkillKeyword_UsesWordBoundariesForAscii(string text, string kw, bool expected)
        => Assert.Equal(expected, MemorySearchService.KeywordMatches(text, kw));

    [Fact]
    public void RetrievalQuery_UsesMessageAlone_WhenLongEnough()
    {
        var msg = new string('x', AiPromptService.ShortPromptChars);
        Assert.Equal(msg, AiPromptService.BuildRetrievalQuery(msg, "[会話履歴]:\nUser: old stuff\nUser: " + msg));
    }

    [Fact]
    public void RetrievalQuery_AddsRecentContextTail_ForShortFollowUps()
    {
        var full = "[会話履歴]:\n" + new string('a', 2000) + "\nAssistant: token saving plan with MMR\nUser: do all";
        var q = AiPromptService.BuildRetrievalQuery("do all", full);
        Assert.StartsWith("do all\n", q);
        Assert.Contains("token saving plan with MMR", q);
        Assert.DoesNotContain("User: do all", q);
        Assert.True(q.Length <= "do all\n".Length + AiPromptService.RetrievalContextChars);
    }

    [Fact]
    public void FormatHistory_BudgetDropsOldestTurns_KeepsNewestTwo()
    {
        var msgs = Enumerable.Range(1, 6).Select(i => new Message { Id = i, IsAi = i % 2 == 0, Content = $"turn{i} " + new string('z', 100) }).ToList();
        var (h, _) = ConversationCompactionService.FormatHistory(null, msgs, "next", 2000, budgetChars: 250);
        Assert.DoesNotContain("turn1 ", h);
        Assert.Contains("turn5 ", h);
        Assert.Contains("turn6 ", h);
        var (tiny, _) = ConversationCompactionService.FormatHistory(null, msgs, "next", 2000, budgetChars: 10);
        Assert.Contains("turn5 ", tiny); // never below the newest two
    }

    [Fact]
    public void Budget_ProviderOverrideFallsBackToGlobal()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AiSettings:ContextCompaction:TriggerChars"] = "9000",
            ["AiSettings:ContextCompaction:HistoryLimit"] = "16",
            ["AiSettings:ContextCompaction:Providers:lmstudio:TriggerChars"] = "4000",
        }).Build();
        var svc = new ConversationCompactionService(null!, null!, cfg, NullLogger<ConversationCompactionService>.Instance);
        Assert.Equal(4000, svc.Budget("LMStudio").TriggerChars);
        Assert.Equal(16, svc.Budget("lmstudio").HistoryLimit);
        Assert.Equal(9000, svc.Budget("claude").TriggerChars);
        Assert.Equal(9000, svc.Budget(null).TriggerChars);
    }

    [Fact]
    public async Task Reconcile_RemovesBugCopies_LinksFiles_KeepsDbOnlyMemories()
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
            // 4 copies of a file-backed fact (one per restart under the old bug), one stale row for a deleted file,
            // one DB-only memory, and one exact duplicate of that DB-only memory.
            for (int i = 0; i < 4; i++) db.LongTermMemories.Add(new LongTermMemory { UserId = userId, Content = "file fact A", Tags = "a", AccessCount = i });
            db.LongTermMemories.Add(new LongTermMemory { UserId = userId, Content = "gone", Tags = "g", SourceFile = "mem_gone.md" });
            db.LongTermMemories.Add(new LongTermMemory { UserId = userId, Content = "db only fact", Tags = "d" });
            db.LongTermMemories.Add(new LongTermMemory { UserId = userId, Content = "db only fact", Tags = "d" });
            db.SaveChanges();
        }

        var dir = Path.Combine(Path.GetTempPath(), "memtest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["MemoryDir"] = dir }).Build();
            var fs = new MemoryFileService(cfg, sp);
            var files = new List<LongTermMemory>
            {
                new() { UserId = userId, Content = "file fact A", Tags = "a,b", SourceFile = "mem_a.md" },
                new() { UserId = userId, Content = "file fact B", Tags = "b", SourceFile = "mem_b.md" },
            };

            var r = await fs.ReconcileDbAsync(userId, files);
            Assert.Equal(1, r.Linked);
            Assert.Equal(1, r.Inserted);
            Assert.Equal(1, r.Updated); // tags changed on the linked row
            Assert.Equal(4, r.RemovedExactDuplicates); // 3 extra copies of A + 1 copy of the DB-only fact
            Assert.Equal(1, r.RemovedOrphans);

            using (var scope = sp.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var rows = await db.LongTermMemories.Where(m => m.UserId == userId).ToListAsync();
                Assert.Equal(3, rows.Count);
                Assert.Equal("a,b", rows.Single(m => m.SourceFile == "mem_a.md").Tags);
                Assert.Equal(3, rows.Single(m => m.SourceFile == "mem_a.md").AccessCount); // most-used copy adopted
                Assert.Single(rows, m => m.SourceFile == "mem_b.md");
                Assert.Single(rows, m => m.SourceFile == null && m.Content == "db only fact");
            }

            // Idempotent.
            var again = await fs.ReconcileDbAsync(userId, files);
            Assert.Equal(new MemoryFileService.ReconcileResult(0, 0, 0, 0, 0), again);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
