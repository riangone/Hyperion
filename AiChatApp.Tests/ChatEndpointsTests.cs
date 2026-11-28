using AiChatApp.Data;
using AiChatApp.Endpoints;
using AiChatApp.Extensions;
using AiChatApp.Models;
using AiChatApp.Services;
using AiChatApp.Services.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AiChatApp.Tests;

public class ChatEndpointsTests
{
    [Fact]
    public void ResolveProvider_ExplicitRequest_TakesPrecedence()
    {
        var session = new ChatSession { PreferredProvider = "claude" };

        var resolved = ChatEndpoints.ResolveProvider(
            session: session,
            requestedProvider: "codex",
            userDefaultProvider: "opencode",
            aiDefaultProvider: "gemini"
        );

        Assert.Equal("codex", resolved);
    }

    [Fact]
    public void ResolveProvider_EmptyRequest_UsesSessionPreferredProvider()
    {
        var session = new ChatSession { PreferredProvider = "claude" };

        var resolved = ChatEndpoints.ResolveProvider(
            session: session,
            requestedProvider: "",
            userDefaultProvider: "opencode",
            aiDefaultProvider: "gemini"
        );

        Assert.Equal("claude", resolved);
    }

    [Fact]
    public void ResolveProvider_NoSessionPreference_UsesUserDefault()
    {
        var session = new ChatSession { PreferredProvider = null };

        var resolved = ChatEndpoints.ResolveProvider(
            session: session,
            requestedProvider: "",
            userDefaultProvider: "opencode",
            aiDefaultProvider: "gemini"
        );

        Assert.Equal("opencode", resolved);
    }

    [Fact]
    public void ResolveProvider_NoUserDefault_UsesAiDefault()
    {
        var session = new ChatSession { PreferredProvider = null };

        var resolved = ChatEndpoints.ResolveProvider(
            session: session,
            requestedProvider: "",
            userDefaultProvider: "",
            aiDefaultProvider: "gemini"
        );

        Assert.Equal("gemini", resolved);
    }

    [Fact]
    public async Task GetOrCreateSessionAsync_NewSession_CreatesWithTruncatedTitle()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        using var db = new AppDbContext(options);
        db.Database.EnsureCreated();

        // Seed user to satisfy FK
        db.Users.Add(new User { Id = 1, Username = "admin", PasswordHash = "hash" });
        await db.SaveChangesAsync();

        var longPrompt = "This is a very long prompt that exceeds twenty characters in total length.";
        var session = await ChatEndpoints.GetOrCreateSessionAsync(
            db: db,
            ai: null,
            sessionId: null,
            projectId: null,
            userId: 1,
            requestedProvider: "codex",
            userDefaultProvider: "gemini",
            content: longPrompt
        );

        Assert.NotNull(session);
        Assert.True(session.Id > 0);
        Assert.Equal(1, session.UserId);
        Assert.Equal("codex", session.PreferredProvider);
        Assert.Equal(longPrompt[..20] + "...", session.Title);
    }

    [Fact]
    public async Task GetOrCreateSessionAsync_ExistingSessionBelongingToOtherUser_DoesNotAccessOtherUsersSession()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        using var db = new AppDbContext(options);
        db.Database.EnsureCreated();

        // Seed users
        db.Users.AddRange(
            new User { Id = 1, Username = "user1", PasswordHash = "hash" },
            new User { Id = 2, Username = "user2", PasswordHash = "hash" }
        );
        await db.SaveChangesAsync();

        // Seed a session for User 2
        var user2Session = new ChatSession
        {
            UserId = 2,
            Title = "User 2 Secret Session",
            PreferredProvider = "claude"
        };
        db.ChatSessions.Add(user2Session);
        await db.SaveChangesAsync();

        // User 1 requests user2's sessionId -> should NOT return User 2's session, but create a new one for User 1
        var session = await ChatEndpoints.GetOrCreateSessionAsync(
            db: db,
            ai: null,
            sessionId: user2Session.Id,
            projectId: null,
            userId: 1,
            requestedProvider: "gemini",
            userDefaultProvider: "gemini",
            content: "Hello"
        );

        Assert.NotEqual(user2Session.Id, session.Id);
        Assert.Equal(1, session.UserId);
        Assert.Equal("Hello", session.Title);
    }

    [Fact]
    public void ServiceExtensions_AddProjectServices_ResolvesCoreServicesAndReminderServiceUnconditionally()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "DataSource=:memory:",
                ["ProactiveSettings:Enabled"] = "false"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddProjectServices(config);
        using var sp = services.BuildServiceProvider();

        var hostedServices = sp.GetServices<IHostedService>().ToList();
        Assert.Contains(hostedServices, s => s is ReminderService);

        using var scope = sp.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AiService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<CliExecutorService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<OpenAiCompatibleProviderRegistry>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<WebPushService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<MemorySearchService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AssistantToolService>());

        var jobRegistry1 = sp.GetRequiredService<BackgroundChatJobRegistry>();
        var jobRegistry2 = scope.ServiceProvider.GetRequiredService<BackgroundChatJobRegistry>();
        Assert.NotNull(jobRegistry1);
        Assert.Same(jobRegistry1, jobRegistry2);
    }
}
