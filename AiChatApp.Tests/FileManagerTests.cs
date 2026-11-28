using System.IO.Compression;
using AiChatApp.Data;
using AiChatApp.Services.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AiChatApp.Tests;

public class FileManagerTests
{
    private static AppDbContext CreateInMemoryDb()
    {
        var dbName = $"FileManagerTest_{Guid.NewGuid():N}";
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
    public void ZipDirectory_CreatesValidZipArchiveWithCorrectContents()
    {
        // 1. Arrange a temporary directory with some nested structure
        var tempSourceDir = Path.Combine(Path.GetTempPath(), $"FileManagerTest_Dir_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempSourceDir);
        var subDir = Path.Combine(tempSourceDir, "subfolder");
        Directory.CreateDirectory(subDir);

        File.WriteAllText(Path.Combine(tempSourceDir, "hello.txt"), "Hello World from root");
        File.WriteAllText(Path.Combine(subDir, "nested.json"), "{\"status\": \"ok\"}");

        var tempZipPath = Path.Combine(Path.GetTempPath(), $"FileManagerTest_Zip_{Guid.NewGuid():N}.zip");

        try
        {
            // 2. Act: Create ZIP
            ZipFile.CreateFromDirectory(tempSourceDir, tempZipPath, CompressionLevel.Fastest, includeBaseDirectory: false);

            Assert.True(File.Exists(tempZipPath));
            var zipInfo = new FileInfo(tempZipPath);
            Assert.True(zipInfo.Length > 0);

            // 3. Assert: Extract and verify contents
            var extractDir = Path.Combine(Path.GetTempPath(), $"FileManagerTest_Extract_{Guid.NewGuid():N}");
            Directory.CreateDirectory(extractDir);
            try
            {
                ZipFile.ExtractToDirectory(tempZipPath, extractDir);

                var extractedFile1 = Path.Combine(extractDir, "hello.txt");
                var extractedFile2 = Path.Combine(extractDir, "subfolder", "nested.json");

                Assert.True(File.Exists(extractedFile1));
                Assert.True(File.Exists(extractedFile2));
                Assert.Equal("Hello World from root", File.ReadAllText(extractedFile1));
                Assert.Equal("{\"status\": \"ok\"}", File.ReadAllText(extractedFile2));
            }
            finally
            {
                if (Directory.Exists(extractDir))
                    Directory.Delete(extractDir, true);
            }
        }
        finally
        {
            if (File.Exists(tempZipPath))
                File.Delete(tempZipPath);
            if (Directory.Exists(tempSourceDir))
                Directory.Delete(tempSourceDir, true);
        }
    }

    [Fact]
    public void SafePathResolver_BlocksDirectoryTraversalOutsideAllowedRoots()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"FileManagerSafeDir_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            using var db = CreateInMemoryDb();
            var config = BuildConfig(new[] { tempDir });
            var resolver = new SafePathResolver(config, db);

            // Access inside root is allowed
            var allowedPath = resolver.Resolve(tempDir, "sub/file.txt");
            Assert.NotNull(allowedPath);

            // Traversal outside root is rejected
            var forbiddenPath = resolver.Resolve(tempDir, "../../../etc/passwd");
            Assert.Null(forbiddenPath);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }
}
