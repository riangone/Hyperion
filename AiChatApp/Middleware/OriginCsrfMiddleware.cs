namespace AiChatApp.Middleware;

/// <summary>
/// Uniform CSRF layer (OWASP "verify origin with standard headers"). For state-changing methods on
/// requests that carry cookies, the Origin header (fallback: Referer) must match the request Host or an
/// entry in Security:Csrf:AllowedOrigins. Requests with neither header are allowed — browsers always send
/// Origin on cross-site POST/PUT/DELETE/PATCH, so a missing header means a non-browser client (curl/CLI),
/// which cannot ride a victim's cookie anyway.
///
/// This replaces per-endpoint antiforgery tokens (56 endpoints use .DisableAntiforgery() because the
/// HTMX frontend never sent tokens) without requiring frontend changes. SameSite=Lax remains as layer 2.
///
/// Security:Csrf:Mode = Enforce (default) | LogOnly | Off
/// </summary>
public sealed class OriginCsrfMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<OriginCsrfMiddleware> _logger;
    private readonly string _mode;
    private readonly HashSet<string> _allowed;

    public OriginCsrfMiddleware(RequestDelegate next, IConfiguration config, ILogger<OriginCsrfMiddleware> logger)
    {
        _next = next;
        _logger = logger;
        _mode = config["Security:Csrf:Mode"] ?? "Enforce";
        _allowed = new HashSet<string>(
            config.GetSection("Security:Csrf:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        if (_mode.Equals("Off", StringComparison.OrdinalIgnoreCase) || IsAllowed(ctx.Request, _allowed, out _))
        {
            await _next(ctx);
            return;
        }

        IsAllowed(ctx.Request, _allowed, out var source);
        _logger.LogWarning("CSRF origin check failed: {Method} {Path} source={Source} host={Host}",
            ctx.Request.Method, ctx.Request.Path, source, ctx.Request.Host);

        if (_mode.Equals("LogOnly", StringComparison.OrdinalIgnoreCase))
        {
            await _next(ctx);
            return;
        }
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        await ctx.Response.WriteAsync("Cross-origin request blocked");
    }

    internal static bool IsAllowed(HttpRequest req, ISet<string> allowedOrigins, out string? source)
    {
        source = null;
        if (HttpMethods.IsGet(req.Method) || HttpMethods.IsHead(req.Method) ||
            HttpMethods.IsOptions(req.Method) || HttpMethods.IsTrace(req.Method))
            return true;
        if (!req.Headers.ContainsKey("Cookie"))
            return true; // no ambient credentials to abuse

        string? origin = req.Headers.Origin;
        if (string.IsNullOrEmpty(origin))
        {
            string? referer = req.Headers.Referer;
            if (string.IsNullOrEmpty(referer)) return true; // non-browser client
            origin = referer;
        }
        source = origin;

        if (origin == "null") return false; // sandboxed iframe / data: URL / opaque redirect
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;

        var originKey = uri.GetLeftPart(UriPartial.Authority);
        if (allowedOrigins.Contains(originKey)) return true;

        if (!req.Host.HasValue) return false;
        if (!uri.Host.Equals(req.Host.Host, StringComparison.OrdinalIgnoreCase)) return false;
        // Host without explicit port (behind Caddy on 443/80): accept the origin's default port only.
        return req.Host.Port is int port ? uri.Port == port : uri.IsDefaultPort;
    }
}
