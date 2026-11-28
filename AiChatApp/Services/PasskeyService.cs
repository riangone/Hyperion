using System.Security.Cryptography;
using System.Text;
using AiChatApp.Data;
using AiChatApp.Models;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AiChatApp.Services;

public class PasskeyService
{
    private readonly IFido2 _fido2;
    private readonly AppDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly ILogger<PasskeyService> _logger;

    public PasskeyService(IFido2 fido2, AppDbContext db, IMemoryCache cache, ILogger<PasskeyService> logger)
    {
        _fido2 = fido2;
        _db = db;
        _cache = cache;
        _logger = logger;
    }

    public async Task<CredentialCreateOptions> GenerateRegistrationOptionsAsync(User user)
    {
        var existingPasskeys = await _db.UserPasskeys
            .Where(p => p.UserId == user.Id)
            .ToListAsync();

        var existingCredentials = existingPasskeys
            .Select(p => new PublicKeyCredentialDescriptor(p.CredentialId))
            .ToList();

        var fidoUser = new Fido2User
        {
            Id = Encoding.UTF8.GetBytes($"user_{user.Id}"),
            Name = user.Username,
            DisplayName = string.IsNullOrWhiteSpace(user.Username) ? "User" : user.Username
        };

        var authenticatorSelection = new AuthenticatorSelection
        {
            ResidentKey = ResidentKeyRequirement.Preferred,
            UserVerification = UserVerificationRequirement.Preferred
        };

        var options = _fido2.RequestNewCredential(new RequestNewCredentialParams
        {
            User = fidoUser,
            ExcludeCredentials = existingCredentials,
            AuthenticatorSelection = authenticatorSelection,
            AttestationPreference = AttestationConveyancePreference.None
        });

        // 缓存本次注册 options，有效期 5 分钟
        var cacheKey = $"fido2_reg_{user.Id}";
        _cache.Set(cacheKey, options, TimeSpan.FromMinutes(5));

        return options;
    }

    public async Task<UserPasskey> CompleteRegistrationAsync(
        User user,
        AuthenticatorAttestationRawResponse attestationResponse,
        string? deviceName,
        CancellationToken ct = default)
    {
        var cacheKey = $"fido2_reg_{user.Id}";
        if (!_cache.TryGetValue<CredentialCreateOptions>(cacheKey, out var originalOptions) || originalOptions == null)
        {
            throw new InvalidOperationException("Registration session expired or not found. Please try again.");
        }
        _cache.Remove(cacheKey);

        // 检查 CredentialId 是否唯一
        async Task<bool> IsCredentialIdUniqueToUser(IsCredentialIdUniqueToUserParams @params, CancellationToken cancellationToken)
        {
            var exists = await _db.UserPasskeys
                .AnyAsync(p => p.CredentialId == @params.CredentialId, cancellationToken);
            return !exists;
        }

        var result = await _fido2.MakeNewCredentialAsync(new MakeNewCredentialParams
        {
            AttestationResponse = attestationResponse,
            OriginalOptions = originalOptions,
            IsCredentialIdUniqueToUserCallback = IsCredentialIdUniqueToUser
        }, ct);

        var passkey = new UserPasskey
        {
            UserId = user.Id,
            CredentialId = result.Id,
            PublicKey = result.PublicKey,
            UserHandle = result.User.Id,
            SignatureCounter = result.SignCount,
            CredType = result.Type.ToString(),
            AaGuid = result.AaGuid,
            DeviceName = string.IsNullOrWhiteSpace(deviceName) ? "Passkey Device" : deviceName.Trim(),
            CreatedAt = DateTime.UtcNow,
            LastUsedAt = DateTime.UtcNow
        };

        _db.UserPasskeys.Add(passkey);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Successfully registered new Passkey '{DeviceName}' for user {Username} (Id: {UserId})",
            passkey.DeviceName, user.Username, user.Id);

        return passkey;
    }

    public record AssertionRequestOptionsResult(AssertionOptions Options, string FlowId);

    public async Task<AssertionRequestOptionsResult> GenerateAssertionOptionsAsync(string? username = null)
    {
        List<PublicKeyCredentialDescriptor> allowedCredentials = new();

        if (!string.IsNullOrWhiteSpace(username))
        {
            var user = await _db.Users
                .Include(u => u.Passkeys)
                .FirstOrDefaultAsync(u => u.Username == username);

            if (user != null && user.Passkeys.Count > 0)
            {
                allowedCredentials = user.Passkeys
                    .Select(p => new PublicKeyCredentialDescriptor(p.CredentialId))
                    .ToList();
            }
        }

        var options = _fido2.GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = allowedCredentials,
            UserVerification = UserVerificationRequirement.Preferred
        });

        var flowId = Guid.NewGuid().ToString("N");
        _cache.Set($"fido2_assert_{flowId}", options, TimeSpan.FromMinutes(5));

        return new AssertionRequestOptionsResult(options, flowId);
    }

    public async Task<(User User, UserPasskey Passkey)> CompleteAssertionAsync(
        string flowId,
        AuthenticatorAssertionRawResponse assertionResponse,
        CancellationToken ct = default)
    {
        var cacheKey = $"fido2_assert_{flowId}";
        if (!_cache.TryGetValue<AssertionOptions>(cacheKey, out var originalOptions) || originalOptions == null)
        {
            throw new InvalidOperationException("Authentication session expired or not found. Please try again.");
        }
        _cache.Remove(cacheKey);

        // 查找匹配的 passkey 记录
        var rawCredId = assertionResponse.RawId;
        var passkey = await _db.UserPasskeys
            .Include(p => p.User)
            .FirstOrDefaultAsync(p => p.CredentialId == rawCredId, ct);

        if (passkey == null || passkey.User == null)
        {
            throw new InvalidOperationException("Passkey credential not recognized.");
        }

        if (!passkey.User.IsActive)
        {
            throw new InvalidOperationException("User account is disabled.");
        }

        // 回调检查 userHandle
        Task<bool> IsUserHandleOwnerOfCredentialId(IsUserHandleOwnerOfCredentialIdParams @params, CancellationToken cancellationToken)
        {
            if (@params.UserHandle == null || @params.UserHandle.Length == 0)
                return Task.FromResult(true);

            var expectedHandle = Encoding.UTF8.GetBytes($"user_{passkey.UserId}");
            return Task.FromResult(@params.UserHandle.SequenceEqual(expectedHandle) || @params.UserHandle.SequenceEqual(passkey.UserHandle));
        }

        var result = await _fido2.MakeAssertionAsync(new MakeAssertionParams
        {
            AssertionResponse = assertionResponse,
            OriginalOptions = originalOptions,
            StoredPublicKey = passkey.PublicKey,
            StoredSignatureCounter = passkey.SignatureCounter,
            IsUserHandleOwnerOfCredentialIdCallback = IsUserHandleOwnerOfCredentialId
        }, ct);

        // 更新计数器与最后使用时间
        passkey.SignatureCounter = result.SignCount;
        passkey.LastUsedAt = DateTime.UtcNow;
        passkey.User.LastLoginAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Passkey authentication successful for user {Username} (Passkey: {DeviceName})",
            passkey.User.Username, passkey.DeviceName);

        return (passkey.User, passkey);
    }

    public async Task<List<UserPasskey>> GetUserPasskeysAsync(int userId)
    {
        return await _db.UserPasskeys
            .Where(p => p.UserId == userId)
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync();
    }

    public async Task<bool> DeletePasskeyAsync(int userId, int passkeyId)
    {
        var passkey = await _db.UserPasskeys
            .FirstOrDefaultAsync(p => p.Id == passkeyId && p.UserId == userId);

        if (passkey == null) return false;

        _db.UserPasskeys.Remove(passkey);
        await _db.SaveChangesAsync();
        return true;
    }
}
