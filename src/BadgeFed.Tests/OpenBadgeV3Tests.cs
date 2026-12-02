using System.Net;
using System.Data.SQLite;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ActivityPubDotNet.Core;
using BadgeFed.Models;
using BadgeFed.Services;
using Xunit;

namespace BadgeFed.Tests;

public sealed class OpenBadgeV3Tests : IDisposable
{
    private readonly RSA _key = RSA.Create(2048);
    private readonly OpenBadgeService _issuer;
    private readonly Actor _actor;
    private readonly BadgeRecord _grant;
    private readonly ActivityPubNote _note;
    private readonly FakeFederationHandler _handler = new();
    private readonly HttpClient _client;
    private readonly OpenBadgeV3ImportService _verifier;

    public OpenBadgeV3Tests()
    {
        _issuer = new OpenBadgeService((LocalScopedDb)RuntimeHelpers.GetUninitializedObject(typeof(LocalScopedDb)));
        _actor = new Actor
        {
            Domain = "issuer.example",
            Username = "alice",
            FullName = "Alice",
            InformationUri = "https://issuer.example/website",
            PrivateKeyPem = _key.ExportPkcs8PrivateKeyPem(),
            PublicKeyPem = _key.ExportSubjectPublicKeyInfoPem()
        };
        _grant = new BadgeRecord
        {
            Actor = _actor,
            NoteId = "https://issuer.example/grant/123",
            IssuedToSubjectUri = "https://social.example/users/bob",
            IssuedOn = DateTime.UtcNow.AddMinutes(-1),
            AcceptedOn = DateTime.UtcNow,
            Badge = new Badge
            {
                Id = 7,
                Title = "Example badge",
                Description = "An example",
                EarningCriteria = "Complete the example",
                Image = "/badge.png"
            }
        };
        _note = new ActivityPubNote { Id = _grant.NoteId, AttributedTo = _actor.Uri!.ToString() };
        var profile = JsonSerializer.SerializeToElement(_issuer.GetV3IssuerObject(_actor));
        var jwk = JsonSerializer.SerializeToElement(_issuer.GetV3PublicJwk(_actor));
        _handler.Documents[profile.GetProperty("id").GetString()!] = profile.GetRawText();
        _handler.Documents[jwk.GetProperty("kid").GetString()!] = jwk.GetRawText();
        _handler.Documents[_note.AttributedTo] = JsonSerializer.Serialize(new
        {
            id = _note.AttributedTo,
            publicKey = new { owner = _note.AttributedTo, publicKeyPem = _actor.PublicKeyPem }
        });
        _client = new HttpClient(_handler);
        _verifier = new OpenBadgeV3ImportService(_client);
    }

    [Fact]
    public async Task GivenSignedGrant_WhenVerified_MapsActivityPubIdentitiesAndNote()
    {
        var token = _issuer.GetV3CredentialJwt(_grant);
        var record = await _verifier.VerifyAsync(token, _note);

        Assert.Equal(_note.Id, record.NoteId);
        Assert.Equal(_note.AttributedTo, record.IssuedBy);
        Assert.Equal(_grant.IssuedToSubjectUri, record.IssuedToSubjectUri);
        Assert.Equal(_grant.Badge.Title, record.Title);
        Assert.Equal("https://issuer.example/badge.png", record.Image);
        Assert.True(record.IsExternal);
        using var payload = JsonDocument.Parse(Decode(token.Split('.')[1]));
        var vc = payload.RootElement.GetProperty("vc");
        Assert.Equal(_note.AttributedTo, vc.GetProperty("issuer").GetProperty("url").GetString());
        Assert.Equal(_grant.IssuedToSubjectUri, payload.RootElement.GetProperty("sub").GetString());
        Assert.Equal(_note.Id, vc.GetProperty("badgefedActivityPubNote").GetString());
        Assert.Equal("Image", vc.GetProperty("credentialSubject").GetProperty("achievement").GetProperty("image").GetProperty("type").GetString());
    }

    [Fact]
    public async Task GivenChangedPayload_WhenVerified_RejectsSignature()
    {
        var token = RewritePayload(_issuer.GetV3CredentialJwt(_grant), payload =>
            payload["vc"]!["credentialSubject"]!["achievement"]!["name"] = "Altered badge", sign: false);

        await Assert.ThrowsAsync<InvalidDataException>(() => _verifier.VerifyAsync(token, _note));
    }

    [Fact]
    public async Task GivenDifferentNote_WhenVerified_RejectsBinding()
    {
        _note.Id = "https://issuer.example/grant/different";
        await Assert.ThrowsAsync<InvalidDataException>(() => _verifier.VerifyAsync(_issuer.GetV3CredentialJwt(_grant), _note));
    }

    [Fact]
    public async Task GivenDifferentActorKey_WhenVerified_RejectsCredential()
    {
        using var anotherKey = RSA.Create(2048);
        _handler.Documents[_note.AttributedTo] = JsonSerializer.Serialize(new
        {
            id = _note.AttributedTo,
            publicKey = new { owner = _note.AttributedTo, publicKeyPem = anotherKey.ExportSubjectPublicKeyInfoPem() }
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => _verifier.VerifyAsync(_issuer.GetV3CredentialJwt(_grant), _note));
    }

    [Fact]
    public async Task GivenMismatchedSubjectClaim_WhenVerified_RejectsCredential()
    {
        var token = RewritePayload(_issuer.GetV3CredentialJwt(_grant), payload =>
            payload["sub"] = "https://social.example/users/other", sign: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => _verifier.VerifyAsync(token, _note));
    }

    [Fact]
    public async Task GivenUnsupportedStatus_WhenVerified_RejectsCredential()
    {
        var token = RewritePayload(_issuer.GetV3CredentialJwt(_grant), payload =>
            payload["vc"]!["credentialStatus"] = new JsonObject { ["type"] = "BitstringStatusListEntry" }, sign: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => _verifier.VerifyAsync(token, _note));
    }

    [Fact]
    public async Task GivenInvalidValidityClaim_WhenVerified_RejectsCredential()
    {
        var token = RewritePayload(_issuer.GetV3CredentialJwt(_grant), payload =>
            payload["nbf"] = "not-a-number", sign: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => _verifier.VerifyAsync(token, _note));
    }

    [Fact]
    public async Task GivenAwardDateWithoutTimezone_WhenVerified_RejectsCredential()
    {
        var token = RewritePayload(_issuer.GetV3CredentialJwt(_grant), payload =>
            payload["vc"]!["awardedDate"] = "2024-01-01", sign: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => _verifier.VerifyAsync(token, _note));
    }

    [Fact]
    public async Task GivenContextRedefinition_WhenVerified_RejectsCredential()
    {
        var token = RewritePayload(_issuer.GetV3CredentialJwt(_grant), payload =>
            payload["vc"]!["@context"]![2]!["issuer"] = "https://example.org/different", sign: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => _verifier.VerifyAsync(token, _note));
    }

    [Fact]
    public async Task GivenInvalidV3AndLegacyAttachment_WhenProcessed_DoesNotFallBack()
    {
        _note.Attachment.Add(new { type = "Document", mediaType = "application/vc+jwt", content = "invalid" });
        _note.Attachment.Add(new Dictionary<string, object> { ["@context"] = "https://w3id.org/openbadges/v2" });
        var processor = (BadgeProcessor)RuntimeHelpers.GetUninitializedObject(typeof(BadgeProcessor));
        var db = (LocalScopedDb)RuntimeHelpers.GetUninitializedObject(typeof(LocalScopedDb));
        var service = new ExternalBadgeService(processor, _verifier);

        var records = await service.ProcessExternalBadge(_note, db);

        Assert.Empty(records);
    }

    [Fact]
    public async Task GivenAcceptedGrant_WhenFederated_ImportsOnceThroughCreate()
    {
        using var fixture = new TestDatabase();
        using (var connection = fixture.Db.GetConnection())
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Badge (Id, Title, Description, IssuedBy, Image, EarningCriteria, BadgeType, OwnerId)
                VALUES (7, 'Example badge', 'An example', 1, '/badge.png', 'Complete the example', 'Badge', 'test');
                """;
            command.ExecuteNonQuery();
        }

        _grant.Title = _grant.Badge.Title;
        var issuer = new OpenBadgeService(fixture.Db);
        var badgeService = new BadgeService(fixture.Db, issuer);
        var generated = badgeService.GetNoteFromBadgeRecord(_grant);
        var json = JsonSerializer.SerializeToElement(generated, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        var attachments = json.GetProperty("attachment").EnumerateArray().ToArray();
        var assertion = Assert.Single(attachments, item =>
            item.TryGetProperty("type", out var type) && type.GetString() == "Assertion");
        Assert.Equal("https://w3id.org/openbadges/v2", assertion.GetProperty("@context").GetString());
        var document = Assert.Single(attachments, item =>
            item.TryGetProperty("mediaType", out var mediaType) && mediaType.GetString() == "application/vc+jwt");
        var token = document.GetProperty("content").GetString()!;
        await _verifier.VerifyAsync(token, generated);

        var processor = new BadgeProcessor(fixture.Db, badgeService);
        var external = new ExternalBadgeService(processor, _verifier);
        var create = new CreateNoteService(new RepliesService(), external);
        var message = new InboxMessage { Type = "Create", Actor = generated.AttributedTo, Object = json };

        var first = await create.ProcessMessage(message, fixture.Db);
        var second = await create.ProcessMessage(message, fixture.Db);
        var tampered = JsonNode.Parse(json.GetRawText())!;
        var jwtDocument = tampered["attachment"]!.AsArray().First(item =>
            item?["mediaType"]?.GetValue<string>() == "application/vc+jwt")!;
        jwtDocument["content"] = RewritePayload(token, payload =>
            payload["vc"]!["credentialSubject"]!["achievement"]!["name"] = "Altered", sign: false);
        var rejected = await create.ProcessMessage(new InboxMessage { Type = "Create", Object = tampered }, fixture.Db);

        Assert.Equal(CreateNoteResultType.ExternalBadgeProcessed, first.Type);
        Assert.Equal(first.BadgeRecord!.Id, second.BadgeRecord!.Id);
        Assert.Equal(CreateNoteResultType.NotProcessed, rejected.Type);
        var stored = fixture.Db.GetGrantByNoteId(_note.Id);
        Assert.NotNull(stored);
        Assert.True(stored.IsExternal);
        Assert.Equal(_actor.Uri!.ToString(), stored.IssuedBy);
        Assert.Equal(_grant.IssuedToSubjectUri, stored.IssuedToSubjectUri);
        using var check = fixture.Db.GetConnection();
        check.Open();
        using var count = check.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM BadgeRecord";
        Assert.Equal(1L, (long)count.ExecuteScalar());
    }

    [Fact]
    public async Task GivenEmptyAchievementText_WhenVerified_AcceptsIssuerOutput()
    {
        _grant.Badge.Description = "";
        _grant.Badge.EarningCriteria = "";
        var result = await _verifier.VerifyAsync(_issuer.GetV3CredentialJwt(_grant), _note);
        Assert.Equal("", result.Description);
        Assert.Equal("", result.EarningCriteria);
    }

    [Fact]
    public async Task GivenOversizedAchievementText_WhenVerified_RejectsBeforePersistence()
    {
        var token = RewritePayload(_issuer.GetV3CredentialJwt(_grant), payload =>
            payload["vc"]!["credentialSubject"]!["achievement"]!["description"] = new string('a', 501), sign: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => _verifier.VerifyAsync(token, _note));
    }

    [Fact]
    public async Task GivenIssuerTooLongForActivityLog_WhenVerified_RejectsBeforePersistence()
    {
        var actor = "https://issuer.example/" + new string('a', 468);
        _note.AttributedTo = actor;
        var token = RewritePayload(_issuer.GetV3CredentialJwt(_grant), payload =>
            payload["vc"]!["issuer"]!["url"] = actor, sign: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => _verifier.VerifyAsync(token, _note));
    }

    public void Dispose()
    {
        _client.Dispose();
        _key.Dispose();
    }

    private string RewritePayload(string token, Action<JsonNode> edit, bool sign)
    {
        var parts = token.Split('.');
        var payload = JsonNode.Parse(Decode(parts[1]))!;
        edit(payload);
        var signingInput = $"{parts[0]}.{Encode(Encoding.UTF8.GetBytes(payload.ToJsonString()))}";
        var signature = sign
            ? Encode(_key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            : parts[2];
        return $"{signingInput}.{signature}";
    }

    private static string Encode(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Decode(string value)
    {
        value = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(value.PadRight(value.Length + (4 - value.Length % 4) % 4, '='));
    }

    private sealed class FakeFederationHandler : HttpMessageHandler
    {
        public Dictionary<string, string> Documents { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri != null && Documents.TryGetValue(request.RequestUri.ToString(), out var json))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class TestDatabase : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"badgefed-test-{Guid.NewGuid():N}.db");
        public LocalScopedDb Db { get; }

        public TestDatabase()
        {
                using (var connection = new SQLiteConnection($"Data Source={_path};Version=3;"))
            {
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "init.sql"));
                    command.ExecuteNonQuery();
                }
                Db = new LocalScopedDb(_path[..^3]);
                var result = new DatabaseMigrationService(Db).ApplyPendingMigrations().GetAwaiter().GetResult();
                if (!result.Success)
                    throw new InvalidOperationException(result.Message);
            }

            public void Dispose()
            {
                SQLiteConnection.ClearAllPools();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                File.Delete(_path);
            }
    }
}
