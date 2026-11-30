using System.Security.Cryptography;
using System.Text;
using Hyperion.Models;
using Microsoft.Extensions.Caching.Memory;

namespace Hyperion.Services;

public class EmailTwoFactorService
{
    private readonly IMemoryCache _cache;
    private readonly IEmailSender _emailSender;
    private readonly TimeProvider _timeProvider;

    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ResendCooldown = TimeSpan.FromSeconds(60);
    public const int MaxFailedAttempts = 5;

    private const string CacheKeyPrefix = "email_2fa:";

    public EmailTwoFactorService(
        IMemoryCache cache,
        IEmailSender emailSender,
        TimeProvider? timeProvider = null)
    {
        _cache = cache;
        _emailSender = emailSender;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsEmailConfigured => _emailSender.IsConfigured;

    public async Task<TwoFactorChallengeResult> CreateChallengeAsync(User user, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new InvalidOperationException("User does not have an email address configured.");

        var now = _timeProvider.GetUtcNow();
        var code = GenerateSixDigitCode();
        var challengeId = Guid.NewGuid().ToString("N");

        var state = new TwoFactorChallengeState
        {
            UserId = user.Id,
            Email = user.Email.Trim(),
            Code = code,
            ExpiresAt = now.Add(CodeLifetime),
            LastSentAt = now,
            FailedAttempts = 0
        };

        await SendCodeEmailAsync(state.Email, user.Username, code, ct);

        _cache.Set(CacheKey(challengeId), state, new MemoryCacheEntryOptions
        {
            AbsoluteExpiration = state.ExpiresAt
        });

        return new TwoFactorChallengeResult(challengeId, MaskEmail(state.Email));
    }

    public TwoFactorVerifyResult VerifyChallenge(string challengeId, string code)
    {
        if (string.IsNullOrWhiteSpace(challengeId) || string.IsNullOrWhiteSpace(code))
            return TwoFactorVerifyResult.Fail("Invalid verification code.");

        var key = CacheKey(challengeId);
        if (!_cache.TryGetValue<TwoFactorChallengeState>(key, out var state) || state == null)
            return TwoFactorVerifyResult.Fail("Verification code has expired. Please log in again.");

        var now = _timeProvider.GetUtcNow();
        if (now > state.ExpiresAt)
        {
            _cache.Remove(key);
            return TwoFactorVerifyResult.Fail("Verification code has expired. Please log in again.");
        }

        var normalizedCode = code.Trim();
        var expectedBytes = Encoding.UTF8.GetBytes(state.Code);
        var actualBytes = Encoding.UTF8.GetBytes(normalizedCode);

        if (expectedBytes.Length == actualBytes.Length &&
            CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
        {
            _cache.Remove(key);
            return TwoFactorVerifyResult.Ok(state.UserId);
        }

        state.FailedAttempts++;
        if (state.FailedAttempts >= MaxFailedAttempts)
        {
            _cache.Remove(key);
            return TwoFactorVerifyResult.Fail("Too many failed attempts. Please log in again.");
        }

        return TwoFactorVerifyResult.Fail("Invalid verification code.");
    }

    public async Task<TwoFactorResendResult> ResendChallengeAsync(string challengeId, string username, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(challengeId))
            return TwoFactorResendResult.Fail("Invalid verification session.");

        var key = CacheKey(challengeId);
        if (!_cache.TryGetValue<TwoFactorChallengeState>(key, out var state) || state == null)
            return TwoFactorResendResult.Fail("Verification session has expired. Please log in again.");

        var now = _timeProvider.GetUtcNow();
        var elapsed = now - state.LastSentAt;
        if (elapsed < ResendCooldown)
        {
            var waitSeconds = (int)Math.Ceiling((ResendCooldown - elapsed).TotalSeconds);
            return TwoFactorResendResult.Fail($"Please wait {waitSeconds} seconds before requesting a new code.", waitSeconds);
        }

        var newCode = GenerateSixDigitCode();
        await SendCodeEmailAsync(state.Email, username, newCode, ct);

        state.Code = newCode;
        state.LastSentAt = now;
        state.ExpiresAt = now.Add(CodeLifetime);
        state.FailedAttempts = 0;

        _cache.Set(key, state, new MemoryCacheEntryOptions
        {
            AbsoluteExpiration = state.ExpiresAt
        });

        return TwoFactorResendResult.Ok(MaskEmail(state.Email));
    }

    public bool TryGetChallengeUserId(string challengeId, out int userId)
    {
        userId = 0;
        if (string.IsNullOrWhiteSpace(challengeId)) return false;
        if (_cache.TryGetValue<TwoFactorChallengeState>(CacheKey(challengeId), out var state) && state != null)
        {
            userId = state.UserId;
            return true;
        }
        return false;
    }

    public static string MaskEmail(string email)
    {
        var trimmed = email.Trim();
        var atIndex = trimmed.IndexOf('@');
        if (atIndex <= 1) return "***" + (atIndex >= 0 ? trimmed[atIndex..] : "");
        return $"{trimmed[0]}***{trimmed[atIndex..]}";
    }

    private static string GenerateSixDigitCode()
    {
        return RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
    }

    private Task SendCodeEmailAsync(string toEmail, string username, string code, CancellationToken ct)
    {
        var subject = "Hyperion Login Verification Code";
        var body = $"""
            Hello {username},

            Your Hyperion login verification code is: {code}

            This code will expire in {(int)CodeLifetime.TotalMinutes} minutes.
            If you did not attempt to sign in, please ignore this email and change your password.
            """;
        return _emailSender.SendAsync(toEmail, subject, body, ct);
    }

    private static string CacheKey(string challengeId) => CacheKeyPrefix + challengeId;

    private sealed class TwoFactorChallengeState
    {
        public int UserId { get; set; }
        public string Email { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public DateTimeOffset ExpiresAt { get; set; }
        public DateTimeOffset LastSentAt { get; set; }
        public int FailedAttempts { get; set; }
    }
}

public record TwoFactorChallengeResult(string ChallengeId, string MaskedEmail);

public record TwoFactorVerifyResult(bool Success, int UserId, string? Error)
{
    public static TwoFactorVerifyResult Ok(int userId) => new(true, userId, null);
    public static TwoFactorVerifyResult Fail(string error) => new(false, 0, error);
}

public record TwoFactorResendResult(bool Success, string? MaskedEmail, string? Error, int RetryAfterSeconds = 0)
{
    public static TwoFactorResendResult Ok(string maskedEmail) => new(true, maskedEmail, null, 0);
    public static TwoFactorResendResult Fail(string error, int retryAfterSeconds = 0) => new(false, null, error, retryAfterSeconds);
}
