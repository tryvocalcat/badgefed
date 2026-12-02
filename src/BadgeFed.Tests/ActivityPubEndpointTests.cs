using System.Data.SQLite;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using ActivityPub.Testing;
using BadgeFed.Controllers;
using BadgeFed.Models;
using BadgeFed.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BadgeFed.Tests;

/// <summary>Exercises actual MVC routing, content negotiation, and serialization without starting BadgeFed background workers.</summary>
public sealed class ActivityPubEndpointTests : IDisposable
{
    private const string ActorUrl = "https://federation.test/actors/federation.test/alice";
    private readonly string _analyticsPath = Path.Combine(Path.GetTempPath(), $"ap-analytics-{Guid.NewGuid():N}.db");
    private readonly HttpClient _client;
    private readonly LocalScopedDb _db;
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ap-badgefed-{Guid.NewGuid():N}.db");
    private readonly IHost _host;

    /// <summary>Creates isolated migrated databases and a controller-only HTTP host.</summary>
    public ActivityPubEndpointTests()
    {
        using (var connection = new SQLiteConnection($"Data Source={_dbPath};Version=3;"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "init.sql"));
            command.ExecuteNonQuery();
        }
        _db = new LocalScopedDb(_dbPath[..^3]);
        var migration = new DatabaseMigrationService(_db).ApplyPendingMigrations().GetAwaiter().GetResult();
        if (!migration.Success)
            throw new InvalidOperationException(migration.Message);
        using var key = RSA.Create(2048);
        _db.UpsertActor(new Actor
        {
            FullName = "Test Alice",
            Username = "alice",
            Domain = "federation.test",
            Summary = "An isolated federation test actor",
            InformationUri = "https://federation.test/about",
            AvatarPath = "alice.png",
            PublicKeyPem = key.ExportSubjectPublicKeyInfoPem(),
            PrivateKeyPem = key.ExportPkcs8PrivateKeyPem(),
            OwnerId = "test-owner"
        });
        var analytics = new AnalyticsDbService(_analyticsPath);
        _host = new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddHttpClient();
                services.AddSingleton(_db);
                services.AddSingleton(new FederationAnalyticsService(_db, analytics));
                services.AddScoped<OpenBadgeService>();
                services.AddScoped<BadgeService>();
                services.AddControllers().AddApplicationPart(typeof(ActorController).Assembly);
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            })).Build();
        _host.Start();
        _client = _host.GetTestClient();
        _client.BaseAddress = new Uri("https://federation.test");
    }

    [Fact]
    public async Task GivenActorWithEmptyOutbox_WhenProbed_PassesReusableChecksOverHttp()
    {
        var report = await new ActivityPubProbe(_client).CheckActorAsync(new Uri(ActorUrl));

        Assert.True(report.IsValid, JsonSerializer.Serialize(report));
        Assert.Empty(report.Issues);
        Assert.Equal(2, report.DocumentsChecked);
    }

    [Theory]
    [InlineData("application/activity+json")]
    [InlineData("application/ld+json; profile=\"https://www.w3.org/ns/activitystreams\"")]
    public async Task GivenActivityStreamsAccept_WhenActorRequested_ReturnsValidActor(string accept)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ActorUrl);
        request.Headers.Accept.ParseAdd(accept);
        using var response = await _client.SendAsync(request);
        var report = ActivityPubValidator.Validate(await response.Content.ReadAsStringAsync(), DocumentKind.Actor);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/activity+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept", response.Headers.Vary);
        Assert.True(report.IsValid, JsonSerializer.Serialize(report));
    }

    [Fact]
    public async Task GivenHtmlAccept_WhenActorRequested_RedirectsToHumanView()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ActorUrl);
        request.Headers.Accept.ParseAdd("text/html");
        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/view/actor/federation.test/alice", response.Headers.Location?.OriginalString);
    }

    [Fact]
    [Trait("Category", "KnownDefect")]
    public async Task GivenPopulatedOutbox_WhenProbed_ReportsPageAdvertisedAsActivity()
    {
        SeedGrants();

        var report = await new ActivityPubProbe(_client).CheckActorAsync(new Uri(ActorUrl));

        Assert.False(report.IsValid);
        Assert.Contains(report.Issues, issue => issue.Code == "AP-ACTIVITY-TYPE"
            && issue.Path.Contains("page=true", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "KnownDefect")]
    public async Task GivenMultipleOutboxPages_WhenProbed_ReportsRepeatedPaginationLink()
    {
        SeedGrants();

        var report = await new ActivityPubProbe(_client, new ProbeOptions { MaxPages = 4 })
            .CheckOutboxAsync(new Uri(ActorUrl + "/outbox?page=true"));

        Assert.Contains(report.Issues, issue => issue.Code == "AP-PAGING-CYCLE");
        Assert.DoesNotContain(report.Issues, issue => issue.Code == "AP-PAGING-PARENT");
    }

    [Fact]
    [Trait("Category", "KnownDefect")]
    public async Task GivenAcceptedLocalGrants_WhenOutboxPageRequested_ReportsMissingIssuerSigningData()
    {
        SeedGrants(accepted: true);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ActivityPubProbe(_client).CheckOutboxAsync(new Uri(ActorUrl + "/outbox?page=true")));

        Assert.Contains("missing required Open Badges 3.0 signing data", exception.Message);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _client.Dispose();
        _host.Dispose();
        SQLiteConnection.ClearAllPools();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        File.Delete(_dbPath);
        File.Delete(_analyticsPath);
    }

    private void SeedGrants(bool accepted = false)
    {
        using var connection = _db.GetConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Badge (Id, Title, Description, IssuedBy, Image, EarningCriteria, BadgeType, OwnerId)
            VALUES (1, 'Test badge', 'Federation check', 1, '/badge.png', 'Complete example', 'Badge', 'test-owner');
            """;
        command.ExecuteNonQuery();
        for (var index = 1; index <= 21; index++)
        {
            command.CommandText = """
                INSERT INTO BadgeRecord
                    (Id, Title, IssuedBy, Description, IssuedOn, IssuedToEmail, IssuedToName,
                     IssuedToSubjectUri, AcceptedOn, FingerPrint, BadgeId, NoteId)
                VALUES
                    (@Id, 'Test badge', @Actor, 'Federation check', '2026-01-01T00:00:00Z',
                     'bob@example.test', 'Test Bob', 'https://example.test/bob',
                     @AcceptedOn, 'test-fingerprint', 1, @Note);
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("@Id", index);
            command.Parameters.AddWithValue("@Actor", ActorUrl);
            command.Parameters.AddWithValue("@Note", $"https://federation.test/grants/{index}");
            command.Parameters.AddWithValue("@AcceptedOn", accepted ? "2026-01-01T00:00:00Z" : DBNull.Value);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
