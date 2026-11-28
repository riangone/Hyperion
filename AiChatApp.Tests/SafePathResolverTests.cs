using AiChatApp.Services.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using AiChatApp.Data;

namespace AiChatApp.Tests;

public class SafePathResolverTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        // Use unique database name per test to avoid in-memory sharing issues
        var dbName = $"SafePathResolverTest_{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbName}")
            .Options;
        var db = new AppDbContext(options);
        db.Database.EnsureCreated();
        return db;
    }

    private static IConfiguration BuildConfig(string[] allowedRoots)
    {
        var dict = new Dictionary<string, string?>();
        for (int i = 0; i < allowedRoots.Length; i++)
            dict[$"FileManager:AllowedRoots:{i}"] = allowedRoots[i];
        return new ConfigurationBuilder().AddInMemoryCollection(dict!).Build();
    }

    [Fact]
    public void Resolve_WithNullRoot_ReturnsFirstAllowedRoot()
    {
        using var db = CreateInMemoryDb();
        var config = BuildConfig(new[] { "/home/ubuntu/ws" });
        var resolver = new SafePathResolver(config, db);

        var result = resolver.Resolve(null, "somefile.txt");

        Assert.NotNull(result);
        Assert.StartsWith("/home/ubuntu/ws/", result);
    }

    [Fact]
    public void Resolve_WithDisallowedRoot_ReturnsNull()
    {
        using var db = CreateInMemoryDb();
        var config = BuildConfig(new[] { "/home/ubuntu/ws" });
        var resolver = new SafePathResolver(config, db);

        var result = resolver.Resolve("/etc", "passwd");

        Assert.Null(result);
    }

    [Fact]
    public void Resolve_WithTraversalAttack_ReturnsNull()
    {
        using var db = CreateInMemoryDb();
        var config = BuildConfig(new[] { "/home/ubuntu/ws" });
        var resolver = new SafePathResolver(config, db);

        var result = resolver.Resolve("/home/ubuntu/ws", "../../etc/passwd");

        Assert.Null(result);
    }

    [Fact]
    public void Resolve_WithPrefixSimilarDirectory_ReturnsNull()
    {
        using var db = CreateInMemoryDb();
        var config = BuildConfig(new[] { "/home/ubuntu/ws" });
        var resolver = new SafePathResolver(config, db);

        // /home/ubuntu/ws-evil should NOT pass the /home/ubuntu/ws check
        var result = resolver.Resolve("/home/ubuntu/ws-evil", "file.txt");

        Assert.Null(result);
    }

    [Fact]
    public void Resolve_WithAllowedPath_ReturnsFullPath()
    {
        using var db = CreateInMemoryDb();
        var config = BuildConfig(new[] { "/home/ubuntu/ws" });
        var resolver = new SafePathResolver(config, db);

        var result = resolver.Resolve("/home/ubuntu/ws", "AiChatApp/appsettings.json");

        Assert.NotNull(result);
        Assert.Contains("AiChatApp", result);
    }

    [Fact]
    public void Resolve_WithAbsolutePathTraversal_ReturnsNull()
    {
        using var db = CreateInMemoryDb();
        var config = BuildConfig(new[] { "/home/ubuntu/ws" });
        var resolver = new SafePathResolver(config, db);

        var result = resolver.Resolve("/home/ubuntu/ws", "/etc/passwd");

        Assert.Null(result);
    }
}
