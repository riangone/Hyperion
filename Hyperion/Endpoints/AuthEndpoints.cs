using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using System.Security.Claims;
using Hyperion.Data;
using Hyperion.Models;
using Hyperion.Services;
using Fido2NetLib;
using Microsoft.EntityFrameworkCore;

namespace Hyperion.Endpoints;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        // Pages
        app.MapGet("/login", () => Results.File(Path.Combine(Directory.GetCurrentDirectory(), "wwwroot/login.html"), "text/html"));

        // Auth API
        var group = app.MapGroup("/api/auth");

        // Registration is gated by Auth:AllowRegistration (default false for security)
        var allowRegistration = app.ServiceProvider.GetRequiredService<IConfiguration>().GetValue<bool>("Auth:AllowRegistration");
        if (allowRegistration)
        {
            app.MapGet("/register", () => Results.File(Path.Combine(Directory.GetCurrentDirectory(), "wwwroot/register.html"), "text/html"));

            group.MapPost("/register", async ([FromForm] string username, [FromForm] string password, AppDbContext db) => {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
                return Results.BadRequest("Username and password are required.");
            if (password.Length < 6)
                return Results.BadRequest("Password must be at least 6 characters.");
            if (await db.Users.AnyAsync(u => u.Username == username)) return Results.Redirect("/register?error=exists");
            var user = new User { Username = username, PasswordHash = BCrypt.Net.BCrypt.HashPassword(password) };
            db.Users.Add(user);
            try {
                await db.SaveChangesAsync();
            } catch (Exception) {
                return Results.BadRequest("Failed to create user.");
            }
            return Results.Redirect("/login");
        }).DisableAntiforgery();
        }

        group.MapPost("/login", async ([FromForm] string username, [FromForm] string password, AppDbContext db, EmailTwoFactorService twoFactorService, HttpContext context, CancellationToken ct) => {
            var wantsJson = context.Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username, ct);
            if (user == null || !BCrypt.Net.BCrypt.Verify(password, user.PasswordHash))
            {
                return wantsJson
                    ? Results.BadRequest(new { error = "Invalid username or password." })
                    : Results.Redirect("/login?error=invalid");
            }
            if (!user.IsActive)
            {
                return wantsJson
                    ? Results.BadRequest(new { error = "This account has been disabled." })
                    : Results.Redirect("/login?error=disabled");
            }

            if (user.TwoFactorEnabled)
            {
                if (string.IsNullOrWhiteSpace(user.Email))
                {
                    return wantsJson
                        ? Results.BadRequest(new { error = "Two-factor authentication is enabled, but no email address is configured." })
                        : Results.Redirect("/login?error=2fa_no_email");
                }

                try
                {
                    var challenge = await twoFactorService.CreateChallengeAsync(user, ct);
                    return wantsJson
                        ? Results.Ok(new {
                            requiresTwoFactor = true,
                            challengeId = challenge.ChallengeId,
                            maskedEmail = challenge.MaskedEmail
                        })
                        : Results.Redirect($"/login?twoFactor=1&challengeId={Uri.EscapeDataString(challenge.ChallengeId)}&email={Uri.EscapeDataString(challenge.MaskedEmail)}");
                }
                catch (Exception ex)
                {
                    context.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger("Hyperion.Auth").LogError(ex, "Failed to send 2FA code for user {UserId}", user.Id);
                    return wantsJson
                        ? Results.BadRequest(new { error = "Failed to send verification code. Please try again later." })
                        : Results.Redirect("/login?error=2fa_send_failed");
                }
            }

            await SignInUserAsync(user, db, context, ct);
            return wantsJson
                ? Results.Ok(new { success = true, redirectUrl = "/" })
                : Results.Redirect("/");
        }).DisableAntiforgery().RequireRateLimiting("login");

        group.MapPost("/login/verify-2fa", async ([FromBody] VerifyTwoFactorRequest req, AppDbContext db, EmailTwoFactorService twoFactorService, HttpContext context, CancellationToken ct) => {
            var verifyResult = twoFactorService.VerifyChallenge(req.ChallengeId, req.Code);
            if (!verifyResult.Success)
                return Results.BadRequest(new { error = verifyResult.Error });

            var user = await db.Users.FindAsync(new object[] { verifyResult.UserId }, ct);
            if (user == null || !user.IsActive)
                return Results.BadRequest(new { error = "Account is unavailable." });

            await SignInUserAsync(user, db, context, ct);
            return Results.Ok(new { success = true, redirectUrl = "/" });
        }).AllowAnonymous().RequireRateLimiting("login");

        group.MapPost("/login/resend-2fa", async ([FromBody] ResendTwoFactorRequest req, AppDbContext db, EmailTwoFactorService twoFactorService, ILoggerFactory loggerFactory, CancellationToken ct) => {
            if (!twoFactorService.TryGetChallengeUserId(req.ChallengeId, out var userId))
                return Results.BadRequest(new { error = "Verification session has expired. Please log in again." });

            var user = await db.Users.FindAsync(new object[] { userId }, ct);
            if (user == null || !user.IsActive)
                return Results.BadRequest(new { error = "Account is unavailable." });

            try
            {
                var resend = await twoFactorService.ResendChallengeAsync(req.ChallengeId, user.Username, ct);
                if (!resend.Success)
                    return Results.BadRequest(new { error = resend.Error, retryAfterSeconds = resend.RetryAfterSeconds });

                return Results.Ok(new { success = true, maskedEmail = resend.MaskedEmail });
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger("Hyperion.Auth").LogError(ex, "Failed to resend 2FA code for user {UserId}", userId);
                return Results.BadRequest(new { error = "Failed to resend verification code. Please try again later." });
            }
        }).AllowAnonymous().RequireRateLimiting("login");

        group.MapPost("/logout", async (HttpContext context) => {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/login");
        });

        // --- Passkey / WebAuthn Endpoints ---
        group.MapPost("/passkey/register-options", async (ClaimsPrincipal claimsUser, AppDbContext db, PasskeyService passkeyService) => {
            var userIdStr = claimsUser.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userIdStr == null) return Results.Unauthorized();
            var user = await db.Users.FindAsync(int.Parse(userIdStr));
            if (user == null) return Results.NotFound();

            try
            {
                var options = await passkeyService.GenerateRegistrationOptionsAsync(user);
                return Results.Content(options.ToJson(), "application/json");
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization();

        group.MapPost("/passkey/register-complete", async (ClaimsPrincipal claimsUser, [FromQuery] string? deviceName, [FromBody] AuthenticatorAttestationRawResponse rawResponse, AppDbContext db, PasskeyService passkeyService, CancellationToken ct) => {
            var userIdStr = claimsUser.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userIdStr == null) return Results.Unauthorized();
            var user = await db.Users.FindAsync(int.Parse(userIdStr));
            if (user == null) return Results.NotFound();

            try
            {
                var passkey = await passkeyService.CompleteRegistrationAsync(user, rawResponse, deviceName, ct);
                return Results.Ok(new { success = true, id = passkey.Id, deviceName = passkey.DeviceName });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization();

        group.MapPost("/passkey/assertion-options", async ([FromBody] PasskeyAssertionOptionsRequest? req, PasskeyService passkeyService) => {
            try
            {
                var result = await passkeyService.GenerateAssertionOptionsAsync(req?.Username);
                return Results.Ok(new {
                    flowId = result.FlowId,
                    options = System.Text.Json.JsonDocument.Parse(result.Options.ToJson()).RootElement
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).AllowAnonymous().RequireRateLimiting("login");

        group.MapPost("/passkey/assertion-complete", async ([FromQuery] string flowId, [FromBody] AuthenticatorAssertionRawResponse rawResponse, PasskeyService passkeyService, HttpContext context, CancellationToken ct) => {
            if (string.IsNullOrWhiteSpace(flowId))
                return Results.BadRequest(new { error = "Missing flowId." });

            try
            {
                var (user, passkey) = await passkeyService.CompleteAssertionAsync(flowId, rawResponse, ct);
                var claims = new List<Claim> {
                    new Claim(ClaimTypes.Name, user.Username),
                    new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                    new Claim("IsAdmin", user.IsAdmin.ToString().ToLower()),
                    new Claim("DefaultProvider", user.DefaultProvider ?? "")
                };
                var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));

                return Results.Ok(new { success = true, username = user.Username, redirectUrl = "/" });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).AllowAnonymous().RequireRateLimiting("login");

        group.MapGet("/passkey/list", async (ClaimsPrincipal claimsUser, PasskeyService passkeyService) => {
            var userIdStr = claimsUser.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userIdStr == null) return Results.Unauthorized();
            var list = await passkeyService.GetUserPasskeysAsync(int.Parse(userIdStr));
            return Results.Ok(list.Select(p => new {
                id = p.Id,
                deviceName = p.DeviceName,
                createdAt = p.CreatedAt,
                lastUsedAt = p.LastUsedAt
            }));
        }).RequireAuthorization();

        group.MapDelete("/passkey/{id:int}", async (int id, ClaimsPrincipal claimsUser, PasskeyService passkeyService) => {
            var userIdStr = claimsUser.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userIdStr == null) return Results.Unauthorized();
            var ok = await passkeyService.DeletePasskeyAsync(int.Parse(userIdStr), id);
            return ok ? Results.Ok(new { success = true }) : Results.NotFound();
        }).RequireAuthorization();

        group.MapGet("/me", async (ClaimsPrincipal user, AppDbContext db, EmailTwoFactorService twoFactorService) => {
            if (user.Identity?.IsAuthenticated != true) return Results.Unauthorized();
            var userIdStr = user.FindFirstValue(ClaimTypes.NameIdentifier);
            var isAdminClaim = user.FindFirst("IsAdmin")?.Value;
            var isAdmin = isAdminClaim != null && bool.TryParse(isAdminClaim, out var adminVal) && adminVal;

            string email = string.Empty;
            bool twoFactorEnabled = false;
            if (int.TryParse(userIdStr, out var userId))
            {
                var dbUser = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
                if (dbUser != null)
                {
                    email = dbUser.Email ?? string.Empty;
                    twoFactorEnabled = dbUser.TwoFactorEnabled;
                }
            }

            return Results.Ok(new {
                id = userIdStr,
                username = user.Identity.Name,
                isAdmin = isAdmin,
                email = email,
                twoFactorEnabled = twoFactorEnabled,
                emailConfigured = twoFactorService.IsEmailConfigured
            });
        }).RequireAuthorization();

        group.MapPost("/2fa/settings", async ([FromBody] TwoFactorSettingsRequest req, ClaimsPrincipal user, AppDbContext db, EmailTwoFactorService twoFactorService) => {
            var userIdStr = user.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!int.TryParse(userIdStr, out var userId)) return Results.Unauthorized();

            var dbUser = await db.Users.FindAsync(userId);
            if (dbUser == null) return Results.NotFound();

            var email = (req.Email ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(email))
            {
                if (email.Length > 100 || !System.Net.Mail.MailAddress.TryCreate(email, out _))
                    return Results.BadRequest(new { error = "Invalid email address format." });
            }

            if (req.TwoFactorEnabled)
            {
                if (string.IsNullOrEmpty(email))
                    return Results.BadRequest(new { error = "An email address is required to enable email 2FA." });
                if (!twoFactorService.IsEmailConfigured)
                    return Results.BadRequest(new { error = "SMTP email is not configured on the server. Please configure the Email section in appsettings.Local.json first." });
            }

            dbUser.Email = email;
            dbUser.TwoFactorEnabled = req.TwoFactorEnabled;
            await db.SaveChangesAsync();

            return Results.Ok(new {
                success = true,
                email = dbUser.Email,
                twoFactorEnabled = dbUser.TwoFactorEnabled
            });
        }).RequireAuthorization();

        group.MapPost("/change-password", async ([FromForm] string oldPassword, [FromForm] string newPassword, AppDbContext db, ClaimsPrincipal user) => {
            var userIdStr = user.FindFirstValue(ClaimTypes.NameIdentifier);
            if (userIdStr == null) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 6)
                return Results.BadRequest("New password must be at least 6 characters.");
            
            var userId = int.Parse(userIdStr);
            var dbUser = await db.Users.FindAsync(userId);
            if (dbUser == null || !BCrypt.Net.BCrypt.Verify(oldPassword, dbUser.PasswordHash)) {
                return Results.BadRequest("Incorrect current password.");
            }

            dbUser.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword);
            await db.SaveChangesAsync();
            return Results.Ok("Password updated successfully.");
        }).RequireAuthorization().DisableAntiforgery();

        // Admin
        app.MapPost("/api/admin/restart", async (ClaimsPrincipal user, IHostApplicationLifetime lifetime) => {
            _ = Task.Run(async () => {
                await Task.Delay(1000);
                lifetime.StopApplication();
            });
            return Results.Ok("Restarting...");
        }).RequireAuthorization("AdminOnly").DisableAntiforgery();

        app.MapGet("/", (ClaimsPrincipal user, HttpContext ctx) => {
            // 未ログイン時は公開の紹介ページ（アーキテクチャ・設計思想）を表示し、そこから /login へ誘導する。
            // 同じ URL でログイン状態により内容が変わるため、キャッシュ禁止を明示する
            // （Last-Modified だけだとブラウザが about.html を启发式キャッシュし、ログイン後も紹介ページが出続ける）。
            SetNoStore(ctx);
            var page = user.Identity?.IsAuthenticated == true ? "wwwroot/index.html" : "wwwroot/about.html";
            return Results.File(Path.Combine(Directory.GetCurrentDirectory(), page), "text/html");
        });

        app.MapGet("/about", (HttpContext ctx) => {
            SetNoStore(ctx);
            return Results.File(Path.Combine(Directory.GetCurrentDirectory(), "wwwroot/about.html"), "text/html");
        });

        static void SetNoStore(HttpContext ctx)
        {
            ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            ctx.Response.Headers.Pragma = "no-cache";
            ctx.Response.Headers.Vary = "Cookie";
        }
    }

    private static async Task SignInUserAsync(User user, AppDbContext db, HttpContext context, CancellationToken ct)
    {
        user.LastLoginAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        var claims = new List<Claim> {
            new Claim(ClaimTypes.Name, user.Username),
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim("IsAdmin", user.IsAdmin.ToString().ToLower()),
            new Claim("DefaultProvider", user.DefaultProvider ?? "")
        };
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    }

    public record PasskeyAssertionOptionsRequest(string? Username);
    public record VerifyTwoFactorRequest(string ChallengeId, string Code);
    public record ResendTwoFactorRequest(string ChallengeId);
    public record TwoFactorSettingsRequest(string? Email, bool TwoFactorEnabled);
}
