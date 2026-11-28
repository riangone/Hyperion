using AiChatApp.Data;
using AiChatApp.Models;
using AiChatApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AiChatApp.Tests;

public class MemorySearchServiceTests
{
    [Fact]
    public void CleanFtsQuery_StripsSpecialCharacters_PreservesAlphanumericAndCJK()
    {
        var input = "Hello, World! 这是一个测试 検索クエリ *^%$#@";
        var cleaned = MemorySearchService.CleanFtsQuery(input);

        Assert.Contains("Hello", cleaned);
        Assert.Contains("World", cleaned);
        Assert.Contains("这是一个测试", cleaned);
        Assert.Contains("検索クエリ", cleaned);
        Assert.DoesNotContain("!", cleaned);
        Assert.DoesNotContain("*^%$#@", cleaned);
    }

    [Fact]
    public void CleanFtsQuery_EmptyOrWhitespace_ReturnsEmpty()
    {
        Assert.Equal("", MemorySearchService.CleanFtsQuery(""));
        Assert.Equal("", MemorySearchService.CleanFtsQuery("   \t\n  "));
    }

    [Fact]
    public void CalculateRefinedScore_TagMatch_YieldsHighScore()
    {
        var mem = new LongTermMemory
        {
            Content = "Some memory content about database configuration.",
            Tags = "database, postgres",
            RelevanceScore = 100,
            AccessCount = 5
        };

        var scoreWithTag = MemorySearchService.CalculateRefinedScore(mem, "how to configure database connection?");
        var scoreWithoutTag = MemorySearchService.CalculateRefinedScore(mem, "xyz uvw");

        Assert.True(scoreWithTag > scoreWithoutTag);
        Assert.True(scoreWithTag >= 80);
        Assert.Equal(5, scoreWithoutTag); // Only access count
    }

    [Fact]
    public void CalculateRefinedScore_ScalesWithRelevanceScoreAndCapsAccessCount()
    {
        var memHigh = new LongTermMemory
        {
            Content = "Test content",
            Tags = "test",
            RelevanceScore = 100,
            AccessCount = 100
        };

        var memLow = new LongTermMemory
        {
            Content = "Test content",
            Tags = "test",
            RelevanceScore = 50,
            AccessCount = 0
        };

        var scoreHigh = MemorySearchService.CalculateRefinedScore(memHigh, "test");
        var scoreLow = MemorySearchService.CalculateRefinedScore(memLow, "test");

        Assert.True(scoreHigh > scoreLow);
    }

    [Fact]
    public async Task SearchSkillsAsync_FiltersByUserAndKeywords()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        using var db = new AppDbContext(options);
        db.Database.EnsureCreated();

        // Seed users to satisfy FK
        db.Users.AddRange(
            new User { Id = 1, Username = "user1", PasswordHash = "hash" },
            new User { Id = 2, Username = "user2", PasswordHash = "hash" }
        );
        await db.SaveChangesAsync();

        // Seed skills for user 1 and user 2
        db.Skills.AddRange(
            new Skill
            {
                UserId = 1,
                Name = "C# Refactoring",
                IsEnabled = true,
                TriggerKeywords = "csharp, dotnet, refactor",
                Description = "Refactor C# code"
            },
            new Skill
            {
                UserId = 1,
                Name = "Python Scripting",
                IsEnabled = true,
                TriggerKeywords = "python, pandas",
                Description = "Write Python scripts"
            },
            new Skill
            {
                UserId = 1,
                Name = "Disabled Skill",
                IsEnabled = false,
                TriggerKeywords = "dotnet",
                Description = "Disabled"
            },
            new Skill
            {
                UserId = 2,
                Name = "User2 Only Skill",
                IsEnabled = true,
                TriggerKeywords = "dotnet",
                Description = "Other user"
            }
        );
        await db.SaveChangesAsync();

        var service = new MemorySearchService(db, null!);

        // User 1 searching with dotnet prompt
        var skills = await service.SearchSkillsAsync("Please help me refactor this dotnet application", userId: 1);

        Assert.Single(skills);
        Assert.Equal("C# Refactoring", skills[0].Name);
    }

    [Fact]
    public async Task SearchSkillsAsync_SkillWithoutKeywords_OnlyTriggersWhenBoundToAgentRole()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        using var db = new AppDbContext(options);
        db.Database.EnsureCreated();

        db.Users.Add(new User { Id = 1, Username = "user1", PasswordHash = "hash" });
        await db.SaveChangesAsync();

        db.Skills.AddRange(
            new Skill
            {
                UserId = 1,
                Name = "Generic Without Keywords",
                IsEnabled = true,
                TriggerKeywords = "",
                BoundAgentRole = null,
                Description = "General helper"
            },
            new Skill
            {
                UserId = 1,
                Name = "Architect Default Skill",
                IsEnabled = true,
                TriggerKeywords = "",
                BoundAgentRole = "Architect",
                Description = "Architect helper"
            }
        );
        await db.SaveChangesAsync();

        var service = new MemorySearchService(db, null!);

        // Without agentRole, unbound skill without keywords should not trigger
        var noRoleSkills = await service.SearchSkillsAsync("Any random query", userId: 1);
        Assert.Empty(noRoleSkills);

        // With role Architect, the bound skill triggers
        var architectSkills = await service.SearchSkillsAsync("Any random query", userId: 1, agentRole: "Architect");
        Assert.Single(architectSkills);
        Assert.Equal("Architect Default Skill", architectSkills[0].Name);

        // With other role, neither triggers
        var coderSkills = await service.SearchSkillsAsync("Any random query", userId: 1, agentRole: "Coder");
        Assert.Empty(coderSkills);
    }
}
