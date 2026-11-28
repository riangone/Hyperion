using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiChatApp.Data;
using Microsoft.EntityFrameworkCore;

namespace AiChatApp.Services;

/// <summary>
/// RFC 8291 (aes128gcm) + RFC 8292 (VAPID ES256) Web Push delivery service.
/// Implemented directly with .NET System.Security.Cryptography so iOS Safari PWA,
/// Chrome, Firefox, and Edge all work cleanly without legacy aesgcm dependencies.
/// </summary>
public class WebPushService
{
    private const string DefaultSubject = "mailto:admin@localhost";
    private const uint RecordSize = 4096;
    private static readonly byte[] WebPushInfoPrefix = "WebPush: info\0"u8.ToArray();
    private static readonly byte[] CekInfo = "Content-Encoding: aes128gcm\0"u8.ToArray();
    private static readonly byte[] NonceInfo = "Content-Encoding: nonce\0"u8.ToArray();
    private static readonly byte[] VapidJwtHeaderBytes =
        Encoding.UTF8.GetBytes("""{"typ":"JWT","alg":"ES256"}""");

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<WebPushService> _logger;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly HttpClient? _directHttpClient;
    private readonly Lazy<HttpClient> _fallbackHttpClient = new(() => new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(20)
    });

    private readonly string _publicKeyBase64Url = string.Empty;
    private readonly ECParameters _vapidParameters;

    public bool IsConfigured { get; }
    public bool IsSubjectValid { get; }
    public string VapidSubject { get; }

    public WebPushService(
        IConfiguration configuration,
        IServiceProvider serviceProvider,
        ILogger<WebPushService> logger,
        IHttpClientFactory? httpClientFactory = null)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _httpClientFactory = httpClientFactory;

        var rawSubject = configuration["WebPush:VapidSubject"];
        VapidSubject = string.IsNullOrWhiteSpace(rawSubject) ? DefaultSubject : rawSubject.Trim();
        IsSubjectValid = ValidateSubject(VapidSubject);

        if (!IsSubjectValid)
        {
            _logger.LogWarning("WebPush:VapidSubject '{Subject}' is invalid. Expected mailto: or https:// without example.com.", VapidSubject);
        }

        var publicKey = configuration["WebPush:VapidPublicKey"]?.Trim();
        var privateKey = configuration["WebPush:VapidPrivateKey"]?.Trim();

        if (TryLoadAndValidateVapidKeys(publicKey, privateKey, out var ecParams, out var error))
        {
            _publicKeyBase64Url = publicKey!;
            _vapidParameters = ecParams;
            IsConfigured = true;
        }
        else
        {
            IsConfigured = false;
            _logger.LogWarning("WebPush VAPID keys are not properly configured: {Reason}", error);
        }
    }

    internal WebPushService(
        IConfiguration configuration,
        IServiceProvider serviceProvider,
        ILogger<WebPushService> logger,
        HttpClient httpClient)
        : this(configuration, serviceProvider, logger, (IHttpClientFactory?)null)
    {
        _directHttpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public string GetPublicKey() => _publicKeyBase64Url;

    public record WebPushSendResult(int Total, int Succeeded, int Failed, int Removed, List<string> Errors);

    public Task SendNotificationAsync(int userId, string title, string message, string? url = null)
        => SendNotificationWithResultAsync(userId, title, message, url);

    public async Task<WebPushSendResult> SendNotificationWithResultAsync(
        int userId,
        string title,
        string message,
        string? url = null)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var subscriptions = await db.PushSubscriptions
            .Where(s => s.UserId == userId)
            .ToListAsync();

        if (subscriptions.Count == 0)
        {
            return new WebPushSendResult(0, 0, 0, 0, []);
        }

        if (!IsConfigured)
        {
            const string msg = "VAPID keys are not configured or invalid.";
            _logger.LogWarning("Cannot send WebPush to user {UserId}: {Message}", userId, msg);
            return new WebPushSendResult(subscriptions.Count, 0, subscriptions.Count, 0, [msg]);
        }

        var payloadJson = JsonSerializer.Serialize(new
        {
            title,
            body = message,
            url = string.IsNullOrWhiteSpace(url) ? "/" : url,
            icon = "/icons/icon-192.png",
            badge = "/icons/badge-72.png",
            tag = "aichat-notification"
        });
        var payloadBytes = Encoding.UTF8.GetBytes(payloadJson);

        _logger.LogInformation(
            "Sending RFC 8291 web push notification to user {UserId} ({SubscriptionCount} subscription(s))",
            userId,
            subscriptions.Count);

        var httpClient = GetHttpClient();
        int succeeded = 0, failed = 0, removed = 0;
        var errors = new List<string>();

        foreach (var sub in subscriptions)
        {
            try
            {
                if (!Uri.TryCreate(sub.Endpoint, UriKind.Absolute, out var endpointUri) ||
                    (endpointUri.Scheme != Uri.UriSchemeHttps && endpointUri.Scheme != Uri.UriSchemeHttp))
                {
                    removed++;
                    db.PushSubscriptions.Remove(sub);
                    errors.Add("Removed invalid push endpoint URI.");
                    continue;
                }

                var encrypted = EncryptPayloadRfc8291(payloadBytes, sub.P256dh, sub.Auth);
                var authorization = BuildVapidAuthorizationHeader(endpointUri);

                using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri);
                request.Content = new ByteArrayContent(encrypted);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                request.Content.Headers.ContentEncoding.Add("aes128gcm");
                request.Headers.TryAddWithoutValidation("Authorization", authorization);
                request.Headers.TryAddWithoutValidation("TTL", "86400");
                request.Headers.TryAddWithoutValidation("Urgency", "high");

                using var response = await httpClient.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    succeeded++;
                    _logger.LogInformation(
                        "Successfully sent web push ({StatusCode}) to {Endpoint}",
                        (int)response.StatusCode,
                        sub.Endpoint);
                    continue;
                }

                var bodySnippet = await ReadSnippetAsync(response);
                var conciseReason = string.IsNullOrEmpty(bodySnippet)
                    ? $"HTTP {(int)response.StatusCode} ({response.StatusCode})"
                    : $"HTTP {(int)response.StatusCode} ({response.StatusCode}): {bodySnippet}";

                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    removed++;
                    db.PushSubscriptions.Remove(sub);
                    _logger.LogInformation(
                        "Removing expired push subscription ({StatusCode}): {Endpoint}",
                        (int)response.StatusCode,
                        sub.Endpoint);
                }
                else if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    removed++;
                    db.PushSubscriptions.Remove(sub);
                    errors.Add(conciseReason);
                    _logger.LogWarning(
                        "Removing stale/mismatched push subscription ({Reason}): {Endpoint}",
                        conciseReason,
                        sub.Endpoint);
                }
                else
                {
                    failed++;
                    errors.Add(conciseReason);
                    _logger.LogError(
                        "Push service returned {Reason} for {Endpoint}",
                        conciseReason,
                        sub.Endpoint);
                }
            }
            catch (Exception ex)
            {
                failed++;
                var concise = $"{ex.GetType().Name}: {Truncate(ex.Message, 160)}";
                errors.Add(concise);
                _logger.LogError(ex, "Error sending web push notification to {Endpoint}", sub.Endpoint);
            }
        }

        if (removed > 0)
        {
            await db.SaveChangesAsync();
        }

        return new WebPushSendResult(subscriptions.Count, succeeded, failed, removed, errors);
    }

    /// <summary>
    /// Encrypts a plaintext payload using RFC 8291 (aes128gcm) content encoding.
    /// </summary>
    internal static byte[] EncryptPayloadRfc8291(
        byte[] plaintext,
        string p256dhBase64Url,
        string authBase64Url,
        byte[]? saltOverride = null,
        ECParameters? ephemeralKeyOverride = null)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (string.IsNullOrWhiteSpace(p256dhBase64Url))
            throw new ArgumentException("Subscriber p256dh key is required.", nameof(p256dhBase64Url));
        if (string.IsNullOrWhiteSpace(authBase64Url))
            throw new ArgumentException("Subscriber auth secret is required.", nameof(authBase64Url));

        var uaPublic = Base64UrlDecode(p256dhBase64Url);
        if (uaPublic.Length != 65 || uaPublic[0] != 0x04)
            throw new CryptographicException($"Invalid p256dh public key length/format (expected 65-byte uncompressed P-256 point, got {uaPublic.Length} bytes).");

        var authSecret = Base64UrlDecode(authBase64Url);
        if (authSecret.Length != 16)
            throw new CryptographicException($"Invalid auth secret length (expected 16 bytes, got {authSecret.Length}).");

        byte[] salt;
        if (saltOverride != null)
        {
            if (saltOverride.Length != 16)
                throw new ArgumentException("Salt override must be 16 bytes.", nameof(saltOverride));
            salt = saltOverride;
        }
        else
        {
            salt = RandomNumberGenerator.GetBytes(16);
        }

        var uaParams = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = uaPublic[1..33],
                Y = uaPublic[33..65]
            }
        };

        using var uaEcdh = ECDiffieHellman.Create(uaParams);
        using var asEcdh = ephemeralKeyOverride.HasValue
            ? ECDiffieHellman.Create(ephemeralKeyOverride.Value)
            : ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

        var asPublicParams = asEcdh.ExportParameters(false);
        var asPublic = EncodeUncompressedPoint(asPublicParams.Q);

        // RFC 8291 Section 3.3: Derive IKM from ECDH secret + auth_secret
        var ecdhSecret = asEcdh.DeriveRawSecretAgreement(uaEcdh.PublicKey);
        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, ecdhSecret, authSecret);

        var keyInfo = new byte[WebPushInfoPrefix.Length + uaPublic.Length + asPublic.Length];
        Buffer.BlockCopy(WebPushInfoPrefix, 0, keyInfo, 0, WebPushInfoPrefix.Length);
        Buffer.BlockCopy(uaPublic, 0, keyInfo, WebPushInfoPrefix.Length, uaPublic.Length);
        Buffer.BlockCopy(asPublic, 0, keyInfo, WebPushInfoPrefix.Length + uaPublic.Length, asPublic.Length);

        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);

        // RFC 8291 Section 3.4 / RFC 8188 Section 2.2: Derive CEK and NONCE
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, CekInfo);
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, NonceInfo);

        // Single final record: plaintext || 0x02
        var record = new byte[plaintext.Length + 1];
        Buffer.BlockCopy(plaintext, 0, record, 0, plaintext.Length);
        record[^1] = 0x02;

        var ciphertext = new byte[record.Length];
        var tag = new byte[16];
        using (var aesGcm = new AesGcm(cek, 16))
        {
            aesGcm.Encrypt(nonce, record, ciphertext, tag);
        }

        // RFC 8188 header: salt(16) || rs(4, BE) || idlen(1=65) || keyid(65) || ciphertext || tag(16)
        const int headerLength = 16 + 4 + 1 + 65;
        var output = new byte[headerLength + ciphertext.Length + tag.Length];
        Buffer.BlockCopy(salt, 0, output, 0, 16);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(16, 4), RecordSize);
        output[20] = 65;
        Buffer.BlockCopy(asPublic, 0, output, 21, 65);
        Buffer.BlockCopy(ciphertext, 0, output, headerLength, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, output, headerLength + ciphertext.Length, tag.Length);

        return output;
    }

    /// <summary>
    /// Builds an RFC 8292 VAPID Authorization header using ES256 (ECDSA P-256 + SHA-256).
    /// </summary>
    internal string BuildVapidAuthorizationHeader(Uri endpointUri, DateTimeOffset? now = null)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("WebPush VAPID keys are not configured.");

        var audience = $"{endpointUri.Scheme}://{endpointUri.Authority}";
        var exp = (now ?? DateTimeOffset.UtcNow).AddHours(12).ToUnixTimeSeconds();

        var payloadJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = audience,
            exp,
            sub = VapidSubject
        });

        var headerB64 = Base64UrlEncode(VapidJwtHeaderBytes);
        var payloadB64 = Base64UrlEncode(payloadJson);
        var signingInput = Encoding.ASCII.GetBytes($"{headerB64}.{payloadB64}");

        using var ecdsa = ECDsa.Create(_vapidParameters);
        var signature = ecdsa.SignData(
            signingInput,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        var jwt = $"{headerB64}.{payloadB64}.{Base64UrlEncode(signature)}";
        return $"vapid t={jwt}, k={_publicKeyBase64Url}";
    }

    private HttpClient GetHttpClient()
        => _directHttpClient ?? _httpClientFactory?.CreateClient("WebPush") ?? _fallbackHttpClient.Value;

    private static bool ValidateSubject(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return false;

        var validScheme =
            subject.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            subject.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);

        return validScheme && !subject.Contains("example.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryLoadAndValidateVapidKeys(
        string? publicKey,
        string? privateKey,
        out ECParameters ecParameters,
        out string error)
    {
        ecParameters = default;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(publicKey) || string.IsNullOrWhiteSpace(privateKey))
        {
            error = "Missing WebPush:VapidPublicKey or WebPush:VapidPrivateKey.";
            return false;
        }

        try
        {
            var pubBytes = Base64UrlDecode(publicKey);
            var privBytes = Base64UrlDecode(privateKey);

            if (pubBytes.Length != 65 || pubBytes[0] != 0x04)
            {
                error = $"VapidPublicKey must be 65-byte uncompressed P-256 point (got {pubBytes.Length} bytes).";
                return false;
            }

            if (privBytes.Length != 32)
            {
                error = $"VapidPrivateKey must be 32-byte P-256 scalar (got {privBytes.Length} bytes).";
                return false;
            }

            var pubX = pubBytes[1..33];
            var pubY = pubBytes[33..65];

            var fullParams = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = privBytes,
                Q = new ECPoint { X = pubX, Y = pubY }
            };

            var pubOnlyParams = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = pubX, Y = pubY }
            };

            // Verify mathematically that private scalar D corresponds to public point Q
            using var privEcdsa = ECDsa.Create(fullParams);
            using var pubEcdsa = ECDsa.Create(pubOnlyParams);
            var probe = "vapid-key-check"u8.ToArray();
            var sig = privEcdsa.SignData(probe, HashAlgorithmName.SHA256);
            if (!pubEcdsa.VerifyData(probe, sig, HashAlgorithmName.SHA256))
            {
                error = "VapidPrivateKey does not match VapidPublicKey.";
                return false;
            }

            ecParameters = fullParams;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            error = $"Invalid VAPID key pair: {ex.Message}";
            return false;
        }
    }

    internal static byte[] EncodeUncompressedPoint(ECPoint point)
    {
        if (point.X == null || point.Y == null)
            throw new CryptographicException("EC point coordinates are missing.");

        var result = new byte[65];
        result[0] = 0x04;
        CopyCoordinatePadded(point.X, result.AsSpan(1, 32));
        CopyCoordinatePadded(point.Y, result.AsSpan(33, 32));
        return result;
    }

    private static void CopyCoordinatePadded(byte[] coord, Span<byte> dest)
    {
        if (coord.Length == 32)
        {
            coord.CopyTo(dest);
        }
        else if (coord.Length < 32)
        {
            dest.Clear();
            coord.CopyTo(dest[(32 - coord.Length)..]);
        }
        else
        {
            throw new CryptographicException($"Unexpected P-256 coordinate length {coord.Length}.");
        }
    }

    internal static string Base64UrlEncode(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] Base64UrlDecode(string input)
    {
        var base64 = input.Trim().Replace('-', '+').Replace('_', '/');
        switch (base64.Length % 4)
        {
            case 2: base64 += "=="; break;
            case 3: base64 += "="; break;
            case 1: throw new FormatException("Invalid base64url string length.");
        }
        return Convert.FromBase64String(base64);
    }

    private static async Task<string> ReadSnippetAsync(HttpResponseMessage response)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync();
            return Truncate(body.Replace('\r', ' ').Replace('\n', ' ').Trim(), 160);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "...";
}
