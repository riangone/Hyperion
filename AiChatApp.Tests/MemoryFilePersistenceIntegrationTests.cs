using System.Text.Json;
using AiChatApp.Data;
using AiChatApp.Models;
using AiChatApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiChatApp.Tests;

public class MemoryFilePersistenceIntegrationTests : IDisposable
{
    private readonly string _tempMemoryDir;
    private readonly ServiceProvider _sp;
    private readonly AppDbContext _db;
    private readonly MemoryFileService _fileService;
    private readonly SqliteConnection _connection;

    public MemoryFilePersistenceIntegrationTests()
    {
        _tempMemoryDir = Path.Combine(Path.GetTempPath(), "memptest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempMemoryDir);

        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(opts => opts.UseSqlite(_connection));

        var inMemoryConfig = new Dictionary<string, string?>
        {
            ["MemoryDir"] = _tempMemoryDir
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(inMemoryConfig).Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<MemoryFileService>();
        services.AddLogging();

        _sp = services.BuildServiceProvider();

        _db = _sp.GetRequiredService<AppDbContext>();
        _db.Database.EnsureCreated();

        _db.Users.Add(new User { Id = 1, Username = "admin", PasswordHash = "hash" });
        _db.SaveChanges();

        _fileService = _sp.GetRequiredService<MemoryFileService>();
    }

    public void Dispose()
    {
        _connection.Dispose();
        _sp.Dispose();
        try
        {
            if (Directory.Exists(_tempMemoryDir))
            {
                Directory.Delete(_tempMemoryDir, true);
            }
        }
        catch { }
    }

    [Fact]
    public async Task SaveMemoryTool_WritesPhysicalMarkdownFile_AndAssignsSourceFile()
    {
        var toolService = new AssistantToolService(_db, NullLogger<AssistantToolService>.Instance, _fileService);

        var args = JsonDocument.Parse("{\"content\": \"Antigravity architecture test\", \"tags\": \"test_tag,arch\"}").RootElement;
        
        // Execute tool call via reflection or via ProcessResponse / internal methods
        // Since ExtractAndStrip doesn't execute tools, we test via SaveMemoryAsync invocation through ExecuteToolCalls or private invocation
        var responseText = "<tool_call>{\"name\": \"save_memory\", \"args\": {\"content\": \"Antigravity architecture test\", \"tags\": \"test_tag,arch\"}}</tool_call>";
        var (_, toolCalls) = toolService.ExtractAndStrip(responseText);
        Assert.Single(toolCalls);

        // Call the internal or private logic via reflection or test directly
        var method = typeof(AssistantToolService).GetMethod("SaveMemoryAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(method);

        var task = (Task<ToolCallResult>)method.Invoke(toolService, new object[] { args, 1 })!;
        var result = await task;

        Assert.True(result.Success);

        // Check database
        var memInDb = await _db.LongTermMemories.FirstOrDefaultAsync(m => m.UserId == 1);
        Assert.NotNull(memInDb);
        Assert.False(string.IsNullOrEmpty(memInDb.SourceFile));
        Assert.Contains("Antigravity architecture test", memInDb.Content);

        // Check file exists in user_1 directory
        var userDir = Path.Combine(_tempMemoryDir, "user_1");
        var filePath = Path.Combine(userDir, memInDb.SourceFile);
        Assert.True(File.Exists(filePath));
        var fileContent = await File.ReadAllTextAsync(filePath);
        Assert.Contains("Antigravity architecture test", fileContent);
        Assert.Contains("tags: test_tag,arch", fileContent);
    }

    [Fact]
    public async Task PromoteToLongTermAsync_WritesPhysicalMarkdownFiles_WhenFileServiceProvided()
    {
        var session = new ChatSession { Id = 10, UserId = 1, Title = "Session 10" };
        _db.ChatSessions.Add(session);
        _db.SessionMemories.Add(new SessionMemory
        {
            ChatSessionId = 10,
            Key = "framework_choice",
            Value = "User selected ASP.NET Core 10 for performance",
            AgentName = "Architect",
            IsPromoted = false
        });
        await _db.SaveChangesAsync();

        var sessionMemoryService = new SessionMemoryService(_db, _fileService);
        await sessionMemoryService.PromoteToLongTermAsync(10, 1);

        var memInDb = await _db.LongTermMemories.FirstOrDefaultAsync(m => m.UserId == 1 && m.Content.Contains("framework_choice"));
        Assert.NotNull(memInDb);
        Assert.False(string.IsNullOrEmpty(memInDb.SourceFile));

        var userDir = Path.Combine(_tempMemoryDir, "user_1");
        var filePath = Path.Combine(userDir, memInDb.SourceFile);
        Assert.True(File.Exists(filePath));
        var content = await File.ReadAllTextAsync(filePath);
        Assert.Contains("ASP.NET Core 10", content);
    }
}
