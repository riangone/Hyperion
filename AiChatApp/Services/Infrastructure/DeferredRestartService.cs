namespace AiChatApp.Services.Infrastructure;

/// <summary>
/// restart.sh (without --now) only writes a marker file instead of restarting immediately, because the CLI that runs
/// it is a child of this service and would be killed together with it (cutting off its own reply).
/// This service polls the marker and stops the app once no reply is in progress; systemd (Restart=always) starts the
/// freshly built binary again. If replies never drain, it restarts anyway after Restart:MaxDeferMinutes.
/// </summary>
public sealed class DeferredRestartService : BackgroundService
{
    private readonly ShutdownCoordinator _shutdown;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly IConfiguration _config;
    private readonly ILogger<DeferredRestartService> _logger;
    private readonly string _markerPath;

    // lifetime/env are optional so AddProjectServices still resolves outside a real host (tests); without a lifetime it is inert.
    public DeferredRestartService(ShutdownCoordinator shutdown, IConfiguration config, ILogger<DeferredRestartService> logger,
        IHostApplicationLifetime? lifetime = null, IHostEnvironment? env = null)
    {
        _shutdown = shutdown;
        _lifetime = lifetime;
        _config = config;
        _logger = logger;
        _markerPath = ResolveMarkerPath(config, env?.ContentRootPath ?? Directory.GetCurrentDirectory());
    }

    internal static string ResolveMarkerPath(IConfiguration config, string contentRoot)
    {
        var configured = config["Restart:MarkerPath"];
        return string.IsNullOrWhiteSpace(configured) ? Path.Combine(contentRoot, ".restart-requested") : configured;
    }

    /// <summary>Pure decision logic (unit-tested): restart when idle, or when the request has waited too long.</summary>
    internal static bool ShouldRestart(int activeReplies, TimeSpan markerAge, TimeSpan maxDefer) =>
        activeReplies == 0 || markerAge >= maxDefer;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_lifetime == null) return;
        var interval = TimeSpan.FromSeconds(Math.Max(1, _config.GetValue("Restart:PollSeconds", 3)));
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(interval, stoppingToken); } catch (OperationCanceledException) { return; }
            try
            {
                if (!File.Exists(_markerPath)) continue;
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(_markerPath);
                var maxDefer = TimeSpan.FromMinutes(Math.Max(1, _config.GetValue("Restart:MaxDeferMinutes", 30)));
                var active = _shutdown.ActiveReplies;
                if (!ShouldRestart(active, age, maxDefer)) continue;

                // Delete first: if this fails we must not restart, or systemd would loop on the stale marker.
                File.Delete(_markerPath);
                if (active > 0)
                    _logger.LogWarning("Deferred restart: forcing after {Minutes:F0} min with {Active} reply(ies) still running", age.TotalMinutes, active);
                else
                    _logger.LogInformation("Deferred restart: no replies in progress, stopping so systemd restarts the new build");
                _lifetime.StopApplication();
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Deferred restart check failed (marker {Marker})", _markerPath);
            }
        }
    }
}
