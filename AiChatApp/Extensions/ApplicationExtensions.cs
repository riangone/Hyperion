using AiChatApp.Data;
using AiChatApp.Models;
using AiChatApp.Services;
using Microsoft.EntityFrameworkCore;
using System.IO;

namespace AiChatApp.Extensions;
public static class ApplicationExtensions
{
    public static async Task InitializeDatabaseAsync(this WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // EF Core Migrations 基线自适应检测 (Baseline Detection)
        var connection = db.Database.GetDbConnection();
        var hasUsersTable = false;
        db.Database.OpenConnection();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='Users';";
            hasUsersTable = Convert.ToInt32(cmd.ExecuteScalar()) > 0;
        }
        
        if (hasUsersTable)
        {
            var hasMigrationTable = false;
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='__EFMigrationsHistory';";
                hasMigrationTable = Convert.ToInt32(cmd.ExecuteScalar()) > 0;
            }
        
            if (!hasMigrationTable)
            {
                // 1. 创建迁移历史表
                db.Database.ExecuteSqlRaw(
                    @"CREATE TABLE IF NOT EXISTS ""__EFMigrationsHistory"" (
                        ""MigrationId"" TEXT NOT NULL PRIMARY KEY,
                        ""ProductVersion"" TEXT NOT NULL
                    );");
                
                // 2. 插入基线迁移记录，使其被 EF 视作已应用
                db.Database.ExecuteSqlRaw(
                    @"INSERT INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"") 
                      VALUES ('20260706073813_InitialCreate', '9.0.0');");
            }
        }

        // 之后安全执行数据库迁移
        await db.Database.MigrateAsync();

        // Seed default admin user if not exists
        const string devDefaultPassword = "admin123";
        var existingAdmin = await db.Users.FirstOrDefaultAsync(u => u.Username == "admin");
        if (existingAdmin == null)
        {
            var adminPassword = Environment.GetEnvironmentVariable("ADMIN_INITIAL_PASSWORD");
            if (string.IsNullOrWhiteSpace(adminPassword))
            {
                if (app.Environment.IsDevelopment())
                {
                    adminPassword = devDefaultPassword;
                    app.Logger.LogWarning("Development: seeding admin with default password '{Password}'. Set ADMIN_INITIAL_PASSWORD to override.", devDefaultPassword);
                }
                else
                {
                    // 本番では既知の既定パスワードを使わない。ランダム生成して一度だけ出力する。
                    adminPassword = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(18));
                    app.Logger.LogWarning("ADMIN_INITIAL_PASSWORD not set. Generated one-time admin password: {Password}  (change it after first login)", adminPassword);
                }
            }
            var admin = new User { Username = "admin", PasswordHash = BCrypt.Net.BCrypt.HashPassword(adminPassword), DefaultProvider = "", IsAdmin = true };
            db.Users.Add(admin);
            await db.SaveChangesAsync();
        }
        else if (BCrypt.Net.BCrypt.Verify(devDefaultPassword, existingAdmin.PasswordHash))
        {
            var level = app.Environment.IsDevelopment() ? LogLevel.Warning : LogLevel.Critical;
            app.Logger.Log(level, "SECURITY: admin account still uses the default password '{Password}'. Change it immediately.", devDefaultPassword);
        }

        // Initialize FileSystemWatcher in a memory-safe static holding way
        AiPromptService.InitializeWatcher();
    }

    public static string GetRelativeTime(this DateTime dateTime)
    {
        var span = DateTime.UtcNow - dateTime;
        if (span.TotalMinutes < 1) return "just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m ago";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
        if (span.TotalDays < 7) return $"{(int)span.TotalDays}d ago";
        return dateTime.ToString("MMM dd");
    }
}
