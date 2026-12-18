using System.Threading.RateLimiting;
using Hyperion.Extensions;
using Hyperion.Endpoints;
using Hyperion.Services;

var builder = WebApplication.CreateBuilder(args);

// 機密（VAPID 秘密鍵など）はリポジトリに含めない appsettings.Local.json に置く
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MinResponseDataRate = null;
    options.Limits.MinRequestBodyDataRate = null;
});

// Add Services
builder.Services.AddProjectServices(builder.Configuration);

// Caddy 経由のため RemoteIpAddress は常に 127.0.0.1 になる。X-Forwarded-For から実クライアント IP を復元する。
// 既定の信頼プロキシはループバックのみなので、外部から直接偽装ヘッダーを送られても採用されない。
builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor;
});

// Rate limiting for login brute-force protection
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: ip,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            });
    });
});

var app = builder.Build();

// 停止時：実行中の CLI を止め、進行中の回答を「中断」注記付きで保存し終えるまで待つ（ShutdownCoordinator）
var shutdownCoordinator = app.Services.GetRequiredService<Hyperion.Services.Infrastructure.ShutdownCoordinator>();
app.Lifetime.ApplicationStopping.Register(() =>
{
    var pending = shutdownCoordinator.ActiveReplies;
    var drained = shutdownCoordinator.SignalShutdownAndWait(TimeSpan.FromSeconds(app.Configuration.GetValue("Restart:DrainSeconds", 20)));
    if (pending > 0)
        app.Logger.LogWarning("Shutdown: {Pending} reply(ies) were in progress; saved as interrupted: {Drained}", pending, drained);
});

// Configure Middleware
app.UseForwardedHeaders(); // レート制限より前に実 IP を設定する
app.UseMiddleware<Hyperion.Middleware.OriginCsrfMiddleware>(); // 全写系リクエストの同一オリジン検証（CSRF）
app.UseAntiforgery();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        var path = ctx.File.Name;
        if (path.EndsWith(".html") || path == "sw.js" || path == "manifest.json" || path == "push-notifications.js")
        {
            ctx.Context.Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
            ctx.Context.Response.Headers["Pragma"] = "no-cache";
        }
        else if (path.EndsWith(".js") || path.EndsWith(".css"))
        {
            ctx.Context.Response.Headers["Cache-Control"] = "public, max-age=3600";
        }
    }
});

// Initialize Database and Pipelines
await app.InitializeDatabaseAsync();
using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<MemoryFileService>();
}

// Health Checks
app.MapGet("/health", async (Hyperion.Data.AppDbContext db) =>
{
    var ok = await db.Database.CanConnectAsync();
    return ok ? Results.Ok("Healthy") : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous();

app.MapGet("/api/health", async (Hyperion.Data.AppDbContext db) =>
{
    var ok = await db.Database.CanConnectAsync();
    return Results.Json(new
    {
        status = ok ? "healthy" : "unhealthy",
        database = ok ? "connected" : "disconnected",
        timestamp = DateTime.UtcNow
    }, statusCode: ok ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous();

// Map Endpoints
app.MapAuthEndpoints();
app.MapChatEndpoints();
app.MapMemoryEndpoints();
app.MapSkillEndpoints();
app.MapCliEndpoints();
app.MapProjectEndpoints();
app.MapInputHistoryEndpoints();
app.MapTodoEndpoints();
app.MapNotesEndpoints();
app.MapFileManagerEndpoints();
app.MapNotificationEndpoints();
app.MapAttachmentEndpoints();
app.MapGitEndpoints();

app.Run();
