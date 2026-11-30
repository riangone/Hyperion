using System.Text.RegularExpressions;
using Hyperion.Data;
using Hyperion.Extensions;
using Hyperion.Models;
using Hyperion.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Hyperion.Tests;

public class EmailTwoFactorServiceTests
{
    private sealed class FakeEmailSender : IEmailSender
    {
        public bool IsConfigured => true;
        public List<(string To, string Subject, string Body)> Sent { get; } = new();

        public Task SendAsync(string toEmail, string subject, string body, CancellationToken ct = default)
        {
            Sent.Add((toEmail, subject, body));
            return Task.CompletedTask;
        }

        public string ExtractLastCode()
        {
            var body = Sent.Last().Body;
            var match = Regex.Match(body, @"\b(\d{6})\b");
            Assert.True(match.Success, $"Expected 6-digit code in email body: {body}");
            return match.Groups[1].Value;
        }
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    [Fact]
    public async Task CreateAndVerifyChallenge_SucceedsOnceAndPreventsReplay()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var sender = new FakeEmailSender();
        var service = new EmailTwoFactorService(cache, sender);
        var user = new User { Id = 42, Username = "alice", Email = "alice@example.com", TwoFactorEnabled = true };

        var challenge = await service.CreateChallengeAsync(user);
        Assert.Equal("a***@example.com", challenge.MaskedEmail);
        Assert.Single(sender.Sent);

        var code = sender.ExtractLastCode();
        var ok = service.VerifyChallenge(challenge.ChallengeId, code);
        Assert.True(ok.Success);
        Assert.Equal(42, ok.UserId);

        // Replay must fail
        var replay = service.VerifyChallenge(challenge.ChallengeId, code);
        Assert.False(replay.Success);
    }

    [Fact]
    public async Task VerifyChallenge_LocksOutAfterMaxFailedAttempts()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var sender = new FakeEmailSender();
        var service = new EmailTwoFactorService(cache, sender);
        var user = new User { Id = 7, Username = "bob", Email = "bob@example.com", TwoFactorEnabled = true };

        var challenge = await service.CreateChallengeAsync(user);
        var realCode = sender.ExtractLastCode();
        var wrongCode = realCode == "000000" ? "111111" : "000000";

        for (int i = 0; i < EmailTwoFactorService.MaxFailedAttempts; i++)
        {
            var res = service.VerifyChallenge(challenge.ChallengeId, wrongCode);
            Assert.False(res.Success);
        }

        // Even real code must now fail because challenge was invalidated
        var afterLockout = service.VerifyChallenge(challenge.ChallengeId, realCode);
        Assert.False(afterLockout.Success);
    }

    [Fact]
    public async Task ResendChallenge_EnforcesCooldownThenIssuesNewCode()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var sender = new FakeEmailSender();
        var time = new MutableTimeProvider();
        var service = new EmailTwoFactorService(cache, sender, time);
        var user = new User { Id = 9, Username = "carol", Email = "carol@example.com", TwoFactorEnabled = true };

        var challenge = await service.CreateChallengeAsync(user);

        // Immediate resend blocked by cooldown
        var blocked = await service.ResendChallengeAsync(challenge.ChallengeId, user.Username);
        Assert.False(blocked.Success);
        Assert.True(blocked.RetryAfterSeconds > 0);

        // Advance past cooldown
        time.Advance(EmailTwoFactorService.ResendCooldown + TimeSpan.FromSeconds(1));
        var resent = await service.ResendChallengeAsync(challenge.ChallengeId, user.Username);
        Assert.True(resent.Success);
        Assert.Equal(2, sender.Sent.Count);

        var newCode = sender.ExtractLastCode();
        var verified = service.VerifyChallenge(challenge.ChallengeId, newCode);
        Assert.True(verified.Success);
        Assert.Equal(9, verified.UserId);
    }

    [Fact]
    public async Task CreateChallenge_ThrowsWhenEmailMissing()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var sender = new FakeEmailSender();
        var service = new EmailTwoFactorService(cache, sender);
        var user = new User { Id = 1, Username = "noemail", Email = "", TwoFactorEnabled = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateChallengeAsync(user));
    }

    [Fact]
    public void ServiceExtensions_ResolvesEmailSenderAndTwoFactorService()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "DataSource=:memory:",
                ["Email:SmtpHost"] = "smtp.example.com",
                ["Email:FromAddress"] = "noreply@example.com"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddProjectServices(config);

        using var sp = services.BuildServiceProvider();
        var sender = sp.GetRequiredService<IEmailSender>();
        var twoFactor = sp.GetRequiredService<EmailTwoFactorService>();

        Assert.True(sender.IsConfigured);
        Assert.True(twoFactor.IsEmailConfigured);
    }

    [Fact]
    public async Task Migration_AppliesTwoFactorEnabledColumnAndPersistsEmail()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync();

        var user = new User
        {
            Username = "admin",
            PasswordHash = "hash",
            Email = "admin@example.com",
            TwoFactorEnabled = true
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var loaded = await db.Users.AsNoTracking().FirstAsync(u => u.Username == "admin");
        Assert.Equal("admin@example.com", loaded.Email);
        Assert.True(loaded.TwoFactorEnabled);
    }
}
