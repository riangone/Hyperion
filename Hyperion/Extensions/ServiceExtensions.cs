using Microsoft.AspNetCore.DataProtection;
using Hyperion.Data;
using Hyperion.Options;
using Hyperion.Services;
using Hyperion.Services.Infrastructure;
using Hyperion.Services.Infrastructure.Adapters;
using Hyperion.Services.Infrastructure.Parsing;
using Hyperion.Services.Memory;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Hyperion.Extensions;

public static class ServiceExtensions
{
    public static IServiceCollection AddProjectServices(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");

        services.AddDbContext<AppDbContext>(options =>
            options.UseSqlite(connectionString)
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

        services.Configure<CliSettings>(configuration.GetSection(CliSettings.SectionName));
        services.Configure<AiSettings>(configuration.GetSection(AiSettings.SectionName));
        services.Configure<EmailSettings>(configuration.GetSection(EmailSettings.SectionName));

        services.AddMemoryCache();
        services.AddSingleton<IBackgroundTaskTracker, BackgroundTaskTracker>();
        services.AddSingleton<InFlightChatRegistry>();
        services.AddSingleton<BackgroundChatJobRegistry>();
        services.AddSingleton<ShutdownCoordinator>();
        services.AddHostedService<DeferredRestartService>();
        services.AddSingleton<ICliOutputParser, ClaudeCliOutputParser>();
        services.AddSingleton<ICliOutputParser, OpencodeCliOutputParser>();
        services.AddSingleton<ICliOutputParser, DshCliOutputParser>();
        services.AddSingleton<ICliOutputParser, GeminiCliOutputParser>();
        services.AddSingleton<ICliOutputParser, GenericFallbackCliOutputParser>();

        services.AddSingleton<IProviderAdapter, CodexProviderAdapter>();
        services.AddSingleton<IProviderAdapter, OpenCodeProviderAdapter>();
        services.AddSingleton<IProviderAdapter, DshProviderAdapter>();
        services.AddSingleton<IProviderAdapter, ClaudeProviderAdapter>();
        services.AddSingleton<IProviderAdapter, CopilotProviderAdapter>();
        services.AddSingleton<IProviderAdapter, AntigravityProviderAdapter>();
        services.AddSingleton<IProviderAdapter, GenericFallbackProviderAdapter>();

        services.AddSingleton<CliQuotaService>();
        services.AddSingleton<AntigravityModelRegistry>();
        // Real executor is wrapped by ResilientCliExecutor (health tracking + provider fallback).
        services.AddSingleton<CliExecutorService>();
        services.AddSingleton<ProviderHealthService>(sp => new ProviderHealthService(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<ICliExecutor>(sp => new ResilientCliExecutor(
            sp.GetRequiredService<CliExecutorService>(),
            sp.GetRequiredService<ProviderHealthService>(),
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<ILogger<ResilientCliExecutor>>(),
            sp.GetRequiredService<ShutdownCoordinator>()));
        services.AddHostedService<ProviderHealthProbeService>();
        services.AddSingleton<ConversationCompactionService>();
        services.AddSingleton<MemoryFileService>();
        services.AddHttpClient(OpenAiCompatibleEmbeddingProvider.HttpClientName, c =>
            c.Timeout = TimeSpan.FromSeconds(configuration.GetValue("Memory:Embedding:TimeoutSeconds", 15)));
        services.AddSingleton<IEmbeddingProvider, OpenAiCompatibleEmbeddingProvider>();
        services.AddSingleton<EmbeddingCache>();
        services.AddSingleton<HybridMemoryRanker>();
        services.AddHostedService<EmbeddingWarmupService>();
        services.AddScoped<MemorySearchService>();
        services.AddScoped<MemoryConsolidationService>(); // fire-and-forget用にScopedのまま
        services.AddScoped<ProjectService>();
        services.AddSingleton<GitWorktreeService>();
        services.AddScoped<SessionMemoryService>();
        services.AddSingleton<SkillManagerService>();
        services.AddScoped<AiPromptService>();
        services.AddScoped<AiResponseProcessor>();
        services.AddScoped<AiService>();
        services.AddScoped<SafePathResolver>();
        services.AddScoped<AssistantToolService>();
        services.AddScoped<AttachmentService>();
        services.AddScoped<PasskeyService>();
        services.AddSingleton<IEmailSender, SmtpEmailSender>();
        services.AddSingleton<EmailTwoFactorService>();
        services.AddHttpClient("WebPush", c => c.Timeout = TimeSpan.FromSeconds(20));
        services.AddSingleton<WebPushService>();

        services.AddHttpClient("OpenAiCompatible", c => c.Timeout = TimeSpan.FromSeconds(1200));
        services.AddHttpClient("lmstudio", c => c.Timeout = TimeSpan.FromSeconds(1200));
        services.AddHttpClient("llamacpp", c => c.Timeout = TimeSpan.FromSeconds(1200));
        services.AddHttpClient("deepseek", c => c.Timeout = TimeSpan.FromSeconds(1200));
        services.AddSingleton<OpenAiCompatibleProviderRegistry>();

        services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(options => {
            options.SerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
        });

        services.AddAntiforgery();
        services.AddFido2(options =>
        {
            options.RPID = configuration.GetValue<string>("Fido2:RPID") ?? "localhost";
            options.RPName = configuration.GetValue<string>("Fido2:RPName") ?? "AI Chat";
            var configuredOrigins = configuration.GetSection("Fido2:Origins").Get<string[]>() ?? new[]
            {
                "http://localhost:5000",
                "http://127.0.0.1:5000"
            };
            options.Origins = new HashSet<string>(configuredOrigins);
        });

        // Pin the Data Protection app name: the default is the content root path, so moving or renaming the
        // install directory would invalidate every auth cookie.
        services.AddDataProtection().SetApplicationName("Hyperion");

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options => {
                options.LoginPath = "/login";
                options.AccessDeniedPath = "/login";
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            });
        services.AddAuthorization(options => {
            options.AddPolicy("AdminOnly", policy => policy.RequireClaim("IsAdmin", "true"));
        });

        services.AddHostedService<ReminderService>();

        return services;
    }
}
