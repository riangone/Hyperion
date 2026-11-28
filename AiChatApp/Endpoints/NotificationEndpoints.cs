using System.Security.Claims;
using System.Text.Json;
using AiChatApp.Data;
using AiChatApp.Models;
using AiChatApp.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AiChatApp.Endpoints;

public static class NotificationEndpoints
{
    public static void MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/notifications").RequireAuthorization();

        group.MapGet("/vapid-public-key", (WebPushService webPushService) =>
        {
            return Results.Ok(new { publicKey = webPushService.GetPublicKey() });
        });

        group.MapGet("/status", async (ClaimsPrincipal user, AppDbContext db, WebPushService webPushService) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var subscriptionCount = await db.PushSubscriptions.CountAsync(s => s.UserId == userId);
            var publicKey = webPushService.GetPublicKey();
            var vapidKeyPrefix = publicKey.Length > 12 ? publicKey[..12] : publicKey;

            return Results.Ok(new
            {
                configured = webPushService.IsConfigured,
                subjectValid = webPushService.IsSubjectValid,
                subject = webPushService.VapidSubject,
                subscriptionCount,
                vapidKeyPrefix
            });
        });

        group.MapPost("/subscribe", async (ClaimsPrincipal user, AppDbContext db, [FromBody] PushSubscriptionRequest request) =>
        {
            if (request == null ||
                string.IsNullOrWhiteSpace(request.Endpoint) ||
                string.IsNullOrWhiteSpace(request.P256dh) ||
                string.IsNullOrWhiteSpace(request.Auth))
            {
                return Results.BadRequest(new { error = "Endpoint, P256dh, and Auth are required." });
            }

            var endpoint = request.Endpoint.Trim();
            var p256dh = request.P256dh.Trim();
            var auth = request.Auth.Trim();

            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out _))
            {
                return Results.BadRequest(new { error = "Endpoint must be an absolute URL." });
            }

            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

            // Prevent cross-user leak if the same browser endpoint switched accounts
            var otherUserSubs = await db.PushSubscriptions
                .Where(s => s.Endpoint == endpoint && s.UserId != userId)
                .ToListAsync();
            if (otherUserSubs.Count > 0)
            {
                db.PushSubscriptions.RemoveRange(otherUserSubs);
            }

            var existing = await db.PushSubscriptions
                .FirstOrDefaultAsync(s => s.UserId == userId && s.Endpoint == endpoint);

            if (existing != null)
            {
                existing.P256dh = p256dh;
                existing.Auth = auth;
            }
            else
            {
                db.PushSubscriptions.Add(new PushSubscription
                {
                    UserId = userId,
                    Endpoint = endpoint,
                    P256dh = p256dh,
                    Auth = auth
                });
            }

            await db.SaveChangesAsync();
            var subscriptionCount = await db.PushSubscriptions.CountAsync(s => s.UserId == userId);
            return Results.Ok(new { ok = true, subscriptionCount });
        });

        group.MapPost("/unsubscribe", async (ClaimsPrincipal user, AppDbContext db, HttpRequest httpRequest) =>
        {
            var endpoint = await ExtractEndpointAsync(httpRequest);
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return Results.BadRequest(new { error = "Missing endpoint." });
            }

            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var subs = await db.PushSubscriptions
                .Where(s => s.UserId == userId && s.Endpoint == endpoint)
                .ToListAsync();

            if (subs.Count > 0)
            {
                db.PushSubscriptions.RemoveRange(subs);
                await db.SaveChangesAsync();
            }

            return Results.Ok(new { ok = true, removed = subs.Count });
        });

        group.MapPost("/test", async (ClaimsPrincipal user, WebPushService webPushService) =>
        {
            var userId = int.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
            var result = await webPushService.SendNotificationWithResultAsync(
                userId,
                "测试通知",
                "如果您看到这条消息，说明 Web Push 配置成功！",
                "/");

            return Results.Ok(new
            {
                result.Total,
                result.Succeeded,
                result.Failed,
                result.Removed,
                result.Errors
            });
        });
    }

    private static async Task<string?> ExtractEndpointAsync(HttpRequest httpRequest)
    {
        using var reader = new StreamReader(httpRequest.Body);
        var raw = (await reader.ReadToEndAsync()).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                return root.GetString()?.Trim();
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("endpoint", out var lower) && lower.ValueKind == JsonValueKind.String)
                {
                    return lower.GetString()?.Trim();
                }

                if (root.TryGetProperty("Endpoint", out var pascal) && pascal.ValueKind == JsonValueKind.String)
                {
                    return pascal.GetString()?.Trim();
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }
}

public record PushSubscriptionRequest(string Endpoint, string P256dh, string Auth);
