using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiChatApp.Data;
using AiChatApp.Models;
using AiChatApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiChatApp.Tests;

public class WebPushServiceTests : IDisposable
{
    private readonly SqliteConnection _conn;
    private readonly ServiceProvider _serviceProvider;
    private readonly User _user;

    public WebPushServiceTests()
    {
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(opts => opts.UseSqlite(_conn));
        _serviceProvider = services.BuildServiceProvider();

        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        _user = new User { Username = "push-test-user", PasswordHash = "hash", IsActive = true };
        db.Users.Add(_user);
        db.SaveChanges();
    }

    public void Dispose()
    {
        _serviceProvider.Dispose();
        _conn.Dispose();
    }

    [Fact]
    public void EncryptPayloadRfc8291_MatchesOfficialRfc8291AppendixATestVector()
    {
        // RFC 8291 Section 5 & Appendix A test vector
        var salt = WebPushService.Base64UrlDecode("DGv6ra1nlYgDCS1FRnbzlw");
        const string uaPrivateB64 = "q1dXpw3UpT5VOmu_cf_v6ih07Aems3njxI-JWgLcM94";
        const string uaPublicB64 = "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4";
        const string authB64 = "BTBZMqHH6r4Tts7J_aSIgg";
        const string asPrivateB64 = "yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw";
        const string asPublicB64 = "BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8";
        var plaintext = Encoding.UTF8.GetBytes("When I grow up, I want to be a watermelon");

        var asPublicBytes = WebPushService.Base64UrlDecode(asPublicB64);
        var asParams = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = WebPushService.Base64UrlDecode(asPrivateB64),
            Q = new ECPoint
            {
                X = asPublicBytes[1..33],
                Y = asPublicBytes[33..65]
            }
        };

        var actual = WebPushService.EncryptPayloadRfc8291(
            plaintext,
            uaPublicB64,
            authB64,
            saltOverride: salt,
            ephemeralKeyOverride: asParams);

        const string expectedRfc8291PayloadB64 =
            "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27ml" +
            "mlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPT" +
            "pK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN";

        Assert.Equal(expectedRfc8291PayloadB64, WebPushService.Base64UrlEncode(actual));

        // Also verify full AEAD decryption using receiver private key
        var decrypted = DecryptPayloadRfc8291(
            actual,
            WebPushService.Base64UrlDecode(uaPrivateB64),
            WebPushService.Base64UrlDecode(uaPublicB64),
            WebPushService.Base64UrlDecode(authB64));
        Assert.Equal("When I grow up, I want to be a watermelon", Encoding.UTF8.GetString(decrypted));
    }

    [Fact]
    public void EncryptPayloadRfc8291_RandomEphemeral_RoundTripsWithSubscriberPrivateKey()
    {
        using var subscriberKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var subParams = subscriberKey.ExportParameters(true);
        var uaPublic = WebPushService.EncodeUncompressedPoint(subParams.Q);
        var authSecret = RandomNumberGenerator.GetBytes(16);

        var plaintext = Encoding.UTF8.GetBytes("""{"title":"Hello","body":"日本語テスト 🎉"}""");

        var encrypted = WebPushService.EncryptPayloadRfc8291(
            plaintext,
            WebPushService.Base64UrlEncode(uaPublic),
            WebPushService.Base64UrlEncode(authSecret));

        Assert.Equal(16 + 4 + 1 + 65 + plaintext.Length + 1 + 16, encrypted.Length);
        Assert.Equal(4096u, BinaryPrimitives.ReadUInt32BigEndian(encrypted.AsSpan(16, 4)));
        Assert.Equal(65, encrypted[20]);

        var decrypted = DecryptPayloadRfc8291(encrypted, subParams.D!, uaPublic, authSecret);
        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public void BuildVapidAuthorizationHeader_ProducesValidEs256Jwt()
    {
        var (pubB64, privB64) = GenerateVapidKeys();
        var service = CreateService(pubB64, privB64, "mailto:admin@localhost");

        Assert.True(service.IsConfigured);
        Assert.True(service.IsSubjectValid);
        Assert.Equal(pubB64, service.GetPublicKey());

        var fixedNow = new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);
        var endpoint = new Uri("https://web.push.apple.com/QBSabc123");
        var headerValue = service.BuildVapidAuthorizationHeader(endpoint, fixedNow);

        Assert.StartsWith("vapid t=", headerValue);
        var parts = headerValue["vapid ".Length..].Split(", ");
        Assert.Equal(2, parts.Length);
        Assert.StartsWith("t=", parts[0]);
        Assert.Equal($"k={pubB64}", parts[1]);

        var jwt = parts[0][2..];
        var jwtSegments = jwt.Split('.');
        Assert.Equal(3, jwtSegments.Length);

        var jwtHeader = JsonDocument.Parse(WebPushService.Base64UrlDecode(jwtSegments[0])).RootElement;
        Assert.Equal("JWT", jwtHeader.GetProperty("typ").GetString());
        Assert.Equal("ES256", jwtHeader.GetProperty("alg").GetString());

        var jwtPayload = JsonDocument.Parse(WebPushService.Base64UrlDecode(jwtSegments[1])).RootElement;
        Assert.Equal("https://web.push.apple.com", jwtPayload.GetProperty("aud").GetString());
        Assert.Equal(fixedNow.AddHours(12).ToUnixTimeSeconds(), jwtPayload.GetProperty("exp").GetInt64());
        Assert.Equal("mailto:admin@localhost", jwtPayload.GetProperty("sub").GetString());

        // Cryptographically verify ES256 signature with VAPID public key
        var pubBytes = WebPushService.Base64UrlDecode(pubB64);
        using var verifier = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = pubBytes[1..33], Y = pubBytes[33..65] }
        });
        var signingInput = Encoding.ASCII.GetBytes($"{jwtSegments[0]}.{jwtSegments[1]}");
        var signature = WebPushService.Base64UrlDecode(jwtSegments[2]);
        Assert.Equal(64, signature.Length);
        Assert.True(verifier.VerifyData(
            signingInput,
            signature,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public void KeyAndSubjectValidation_DetectsMismatchAndInvalidSubjects()
    {
        var (pub1, _) = GenerateVapidKeys();
        var (_, priv2) = GenerateVapidKeys();

        var mismatched = CreateService(pub1, priv2, "mailto:admin@example.com");
        Assert.False(mismatched.IsConfigured);
        Assert.False(mismatched.IsSubjectValid);
        Assert.Equal(string.Empty, mismatched.GetPublicKey());

        var (pubOk, privOk) = GenerateVapidKeys();
        var validHttps = CreateService(pubOk, privOk, "https://ai.0101.click");
        Assert.True(validHttps.IsConfigured);
        Assert.True(validHttps.IsSubjectValid);

        var defaultSubject = CreateService(pubOk, privOk, null);
        Assert.True(defaultSubject.IsConfigured);
        Assert.True(defaultSubject.IsSubjectValid);
        Assert.Equal("mailto:admin@localhost", defaultSubject.VapidSubject);
    }

    [Fact]
    public async Task SendNotificationWithResultAsync_Handles201_410_403_And500()
    {
        var (vapidPub, vapidPriv) = GenerateVapidKeys();

        using var subKey201 = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var subParams201 = subKey201.ExportParameters(true);
        var subPub201 = WebPushService.EncodeUncompressedPoint(subParams201.Q);
        var subAuth201 = RandomNumberGenerator.GetBytes(16);

        // Seed 4 subscriptions for the user
        const string endpoint201 = "https://push.example.test/ok";
        const string endpoint410 = "https://push.example.test/gone";
        const string endpoint403 = "https://push.example.test/forbidden";
        const string endpoint500 = "https://push.example.test/error";

        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            foreach (var ep in new[] { endpoint201, endpoint410, endpoint403, endpoint500 })
            {
                db.PushSubscriptions.Add(new PushSubscription
                {
                    UserId = _user.Id,
                    Endpoint = ep,
                    P256dh = WebPushService.Base64UrlEncode(subPub201),
                    Auth = WebPushService.Base64UrlEncode(subAuth201)
                });
            }
            await db.SaveChangesAsync();
        }

        byte[]? captured201Body = null;
        string? capturedAuthHeader = null;
        string? capturedTtl = null;
        string? capturedUrgency = null;
        string? capturedContentEncoding = null;
        string? capturedContentType = null;

        var handler = new StubHttpMessageHandler(async req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == endpoint201)
            {
                captured201Body = await req.Content!.ReadAsByteArrayAsync();
                capturedAuthHeader = req.Headers.GetValues("Authorization").Single();
                capturedTtl = req.Headers.GetValues("TTL").Single();
                capturedUrgency = req.Headers.GetValues("Urgency").Single();
                capturedContentEncoding = string.Join(",", req.Content.Headers.ContentEncoding);
                capturedContentType = req.Content.Headers.ContentType?.MediaType;
                return new HttpResponseMessage(HttpStatusCode.Created);
            }
            if (url == endpoint410)
            {
                return new HttpResponseMessage(HttpStatusCode.Gone)
                {
                    Content = new StringContent("Subscription expired")
                };
            }
            if (url == endpoint403)
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("BadJwtToken")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("Upstream failure")
            };
        });

        var service = CreateService(vapidPub, vapidPriv, "mailto:admin@localhost", new HttpClient(handler));

        var result = await service.SendNotificationWithResultAsync(_user.Id, "Build Ready", "Everything succeeded", "/chat/42");

        Assert.Equal(4, result.Total);
        Assert.Equal(1, result.Succeeded);
        Assert.Equal(1, result.Failed);
        Assert.Equal(2, result.Removed); // 410 + 403
        Assert.Equal(2, result.Errors.Count); // 403 + 500
        Assert.Contains(result.Errors, e => e.Contains("403") && e.Contains("BadJwtToken"));
        Assert.Contains(result.Errors, e => e.Contains("500") && e.Contains("Upstream failure"));

        // Verify outgoing HTTP headers and decrypt payload sent to 201 endpoint
        Assert.NotNull(captured201Body);
        Assert.StartsWith("vapid t=", capturedAuthHeader);
        Assert.Equal("86400", capturedTtl);
        Assert.Equal("high", capturedUrgency);
        Assert.Equal("aes128gcm", capturedContentEncoding);
        Assert.Equal("application/octet-stream", capturedContentType);

        var decryptedBytes = DecryptPayloadRfc8291(captured201Body!, subParams201.D!, subPub201, subAuth201);
        var payloadDoc = JsonDocument.Parse(decryptedBytes).RootElement;
        Assert.Equal("Build Ready", payloadDoc.GetProperty("title").GetString());
        Assert.Equal("Everything succeeded", payloadDoc.GetProperty("body").GetString());
        Assert.Equal("/chat/42", payloadDoc.GetProperty("url").GetString());
        Assert.Equal("/icons/icon-192.png", payloadDoc.GetProperty("icon").GetString());
        Assert.Equal("/icons/badge-72.png", payloadDoc.GetProperty("badge").GetString());
        Assert.Equal("aichat-notification", payloadDoc.GetProperty("tag").GetString());

        // Verify DB state: 410 and 403 deleted, 201 and 500 remain
        using (var scope = _serviceProvider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var remaining = await db.PushSubscriptions
                .Where(s => s.UserId == _user.Id)
                .Select(s => s.Endpoint)
                .OrderBy(e => e)
                .ToListAsync();
            Assert.Equal(new[] { endpoint500, endpoint201 }, remaining);
        }
    }

    private WebPushService CreateService(
        string? publicKey,
        string? privateKey,
        string? subject,
        HttpClient? httpClient = null)
    {
        var dict = new Dictionary<string, string?>();
        if (publicKey != null) dict["WebPush:VapidPublicKey"] = publicKey;
        if (privateKey != null) dict["WebPush:VapidPrivateKey"] = privateKey;
        if (subject != null) dict["WebPush:VapidSubject"] = subject;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(dict)
            .Build();

        return httpClient != null
            ? new WebPushService(config, _serviceProvider, NullLogger<WebPushService>.Instance, httpClient)
            : new WebPushService(config, _serviceProvider, NullLogger<WebPushService>.Instance);
    }

    private static (string PublicKey, string PrivateKey) GenerateVapidKeys()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ecdsa.ExportParameters(true);
        var pub = WebPushService.EncodeUncompressedPoint(p.Q);
        return (WebPushService.Base64UrlEncode(pub), WebPushService.Base64UrlEncode(p.D!));
    }

    private static byte[] DecryptPayloadRfc8291(
        byte[] encrypted,
        byte[] uaPrivateD,
        byte[] uaPublic,
        byte[] authSecret)
    {
        var salt = encrypted[..16];
        var keyIdLen = encrypted[20];
        Assert.Equal(65, keyIdLen);
        var asPublic = encrypted[21..(21 + 65)];
        const int headerLen = 16 + 4 + 1 + 65;
        var ciphertext = encrypted[headerLen..^16];
        var tag = encrypted[^16..];

        using var uaEcdh = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = uaPrivateD,
            Q = new ECPoint { X = uaPublic[1..33], Y = uaPublic[33..65] }
        });
        using var asEcdh = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..65] }
        });

        var ecdhSecret = uaEcdh.DeriveRawSecretAgreement(asEcdh.PublicKey);
        var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, ecdhSecret, authSecret);

        var prefix = "WebPush: info\0"u8.ToArray();
        var keyInfo = new byte[prefix.Length + uaPublic.Length + asPublic.Length];
        Buffer.BlockCopy(prefix, 0, keyInfo, 0, prefix.Length);
        Buffer.BlockCopy(uaPublic, 0, keyInfo, prefix.Length, uaPublic.Length);
        Buffer.BlockCopy(asPublic, 0, keyInfo, prefix.Length + uaPublic.Length, asPublic.Length);

        var ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);
        var prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
        var cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, "Content-Encoding: nonce\0"u8.ToArray());

        var record = new byte[ciphertext.Length];
        using (var aesGcm = new AesGcm(cek, 16))
        {
            aesGcm.Decrypt(nonce, ciphertext, tag, record);
        }

        // Strip RFC 8188 final-record delimiter 0x02 and any trailing 0x00 padding
        var idx = record.Length - 1;
        while (idx >= 0 && record[idx] == 0x00) idx--;
        Assert.True(idx >= 0 && record[idx] == 0x02, "Expected 0x02 record delimiter.");
        return record[..idx];
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }
}
