using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiChatApp.Data;
using AiChatApp.Models;
using AiChatApp.Services;
using Fido2NetLib;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiChatApp.Tests;

/// <summary>
/// End-to-end WebAuthn ceremonies against PasskeyService using a software authenticator
/// (ES256 key, "none" attestation) — real signatures, real Fido2 verification, real SQLite.
/// </summary>
public class PasskeyServiceTests : IDisposable
{
    private const string RpId = "ai.0101.click";
    private const string Origin = "https://ai.0101.click";

    private readonly SqliteConnection _conn;
    private readonly AppDbContext _db;
    private readonly PasskeyService _svc;
    private readonly User _user;

    public PasskeyServiceTests()
    {
        _conn = new SqliteConnection("DataSource=:memory:");
        _conn.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_conn).Options);
        _db.Database.EnsureCreated();
        _user = new User { Username = "alice", PasswordHash = "x", IsActive = true };
        _db.Users.Add(_user);
        _db.SaveChanges();

        var fido2 = new Fido2(new Fido2Configuration
        {
            ServerDomain = RpId,
            ServerName = "AiChatApp",
            Origins = new HashSet<string> { Origin }
        });
        _svc = new PasskeyService(fido2, _db, new MemoryCache(new MemoryCacheOptions()), NullLogger<PasskeyService>.Instance);
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
    }

    // ---------- software authenticator ----------

    private sealed class SoftAuthenticator(byte[]? credentialId = null)
    {
        public ECDsa Key { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public byte[] CredentialId { get; } = credentialId ?? RandomNumberGenerator.GetBytes(32);
        public uint Counter { get; set; }
        public byte[]? UserHandle { get; set; }
    }

    private static string B64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] ClientData(string type, byte[] challenge, string origin) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type, challenge = B64Url(challenge), origin, crossOrigin = false }));

    private static byte[] RpIdHash() => SHA256.HashData(Encoding.UTF8.GetBytes(RpId));

    private static byte[] BigEndian(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    private static byte[] CoseKey(ECDsa key)
    {
        var p = key.ExportParameters(false);
        var w = new CborWriter(CborConformanceMode.Ctap2Canonical);
        w.WriteStartMap(5);
        w.WriteInt32(1); w.WriteInt32(2);    // kty: EC2
        w.WriteInt32(3); w.WriteInt32(-7);   // alg: ES256
        w.WriteInt32(-1); w.WriteInt32(1);   // crv: P-256
        w.WriteInt32(-2); w.WriteByteString(p.Q.X!);
        w.WriteInt32(-3); w.WriteByteString(p.Q.Y!);
        w.WriteEndMap();
        return w.Encode();
    }

    private static AuthenticatorAttestationRawResponse MakeAttestation(SoftAuthenticator a, CredentialCreateOptions options, string origin = Origin)
    {
        a.UserHandle = options.User.Id;
        var authData = new List<byte>();
        authData.AddRange(RpIdHash());
        authData.Add(0x01 | 0x04 | 0x40); // UP | UV | AT
        authData.AddRange(BigEndian(a.Counter));
        authData.AddRange(new byte[16]); // AAGUID
        authData.Add((byte)(a.CredentialId.Length >> 8));
        authData.Add((byte)a.CredentialId.Length);
        authData.AddRange(a.CredentialId);
        authData.AddRange(CoseKey(a.Key));

        var w = new CborWriter(CborConformanceMode.Ctap2Canonical);
        w.WriteStartMap(3);
        w.WriteTextString("fmt"); w.WriteTextString("none");
        w.WriteTextString("attStmt"); w.WriteStartMap(0); w.WriteEndMap();
        w.WriteTextString("authData"); w.WriteByteString(authData.ToArray());
        w.WriteEndMap();

        var json = JsonSerializer.Serialize(new
        {
            id = B64Url(a.CredentialId),
            rawId = B64Url(a.CredentialId),
            type = "public-key",
            response = new
            {
                attestationObject = B64Url(w.Encode()),
                clientDataJSON = B64Url(ClientData("webauthn.create", options.Challenge, origin)),
                transports = new[] { "internal" }
            },
            clientExtensionResults = new { }
        });
        return JsonSerializer.Deserialize<AuthenticatorAttestationRawResponse>(json)!;
    }

    private static AuthenticatorAssertionRawResponse MakeAssertion(SoftAuthenticator a, AssertionOptions options, string origin = Origin, uint? counter = null)
    {
        a.Counter = counter ?? a.Counter + 1;
        var authData = new List<byte>();
        authData.AddRange(RpIdHash());
        authData.Add(0x01 | 0x04); // UP | UV
        authData.AddRange(BigEndian(a.Counter));
        var authBytes = authData.ToArray();
        var clientData = ClientData("webauthn.get", options.Challenge, origin);
        var signed = authBytes.Concat(SHA256.HashData(clientData)).ToArray();
        var sig = a.Key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

        var json = JsonSerializer.Serialize(new
        {
            id = B64Url(a.CredentialId),
            rawId = B64Url(a.CredentialId),
            type = "public-key",
            response = new
            {
                authenticatorData = B64Url(authBytes),
                clientDataJSON = B64Url(clientData),
                signature = B64Url(sig),
                userHandle = a.UserHandle != null ? B64Url(a.UserHandle) : null
            },
            clientExtensionResults = new { }
        });
        return JsonSerializer.Deserialize<AuthenticatorAssertionRawResponse>(json)!;
    }

    private async Task<SoftAuthenticator> RegisterAsync(User user)
    {
        var a = new SoftAuthenticator();
        var options = await _svc.GenerateRegistrationOptionsAsync(user);
        await _svc.CompleteRegistrationAsync(user, MakeAttestation(a, options), "Test Device");
        return a;
    }

    // ---------- tests ----------

    [Fact]
    public async Task Register_Then_Login_RoundTrip_UpdatesCounterAndLastLogin()
    {
        var a = await RegisterAsync(_user);

        var stored = await _db.UserPasskeys.SingleAsync();
        Assert.Equal(_user.Id, stored.UserId);
        Assert.Equal("Test Device", stored.DeviceName);
        Assert.Equal(a.CredentialId, stored.CredentialId);

        var flow = await _svc.GenerateAssertionOptionsAsync(); // discoverable: no username
        Assert.Empty(flow.Options.AllowCredentials ?? new List<Fido2NetLib.Objects.PublicKeyCredentialDescriptor>());
        var (user, passkey) = await _svc.CompleteAssertionAsync(flow.FlowId, MakeAssertion(a, flow.Options));

        Assert.Equal(_user.Id, user.Id);
        Assert.Equal(a.Counter, passkey.SignatureCounter);
        Assert.NotNull(user.LastLoginAt);
    }

    [Fact]
    public async Task AssertionOptions_WithUsername_ListsOnlyThatUsersCredentials()
    {
        var a = await RegisterAsync(_user);
        var flow = await _svc.GenerateAssertionOptionsAsync("alice");
        var allowed = Assert.Single(flow.Options.AllowCredentials!);
        Assert.Equal(a.CredentialId, allowed.Id);
    }

    [Fact]
    public async Task Assertion_FlowId_IsSingleUse()
    {
        var a = await RegisterAsync(_user);
        var flow = await _svc.GenerateAssertionOptionsAsync();
        await _svc.CompleteAssertionAsync(flow.FlowId, MakeAssertion(a, flow.Options));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _svc.CompleteAssertionAsync(flow.FlowId, MakeAssertion(a, flow.Options)));
    }

    [Fact]
    public async Task Assertion_FromPhishingOrigin_IsRejected()
    {
        var a = await RegisterAsync(_user);
        var flow = await _svc.GenerateAssertionOptionsAsync();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            _svc.CompleteAssertionAsync(flow.FlowId, MakeAssertion(a, flow.Options, origin: "https://ai-0101.click.evil.example")));
        Assert.Null((await _db.Users.FindAsync(_user.Id))!.LastLoginAt);
    }

    [Fact]
    public async Task Assertion_WithTamperedSignature_IsRejected()
    {
        var a = await RegisterAsync(_user);
        var flow = await _svc.GenerateAssertionOptionsAsync();
        // Attacker knows the credential id and user handle but not the private key.
        var forger = new SoftAuthenticator(a.CredentialId) { UserHandle = a.UserHandle, Counter = a.Counter };
        var forged = MakeAssertion(forger, flow.Options);
        await Assert.ThrowsAnyAsync<Exception>(() => _svc.CompleteAssertionAsync(flow.FlowId, forged));
    }

    [Fact]
    public async Task Assertion_WithCounterRollback_IsRejected_AsClonedAuthenticator()
    {
        var a = await RegisterAsync(_user);
        var f1 = await _svc.GenerateAssertionOptionsAsync();
        await _svc.CompleteAssertionAsync(f1.FlowId, MakeAssertion(a, f1.Options, counter: 10));

        var f2 = await _svc.GenerateAssertionOptionsAsync();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            _svc.CompleteAssertionAsync(f2.FlowId, MakeAssertion(a, f2.Options, counter: 5)));
        Assert.Equal(10u, (await _db.UserPasskeys.SingleAsync()).SignatureCounter);
    }

    [Fact]
    public async Task Assertion_ForDisabledUser_IsRejected()
    {
        var a = await RegisterAsync(_user);
        _user.IsActive = false;
        await _db.SaveChangesAsync();

        var flow = await _svc.GenerateAssertionOptionsAsync();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _svc.CompleteAssertionAsync(flow.FlowId, MakeAssertion(a, flow.Options)));
        Assert.Contains("disabled", ex.Message);
    }

    [Fact]
    public async Task Registration_WithoutPendingOptions_IsRejected()
    {
        var a = new SoftAuthenticator();
        var options = await _svc.GenerateRegistrationOptionsAsync(_user);
        var att = MakeAttestation(a, options);
        await _svc.CompleteRegistrationAsync(_user, att, null); // consumes the cached options

        await Assert.ThrowsAsync<InvalidOperationException>(() => _svc.CompleteRegistrationAsync(_user, att, null));
        Assert.Equal(1, await _db.UserPasskeys.CountAsync());
    }

    [Fact]
    public async Task Registration_ExcludesAlreadyRegisteredCredentials()
    {
        var a = await RegisterAsync(_user);
        var options = await _svc.GenerateRegistrationOptionsAsync(_user);
        var excluded = Assert.Single(options.ExcludeCredentials);
        Assert.Equal(a.CredentialId, excluded.Id);
    }

    [Fact]
    public async Task Delete_OnlyRemovesOwnPasskey()
    {
        await RegisterAsync(_user);
        var bob = new User { Username = "bob", PasswordHash = "x", IsActive = true };
        _db.Users.Add(bob);
        await _db.SaveChangesAsync();
        var pk = await _db.UserPasskeys.SingleAsync();

        Assert.False(await _svc.DeletePasskeyAsync(bob.Id, pk.Id));
        Assert.Equal(1, await _db.UserPasskeys.CountAsync());
        Assert.True(await _svc.DeletePasskeyAsync(_user.Id, pk.Id));
        Assert.Equal(0, await _db.UserPasskeys.CountAsync());
    }

    [Fact]
    public async Task FrontendPayloadShape_IsAccepted_ViaAspNetWebJson()
    {
        // Exactly what wwwroot/js/app.js and login.html send: no clientExtensionResults / transports,
        // bound by minimal-API model binding (JsonSerializerDefaults.Web).
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var a = new SoftAuthenticator();
        var reg = await _svc.GenerateRegistrationOptionsAsync(_user);
        var att = MakeAttestation(a, reg);
        var attJson = JsonSerializer.Serialize(new
        {
            id = B64Url(a.CredentialId), rawId = B64Url(a.CredentialId), type = "public-key",
            response = new { clientDataJSON = B64Url(att.Response.ClientDataJson), attestationObject = B64Url(att.Response.AttestationObject) }
        });
        await _svc.CompleteRegistrationAsync(_user, JsonSerializer.Deserialize<AuthenticatorAttestationRawResponse>(attJson, web)!, "Browser");

        var flow = await _svc.GenerateAssertionOptionsAsync();
        // the options JSON the endpoint returns must round-trip through the browser code path (challenge is base64url)
        using var optDoc = JsonDocument.Parse(flow.Options.ToJson());
        Assert.Equal(B64Url(flow.Options.Challenge), optDoc.RootElement.GetProperty("challenge").GetString());

        var asr = MakeAssertion(a, flow.Options);
        var asrJson = JsonSerializer.Serialize(new
        {
            id = B64Url(a.CredentialId), rawId = B64Url(a.CredentialId), type = "public-key",
            response = new
            {
                clientDataJSON = B64Url(asr.Response.ClientDataJson),
                authenticatorData = B64Url(asr.Response.AuthenticatorData),
                signature = B64Url(asr.Response.Signature),
                userHandle = B64Url(asr.Response.UserHandle!)
            }
        });
        var (user, _) = await _svc.CompleteAssertionAsync(flow.FlowId, JsonSerializer.Deserialize<AuthenticatorAssertionRawResponse>(asrJson, web)!);
        Assert.Equal(_user.Id, user.Id);
    }
}
