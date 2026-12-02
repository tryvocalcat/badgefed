#:project ..\src\BadgeFed\BadgeFed.csproj
#:property PublishAot=false

using System.Data.SQLite;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using BadgeFed.Social;
using BadgeFed.Wallet.Identity;
using BadgeFed.Wallet.Services;
using BadgeFed.Models;
using BadgeFed.Services;
using ImageMagick;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.DataProtection;
using System.Text.Encodings.Web;
using System.Net.Http.Json;
using BadgeFed;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

var repo = Directory.GetCurrentDirectory();
while (!File.Exists(Path.Combine(repo, "BadgeFed.sln")))
    repo = Directory.GetParent(repo)?.FullName ?? throw new Exception("Run from inside the repository.");
var previousDirectory = Directory.GetCurrentDirectory();
var data = Directory.CreateTempSubdirectory("badge-social-smoke-").FullName;
Environment.SetEnvironmentVariable("DB_DATA", data);
Directory.SetCurrentDirectory(Path.Combine(repo, "src", "BadgeFed"));
var checks = 0;
void Check([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
{
    if (!condition) throw new Exception(message);
    checks++;
}
void Reject(Action action, string message)
{
    try { action(); }
    catch (SocialValidationException) { checks++; return; }
    throw new Exception(message);
}
async Task RejectAsync(Func<Task> action, string message)
{
    try { await action(); }
    catch (SocialValidationException) { checks++; return; }
    throw new Exception(message);
}
try
{
    var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["NativeSocial:Enabled"] = "true", ["Features:Wallet"] = "true", ["Features:SocialReplies"] = "true", ["Features:SocialLikes"] = "true", ["Features:SocialImages"] = "true"
    }).Build();
    var wallet = new WalletDbService();
    var store = new SocialStore(wallet);
    var identity = new SocialIdentity(wallet, config);
    ClaimsPrincipal Principal(string provider, string host) => new(new ClaimsIdentity(new[]
    {
        new Claim(ClaimTypes.Name, provider + "-user"),
        new Claim(WalletLoginExtensions.LoginProviderClaim, provider),
        new Claim("urn:mastodon:hostname", host)
    }, "test"));
    var user = identity.Resolve(Principal("github", "github.com"), "badges.example")!;
    var other = identity.Resolve(Principal("linkedin", "linkedin.com"), "badges.example")!;
    Check(user != null && other != null, "GitHub and LinkedIn must use native identity.");
    Check(identity.Resolve(Principal("google", "google.com"), user.Domain) == null, "Google must not silently route natively.");
    Check(identity.Resolve(Principal("github", "mastodon.example"), user.Domain) == null, "Mismatched provider host must fail.");
    config["NativeSocial:Enabled"] = "false";
    Check(identity.Resolve(Principal("github", "github.com"), user.Domain) == null, "Native feature flag must disable writes.");
    config["NativeSocial:Enabled"] = "true";

    var db = new LocalDbService("badges.example.db");
    const string note = "https://badges.example/grant/one";
    const string issuer = "https://badges.example/actors/badges.example/issuer";
    using var issuerKey = RSA.Create(2048);
    using (var connection = db.GetConnection())
    {
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO Actor(Id,Name,Uri,Domain,Username,OwnerId,PrivateKeyPem,PublicKeyPem) VALUES(1,'Issuer','{issuer}','badges.example','issuer','test',@privateKey,@publicKey);
            INSERT INTO Badge(Id,Title,Description,EarningCriteria,IssuedBy,BadgeType,OwnerId) VALUES(1,'Test badge','Test description','Test criteria',1,'Badge','test');
            INSERT INTO BadgeRecord(Id,Title,IssuedBy,IssuedOn,IssuedToEmail,IssuedToName,IssuedToSubjectUri,
                AcceptedOn,FingerPrint,NoteId,BadgeId,Visibility,BoostedOn)
            VALUES(1,'Test badge','{issuer}',CURRENT_TIMESTAMP,'','Recipient','https://recipient.example/@person',
                CURRENT_TIMESTAMP,'fingerprint','{note}',1,'Public',NULL);
            """;
        cmd.Parameters.AddWithValue("@privateKey", issuerKey.ExportPkcs8PrivateKeyPem());
        cmd.Parameters.AddWithValue("@publicKey", issuerKey.ExportSubjectPublicKeyInfoPem());
        cmd.ExecuteNonQuery();
    }
    db.UpsertFollower(new Follower { FollowerUri = "https://remote.example/users/follower", Domain = "remote.example", Parent = new Actor { Id = 1 } });
    var service = new BadgeSocialService(store, new JobSignal());
    var requestId = Guid.NewGuid().ToString();
    Reject(() => service.Reply(db, user, "https://badges.example", "https://evil.example/grant/one", "Hello", [], requestId),
        "A colliding Note suffix must not match a local badge.");
    Reject(() => service.Reply(db, user, "https://badges.example", note, " ", [], requestId), "Text is required.");
    var reply = service.Reply(db, user, "https://badges.example", note, "<script>alert(1)</script>", [], requestId);
    Check(reply.Parent == note && reply.Actor == "https://badges.example/@" + user.Slug, "Reply must retain parent and author.");
    Check(store.Pending(user.Domain).Count == 1, "Reply and delivery intent must be committed together.");
    var duplicate = service.Reply(db, user, "https://badges.example", note, "<script>alert(1)</script>", [], requestId);
    Check(duplicate.Id == reply.Id && store.Replies(user.Domain, note).Count == 1, "Request replay must be idempotent.");
    Reject(() => service.Reply(db, user, "https://badges.example", note, "Different", [], requestId), "Reused key must not change content.");
    var status = JsonSerializer.Serialize(BadgeSocialService.Status(reply));
    Check(!JsonDocument.Parse(status).RootElement.GetProperty("content").GetString()!.Contains("<script>"), "Reply HTML must be encoded.");
    Check(service.Like(db, user, "https://badges.example", note, true), "Like should succeed.");
    service.Like(db, user, "https://badges.example", note, true);
    Check(store.Liked(user.Domain, reply.Actor, note), "Like should be stored once.");
    service.Like(db, user, "https://badges.example", note, false);
    Check(!store.Liked(user.Domain, reply.Actor, note), "Unlike should remove only the Like.");
    Reject(() => service.Delete(other, reply.Id), "Another owner must not delete a reply.");

    var imageService = new SocialImageService(store);
    using var image = new MagickImage(MagickColors.Red, 32, 32);
    image.Format = MagickFormat.Png;
    var imageBytes = image.ToByteArray();
    using var input = new MemoryStream(imageBytes);
    var form = new FormFile(input, 0, imageBytes.Length, "file", "unsafe-name.png");
    var uploaded = await imageService.Upload(user, "https://badges.example", form, "A red square", default);
    Check(File.Exists(SocialImageService.PathFor(uploaded.Id)), "Native image must persist outside webroot.");
    using var normalized = new MagickImage(SocialImageService.PathFor(uploaded.Id));
    Check(normalized.Format == MagickFormat.Jpeg, "Native images must be normalized.");
    Reject(() => service.Reply(db, other, "https://badges.example", note, "Image", [uploaded.Id], Guid.NewGuid().ToString()),
        "Another owner cannot attach this image.");
    var withImage = service.Reply(db, user, "https://badges.example", note, "Image", [uploaded.Id], Guid.NewGuid().ToString());
    Check(withImage.Images.Count == 1, "Owned image should attach.");
    Reject(() => service.Reply(db, user, "https://badges.example", note, "Reuse", [uploaded.Id], Guid.NewGuid().ToString()),
        "An already attached image cannot be reused.");
    service.Delete(user, withImage.Id);
    const string legacyReply = "https://remote.example/statuses/legacy";
    using (var connection = db.GetConnection())
    {
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO BadgeRecordComment(BadgeRecordId,NoteId,AuthorId,CreatedAt)
            VALUES (1,@legacy,'https://remote.example/users/follower','2020-01-01 00:00:00'),
                   (1,@native,'https://remote.example/users/follower','2020-01-01 00:00:00'),
                   (1,@deleted,'https://remote.example/users/follower','2020-01-01 00:00:00')
            """;
        cmd.Parameters.AddWithValue("@legacy", legacyReply);
        cmd.Parameters.AddWithValue("@native", reply.Id);
        cmd.Parameters.AddWithValue("@deleted", withImage.Id);
        cmd.ExecuteNonQuery();
    }
    var dashboardComments = store.RecentBadgeComments(db, user.Domain, 5, null);
    Check(dashboardComments.Select(c => c.NoteId).SequenceEqual([reply.Id, legacyReply]),
        "Last Comments must merge native and legacy replies by time, deduplicate overlapping records, and omit deleted replies.");
    Check(dashboardComments[0].AuthorId == reply.Actor && dashboardComments[0].CreatedAt.Kind == DateTimeKind.Utc,
        "Last Comments must return the canonical author and UTC timestamp.");
    Check(BadgeFed.Core.ActivityPubHelper.GetHandleFromActorUrl(dashboardComments[0].AuthorId) == user.FediverseHandle,
        "Last Comments must display the native wallet actor's Fediverse handle.");
    Check(BadgeFed.Core.ActivityPubHelper.GetHandleFromActorUrl(dashboardComments[1].AuthorId) == "@follower@remote.example",
        "Last Comments must still recognize /users/ actor URLs.");
    Check(BadgeFed.Core.ActivityPubHelper.GetHandleFromActorUrl("https://remote.example/@alice/?view=profile") == "@alice@remote.example"
        && BadgeFed.Core.ActivityPubHelper.GetHandleFromActorUrl("/@alice") == null,
        "Actor handle formatting must ignore query strings and reject non-absolute URLs.");
    Check(store.RecentBadgeComments(db, user.Domain, 1, "test").Single().NoteId == reply.Id,
        "The owning issuer group must see the latest reply within the dashboard limit.");
    Check(store.RecentBadgeComments(db, user.Domain, 5, "other-group").Count == 0,
        "An unrelated issuer group must not see either source of comments.");
    Check(store.RecentBadgeComments(db, "other.example", 5, null).All(c => c.AuthorId != reply.Actor),
        "Native reply metadata must not be joined from another wallet domain.");
    imageService.Clean();
    Check(!File.Exists(SocialImageService.PathFor(uploaded.Id)), "Deleted reply media must be cleaned.");
    await RejectAsync(() => imageService.Upload(user, "https://badges.example",
        new FormFile(Stream.Null, 0, SocialImageService.MaxBytes + 1, "file", "too-big.png"), "Image", default),
        "Images over 10 MiB must be rejected before decoding.");
    await RejectAsync(() => imageService.Upload(user, "https://badges.example", form, new string('a', 1501), default),
        "Descriptions over 1500 characters must be rejected.");
    var paddedImage = new byte[SocialImageService.MaxBytes];
    imageBytes.CopyTo(paddedImage, 0);
    using (var paddedInput = new MemoryStream(paddedImage))
    {
        var maximum = await imageService.Upload(user, "https://badges.example",
            new FormFile(paddedInput, 0, paddedImage.Length, "file", "maximum.png"), new string('a', 1500), default);
        Check(File.Exists(SocialImageService.PathFor(maximum.Id)), "Exactly 10 MiB and 1500 description characters must be accepted.");
    }
    using (var large = new MagickImage(MagickColors.Red, 8193, 1))
    {
        var largeBytes = large.ToByteArray(MagickFormat.Png);
        using var largeInput = new MemoryStream(largeBytes);
        await RejectAsync(() => imageService.Upload(user, "https://badges.example",
            new FormFile(largeInput, 0, largeBytes.Length, "file", "too-wide.png"), "Image", default),
            "Image width over 8192 must be rejected.");
    }
    using (var animation = new MagickImageCollection())
    {
        animation.Add(new MagickImage(MagickColors.Red, 2, 2));
        animation.Add(new MagickImage(MagickColors.Blue, 2, 2));
        var animatedBytes = animation.ToByteArray(MagickFormat.WebP);
        using var animationInput = new MemoryStream(animatedBytes);
        await RejectAsync(() => imageService.Upload(user, "https://badges.example",
            new FormFile(animationInput, 0, animatedBytes.Length, "file", "animated.webp"), "Image", default),
            "Animated WebP must be rejected.");
    }
    Reject(() => service.Reply(db, user, "https://badges.example", note, "Five images",
        ["a", "b", "c", "d", "e"], Guid.NewGuid().ToString()), "More than four images must be rejected.");
    Reject(() => service.Reply(db, user, "https://badges.example", note, new string('a', 5001), [], Guid.NewGuid().ToString()),
        "Reply text over 5000 characters must be rejected.");
    var maxReply = service.Reply(db, user, "https://badges.example", note,
        string.Concat(Enumerable.Repeat("\U0001F600", 5000)), [], Guid.NewGuid().ToString());
    Check(maxReply.Text.EnumerateRunes().Count() == 5000, "Text limit must count Unicode scalar values rather than UTF-16 code units.");

    var queue = new JobQueueService(user.Domain);
    await queue.AddJobAsync("social_delivery", "test");
    await queue.AddJobAsync("broadcast_grant", new { GrantId = 1 });
    Check((await queue.GetNextJobAsync())?.JobType == "broadcast_grant", "Badge jobs must outrank older social jobs.");
    Check(await queue.GetNextJobAsync(includeSocial: false) == null, "Disabled social jobs must not run.");
    Check((await queue.GetNextJobAsync())?.JobType == "social_delivery", "Social work should remain available after badge work.");

    Check(!SocialTransport.IsPublicAddress(IPAddress.Parse("127.0.0.1")), "Loopback must be blocked.");
    Check(!SocialTransport.IsPublicAddress(IPAddress.Parse("169.254.169.254")), "Metadata address must be blocked.");
    Check(!SocialTransport.IsPublicAddress(IPAddress.Parse("::ffff:10.0.0.1")), "IPv4-mapped private address must be blocked.");
    Check(SocialTransport.IsPublicAddress(IPAddress.Parse("8.8.8.8")), "Public address should be allowed.");
    Reject(() => SocialTransport.RemoteUri("http://remote.example/inbox"), "Plain HTTP must be rejected.");
    var undo = JsonSerializer.Deserialize<ActivityPubDotNet.Core.InboxMessage>("""{"Type":"Undo","Object":{"type":"Like"}}""")!;
    Check(!undo.IsUndoFollow(), "Undo Like must not be mistaken for Undo Follow.");
    var undoFollow = JsonSerializer.Deserialize<ActivityPubDotNet.Core.InboxMessage>("""{"Type":"Undo","Object":{"type":"Follow"}}""")!;
    Check(undoFollow.IsUndoFollow(), "Embedded Undo Follow must keep its badge routing.");
    Check(SocialTransport.IsPublicAddress(IPAddress.Parse("192.0.78.13")), "Ordinary public addresses must not be overblocked.");
    Check(!SocialTransport.IsPublicAddress(IPAddress.Parse("2002:7f00:1::")), "IPv6 transition addresses must be blocked.");
    var transport = new SocialTransport(wallet, store, NullLogger<SocialTransport>.Instance);
    var filter = new BadgeSocialInboxFilter(identity, store, transport, new LocalScopedDb("badges.example"),
        NullLogger<BadgeSocialInboxFilter>.Instance);
    async Task<(IActionResult? Result, bool Passed)> Inspect(string body)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Host = new HostString("badges.example");
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var filters = new List<IFilterMetadata>();
        var context = new ResourceExecutingContext(action, filters, new List<IValueProviderFactory>());
        var passed = false;
        await filter.OnResourceExecutionAsync(context, () =>
        {
            passed = true;
            Check(http.Request.Body.Position == 0, "Pass-through badge body must remain readable.");
            return Task.FromResult(new ResourceExecutedContext(action, filters));
        });
        return (context.Result, passed);
    }
    Check((await Inspect("""{"type":"Follow","object":"https://badges.example/issuer"}""")).Passed,
        "Existing badge Follow must bypass social interception.");
    Check((await Inspect("""{"type":"Like","actor":"https://remote.example/actor","id":"https://remote.example/like","object":"https://badges.example/grant/one"}""")).Result
        is UnauthorizedObjectResult, "Unsigned social activity must be rejected before external resolution.");
    Check((await Inspect("[]")).Result is BadRequestObjectResult, "Malformed root must return 400, not 500.");
    Check((await Inspect(new string('x', 256 * 1024 + 1))).Result is ObjectResult { StatusCode: 413 },
        "Oversized activity must be rejected.");
    config["NativeSocial:Enabled"] = "false";
    Check((await Inspect("""{"type":"Like"}""")).Passed, "Feature off must leave the existing badge inbox untouched.");
    config["NativeSocial:Enabled"] = "true";
    var signingHandler = new SignatureFixture(user.PublicKeyPem);
    using (var signedClient = new HttpClient(signingHandler))
    {
        var helper = new ActivityPubDotNet.Core.ActorHelper(user.PrivateKeyPem, reply.Actor + "#main-key", NullLogger.Instance);
        await helper.SendPostSignedRequest("""{"type":"Create"}""", new Uri("https://remote.example:8443/inbox?test=1"), signedClient);
        await helper.SendPostSignedRequest("""{"type":"Delete"}""", new Uri("https://remote.example:8443/inbox?test=2"), signedClient);
        await helper.SendGetSignedRequest(new Uri("https://remote.example:8443/actor?test=3"), signedClient);
        Check(signingHandler.ValidSignatures == 3, "Shared signing must match actual host/port, query, date and digest and keep caller-owned clients usable.");
    }
    var builder = WebApplication.CreateBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole();
    builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(data, "test-keys")));
    builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, FixtureAuth>("test", _ => { });
    builder.Services.AddAuthorization();
    builder.Services.AddRazorPages();
    builder.Services.AddControllers().AddApplicationPart(typeof(BadgeSocialController).Assembly);
    builder.Services.AddWalletFeatures();
    builder.Services.AddSingleton<IConfiguration>(config);
    builder.Services.AddSingleton(wallet);
    builder.Services.AddSingleton(store);
    builder.Services.AddSingleton(new JobSignal());
    builder.Services.AddSingleton(new LocalScopedDb("badges.example"));
    builder.Services.AddScoped<OpenBadgeService>();
    builder.Services.AddScoped<BadgeService>();
    builder.Services.AddSingleton(sp => new FederationAnalyticsService(
        sp.GetRequiredService<LocalScopedDb>(), new AnalyticsDbService("badges.example_analytics.db")));
    var fakeRemote = new FixtureHttpFactory();
    builder.Services.AddSingleton<IHttpClientFactory>(fakeRemote);
    builder.Services.AddSingleton<MastodonClientService>();
    await using (var app = builder.Build())
    {
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapControllers();
        await app.StartAsync();
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseCookies = true, AllowAutoRedirect = false });
            client.BaseAddress = new Uri(app.Urls.Single());
            client.DefaultRequestHeaders.Host = "badges.example";
            client.DefaultRequestHeaders.Add("X-Test-Provider", "github");
            async Task<JsonElement> GetFederatedJson(string path)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Accept.ParseAdd("application/activity+json");
                using var response = await client.SendAsync(request);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<JsonElement>();
            }
            var beforePosting = await GetFederatedJson("/grant/one");
            Check(beforePosting.GetProperty("id").GetString() == note
                && beforePosting.GetProperty("attributedTo").GetString() == issuer
                && beforePosting.GetProperty("attachment").GetArrayLength() > 0,
                "The badge must retain its canonical Note, issuer, and credential attachments.");
            using var statusResponse = await client.GetAsync("/api/social/status");
            Check(statusResponse.IsSuccessStatusCode, "Native status endpoint must respond.");
            var authStatus = await statusResponse.Content.ReadFromJsonAsync<JsonElement>();
            Check(authStatus.GetProperty("native").GetBoolean(), "GitHub must route natively over HTTP.");
            var csrf = authStatus.GetProperty("requestToken").GetString();
            using var denied = await client.PostAsJsonAsync("/api/social/reply",
                new { statusId = note, content = "HTTP without CSRF", mediaIds = new string[0], requestId = Guid.NewGuid().ToString() });
            Check(denied.StatusCode == HttpStatusCode.BadRequest, $"Native writes must enforce antiforgery ({denied.StatusCode}).");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf);
            const string photoDescription = "A red square on a white page";
            using var photoForm = new MultipartFormDataContent();
            photoForm.Add(new ByteArrayContent(imageBytes), "file", "reply.png");
            photoForm.Add(new StringContent(photoDescription), "description");
            using var uploadedPhoto = await client.PostAsync("/api/social/upload", photoForm);
            Check(uploadedPhoto.IsSuccessStatusCode, "The composer must be able to upload a described photo without activation.");
            var photoId = (await uploadedPhoto.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
            using var posted = await client.PostAsJsonAsync("/api/social/reply",
                new { statusId = note, content = "HTTP reply", mediaIds = new[] { photoId }, requestId = Guid.NewGuid().ToString() });
            Check(posted.IsSuccessStatusCode, "Native reply endpoint should succeed with CSRF and no activation.");
            var postedReply = await posted.Content.ReadFromJsonAsync<JsonElement>();
            var replyUri = postedReply.GetProperty("uri").GetString()!;
            var afterPosting = await GetFederatedJson("/grant/one");
            var replies = afterPosting.GetProperty("replies");
            var firstItems = replies.GetProperty("first").GetProperty("items").EnumerateArray().Select(i => i.GetString()).ToArray();
            Check(firstItems.Contains(replyUri) && firstItems.Contains(reply.Id) && !firstItems.Contains(withImage.Id)
                && !firstItems.Contains(legacyReply),
                "Repeated badge fetches must discover new public replies, excluding deleted or unverified legacy references.");
            var collection = await GetFederatedJson(new Uri(replies.GetProperty("id").GetString()!).PathAndQuery);
            var page = await GetFederatedJson(new Uri(collection.GetProperty("first").GetProperty("id").GetString()!).PathAndQuery);
            Check(collection.GetProperty("type").GetString() == "Collection" && page.GetProperty("type").GetString() == "CollectionPage"
                && page.GetProperty("items").EnumerateArray().Any(i => i.GetString() == replyUri),
                "The advertised replies collection and its page must dereference over HTTP.");
            using var likedReply = await client.PostAsJsonAsync("/api/social/favourite", new { statusUrl = replyUri });
            Check(likedReply.IsSuccessStatusCode && store.Liked(user.Domain, postedReply.GetProperty("account").GetProperty("acct").GetString()!, replyUri),
                "A native user must be able to Like a reply.");
            using var resolveReply = await client.PostAsJsonAsync("/api/social/resolve", new { statusUrl = replyUri });
            Check((await resolveReply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("favourited").GetBoolean(),
                "The reply must resolve with its own Like state.");
            using var unlikedReply = await client.PostAsJsonAsync("/api/social/unfavourite", new { statusUrl = replyUri });
            Check(unlikedReply.IsSuccessStatusCode && !(await unlikedReply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("favourited").GetBoolean(),
                "Unliking a reply must remove its own reaction.");
            using var likeDeletedReply = await client.PostAsJsonAsync("/api/social/favourite", new { statusUrl = withImage.Id });
            Check(likeDeletedReply.StatusCode == HttpStatusCode.BadRequest, "A deleted reply must not be likeable.");
            using var getNote = new HttpRequestMessage(HttpMethod.Get, new Uri(replyUri).PathAndQuery);
            getNote.Headers.Accept.ParseAdd("application/activity+json");
            using var fetched = await client.SendAsync(getNote);
            Check(fetched.IsSuccessStatusCode && fetched.Content.Headers.ContentType?.MediaType == "application/activity+json",
                "Federated Note should be dereferenceable.");
            var noteJson = await fetched.Content.ReadFromJsonAsync<JsonElement>();
            Check(noteJson.GetProperty("attachment")[0].GetProperty("name").GetString() == photoDescription,
                "The composed photo description must be included in the federated Note.");
            using var htmlNote = await client.GetAsync(new Uri(replyUri).AbsolutePath);
            Check(htmlNote.StatusCode == HttpStatusCode.Redirect
                && htmlNote.Headers.Location?.OriginalString.EndsWith("#reply-" + new Uri(replyUri).Segments[^1]) == true,
                "The canonical reply link should take browser users to the specific reply.");
            using var outbox = await client.GetAsync("/@" + user.Slug + "/outbox?page=true");
            Check(outbox.IsSuccessStatusCode, "Wallet outbox must exist.");
            using var retired = await client.GetAsync("/connect/authorize");
            Check(retired.StatusCode == HttpStatusCode.NotFound, "Retired OIDC bridge must have no live routes.");
            client.DefaultRequestHeaders.Remove("X-Test-Provider");
            client.DefaultRequestHeaders.Add("X-Test-Provider", "mastodon");
            using var mastodonStatus = await client.GetAsync("/api/mastodon/status");
            var mastodonJson = await mastodonStatus.Content.ReadFromJsonAsync<JsonElement>();
            Check(mastodonJson.GetProperty("authenticated").GetBoolean(), "Mastodon session must remain API-capable.");
            using var mastodonNative = await client.GetAsync("/api/social/status");
            var mastodonNativeJson = await mastodonNative.Content.ReadFromJsonAsync<JsonElement>();
            Check(!mastodonNativeJson.GetProperty("native").GetBoolean(), "Mastodon must never silently use native authoring.");
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", mastodonNativeJson.GetProperty("requestToken").GetString());
            using var mastodonReply = await client.PostAsJsonAsync("/api/mastodon/reply",
                new { statusId = "remote-status-id", content = "Mastodon reply", requestId = Guid.NewGuid().ToString() });
            Check(mastodonReply.IsSuccessStatusCode && fakeRemote.Calls.Any(c => c.Contains("/api/v1/statuses")),
                "Mastodon replies must use the existing OAuth API path.");
            using var mastodonLike = await client.PostAsJsonAsync("/api/mastodon/favourite", new { statusId = "remote-reply" });
            using var mastodonUnlike = await client.PostAsJsonAsync("/api/mastodon/unfavourite", new { statusId = "remote-reply" });
            Check(mastodonLike.IsSuccessStatusCode && mastodonUnlike.IsSuccessStatusCode
                && fakeRemote.Calls.Contains("https://remote.example/api/v1/statuses/remote-reply/favourite")
                && fakeRemote.Calls.Contains("https://remote.example/api/v1/statuses/remote-reply/unfavourite"),
                "Mastodon Like and Unlike must still go to the OAuth API with the reply's instance-local ID.");
            using var wrongRoute = await client.PostAsJsonAsync("/api/social/reply",
                new { statusId = note, content = "Wrong identity", mediaIds = new string[0], requestId = Guid.NewGuid().ToString() });
            Check(wrongRoute.StatusCode == HttpStatusCode.Forbidden, "Native route must refuse a Mastodon session.");
            client.DefaultRequestHeaders.Remove("X-Test-Provider");
            client.DefaultRequestHeaders.Add("X-Test-Provider", "linkedin");
            using var linkedInStatus = await client.GetAsync("/api/social/status");
            var linkedInJson = await linkedInStatus.Content.ReadFromJsonAsync<JsonElement>();
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", linkedInJson.GetProperty("requestToken").GetString());
            for (var i = 0; i < 61; i++)
            {
                using var like = await client.PostAsJsonAsync("/api/social/favourite", new { statusUrl = note });
                Check(i < 60 ? like.IsSuccessStatusCode : like.StatusCode == HttpStatusCode.TooManyRequests,
                    "Native writes must enforce the exact 60 request/minute boundary.");
            }
            config["NativeSocial:Enabled"] = "false";
            using var disabledStatus = await client.GetAsync("/api/social/status");
            var disabledJson = await disabledStatus.Content.ReadFromJsonAsync<JsonElement>();
            Check(!disabledJson.GetProperty("native").GetBoolean(), "Feature off must disable native authoring over HTTP.");
            Check((await GetFederatedJson("/grant/one/comments/?page=true")).GetProperty("items").EnumerateArray()
                .Any(i => i.GetString() == replyUri), "Switching off writes must preserve federated reply discovery.");
            using var oldNoteRequest = new HttpRequestMessage(HttpMethod.Get, new Uri(replyUri).PathAndQuery);
            oldNoteRequest.Headers.Accept.ParseAdd("application/activity+json");
            using var oldNote = await client.SendAsync(oldNoteRequest);
            Check(oldNote.IsSuccessStatusCode, "Feature off must keep published Notes dereferenceable and unrestricted by write limits.");
            client.DefaultRequestHeaders.Remove("X-Test-Provider");
            client.DefaultRequestHeaders.Add("X-Test-Provider", "github");
            using var deleteStatus = await client.GetAsync("/api/social/status");
            var deleteJson = await deleteStatus.Content.ReadFromJsonAsync<JsonElement>();
            using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete,
                "/api/social/reply?id=" + Uri.EscapeDataString(replyUri));
            deleteRequest.Headers.Add("X-CSRF-TOKEN", deleteJson.GetProperty("requestToken").GetString());
            client.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
            using var removedWhileDisabled = await client.SendAsync(deleteRequest);
            Check(removedWhileDisabled.IsSuccessStatusCode, "Owners must still be able to delete local content with publishing disabled.");
            Check(!(await GetFederatedJson("/grant/one")).GetProperty("replies").GetProperty("first").GetProperty("items")
                .EnumerateArray().Any(i => i.GetString() == replyUri), "Deleting a reply must remove it from fresh badge Note responses.");
            using (var connection = db.GetConnection())
            {
                connection.Open();
                using var visibility = connection.CreateCommand();
                visibility.CommandText = "UPDATE BadgeRecord SET Visibility='Private' WHERE Id=1";
                visibility.ExecuteNonQuery();
                try
                {
                    using var privateCollection = await client.GetAsync("/grant/one/comments/");
                    Check(privateCollection.StatusCode == HttpStatusCode.NotFound,
                        "A non-public badge must not expose its reply collection.");
                }
                finally
                {
                    visibility.CommandText = "UPDATE BadgeRecord SET Visibility='Public' WHERE Id=1";
                    visibility.ExecuteNonQuery();
                }
            }
            config["NativeSocial:Enabled"] = "true";
        }
        finally { await app.StopAsync(); }
    }
    var deliveryIds = Enumerable.Range(0, 60).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
    using (var connection = store.Open())
    using (var transaction = connection.BeginTransaction())
    {
        foreach (var id in deliveryIds)
        {
            using var command = SocialStore.Command(connection, transaction,
                "INSERT INTO SocialOutbox(Id,OwnerId,Domain,Actor,Target,Payload,ReplyId) VALUES(@id,@o,@d,@a,@t,@p,@r)",
                ("@id", id), ("@o", user.Id), ("@d", user.Domain), ("@a", reply.Actor),
                ("@t", "https://remote.example/actor"), ("@p", """{"type":"Create"}"""), ("@r", withImage.Id));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
    Check(store.Delivery(user.Domain, deliveryIds[^1]) != null, "Delivery lookup must work outside the first scan page.");
    store.DeadLetter(deliveryIds[0]);
    Check(store.Pending(user.Domain).All(d => d.Id != deliveryIds[0]) && store.Delivery(user.Domain, deliveryIds[0]) != null,
        "Dead letters must not starve newer work but must remain retryable by job ID.");
    var skipped = await transport.Deliver(user.Domain, deliveryIds[^1], default);
    Check(store.Delivery(user.Domain, deliveryIds[^1]) == null, "A pending Create for a deleted reply must be suppressed without network I/O.");
    Check(skipped.Contains("reply was deleted") && store.InspectDelivery(db, user.Domain, deliveryIds[^1])?.Payload == "{}",
        "Skipped jobs must explain the outcome and not retain a request body.");
    var original = store.Pending(user.Domain).First(d => d.ReplyId == reply.Id);
    var queuedBody = store.InspectDelivery(db, user.Domain, original.Id)?.Payload;
    Check(queuedBody == original.Payload, "Job details must read the exact queued request body, not the queue reference.");
    using (var activity = JsonDocument.Parse(queuedBody!))
    {
        var root = activity.RootElement;
        var replyObject = root.GetProperty("object");
        Check(root.GetProperty("type").GetString() == "Create" && replyObject.GetProperty("type").GetString() == "Note"
            && replyObject.GetProperty("inReplyTo").GetString() == note,
            "The inspected body must contain the Create, its Note, and the canonical badge parent.");
    }
    store.Delivered(original.Id);
    Check(store.Delivery(user.Domain, original.Id) == null && store.InspectDelivery(db, user.Domain, original.Id)?.Payload == queuedBody,
        "Completed jobs must preserve their actual body for inspection without becoming runnable again.");
    Check(store.InspectDelivery(db, "other.example", original.Id) == null,
        "Job details must not expose another domain's delivery body.");
    service.Like(db, user, "https://badges.example", note, true);
    var privateDelivery = store.Pending(user.Domain).First(d => d.ReplyId == maxReply.Id);
    using (var connection = db.GetConnection())
    {
        connection.Open();
        using var visibility = connection.CreateCommand();
        visibility.CommandText = "UPDATE BadgeRecord SET Visibility='Private' WHERE Id=1";
        visibility.ExecuteNonQuery();
        Check(store.InspectDelivery(db, user.Domain, original.Id)?.Payload == "{}",
            "Job details must hide a previously delivered reply when its badge becomes private.");
        await transport.Deliver(user.Domain, privateDelivery.Id, default);
        Check(store.Delivery(user.Domain, privateDelivery.Id) == null, "A badge made private must suppress pending Create delivery without network I/O.");
        visibility.CommandText = "UPDATE BadgeRecord SET Visibility='Public' WHERE Id=1";
        visibility.ExecuteNonQuery();
    }
    Reject(() => service.PrepareAccountDeletion(user), "Account deletion must queue tombstones and wait for delivery.");
    Check(store.InspectDelivery(db, user.Domain, original.Id)?.Payload == "{}",
        "Deleted replies must not expose their historical Create body.");
    string deleteDeliveryId;
    using (var connection = store.Open())
    using (var command = SocialStore.Command(connection, null, """
        SELECT Id FROM SocialOutbox WHERE ReplyId=@reply AND Domain=@domain
        AND json_extract(Payload, '$.type')='Delete' LIMIT 1
        """, ("@reply", reply.Id), ("@domain", user.Domain)))
        deleteDeliveryId = (string)command.ExecuteScalar();
    using (var deletion = JsonDocument.Parse(store.InspectDelivery(db, user.Domain, deleteDeliveryId)!.Payload))
        Check(deletion.RootElement.GetProperty("type").GetString() == "Delete",
            "Delete activities must remain inspectable after the reply is deleted.");
    Reject(() => wallet.DeleteUser(user.Id), "Account keys must survive pending deletion deliveries.");
    Check(wallet.GetUserById(user.Id) != null && store.Reply(reply.Id) is { Deleted: true, Text: "" },
        "Deleting must retain signing keys but scrub local reply content.");
    var allDeliveryIds = new List<string>();
    using (var connection = store.Open())
    using (var command = SocialStore.Command(connection, null, "SELECT Id FROM SocialOutbox WHERE OwnerId=@id", ("@id", user.Id)))
    using (var reader = command.ExecuteReader())
        while (reader.Read()) allDeliveryIds.Add(reader.GetString(0));
    foreach (var id in allDeliveryIds) store.Delivered(id);
    service.PrepareAccountDeletion(user);
    imageService.Clean(user.Id);
    wallet.DeleteUser(user.Id);
    Check(wallet.GetUserById(user.Id) == null
        && !store.Liked(user.Domain, reply.Actor, note), "A drained account deletion must clear wallet and local likes.");
    Check(wallet.IsDeletedSlug(user.Domain, user.Slug), "Deleted actor URLs must remain reserved.");
    var replacement = identity.Resolve(Principal("github", "github.com"), user.Domain)!;
    Check(replacement.Slug != user.Slug, "Signing in after account deletion must not reuse a retired actor URL with a new key.");
    var remoteReplies = Enumerable.Range(1, 21).Select(i => new SocialReply($"https://remote.example/statuses/{i}",
        user.Domain, 0, note, "https://remote.example/users/follower", "Remote author", "Reply", DateTime.UtcNow, [])).ToArray();
    using (var connection = store.Open())
    using (var transaction = connection.BeginTransaction())
    {
        foreach (var remote in remoteReplies)
        {
            using var command = SocialStore.Command(connection, transaction, """
                INSERT INTO SocialReplies(Id,Domain,OwnerId,Parent,Actor,Json) VALUES(@id,@domain,0,@parent,@actor,@json)
                """, ("@id", remote.Id), ("@domain", remote.Domain), ("@parent", remote.Parent),
                ("@actor", remote.Actor), ("@json", JsonSerializer.Serialize(remote)));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
    var firstPage = store.ReplyPage(user.Domain, note, 0);
    var cursor = long.Parse(firstPage.Next!.Split("after=")[1], System.Globalization.CultureInfo.InvariantCulture);
    var nextPage = store.ReplyPage(user.Domain, note, cursor);
    Check(firstPage.Items.SequenceEqual(remoteReplies.Take(20).Select(r => r.Id)) &&
        nextPage.Items.SequenceEqual([remoteReplies[^1].Id]) && nextPage.Next == null,
        "Badge reply pagination must include verified remote replies exactly once.");
    var remoteReply = remoteReplies[0];
    service.Like(db, replacement, "https://badges.example", remoteReply.Id, true);
    var remoteLike = store.Pending(user.Domain).Single(d => d.ReplyId == remoteReply.Id);
    service.Like(db, replacement, "https://badges.example", remoteReply.Id, false);
    var remoteUndo = store.Pending(user.Domain).Single(d => d.ReplyId == remoteReply.Id && d.Id != remoteLike.Id);
    using (var like = JsonDocument.Parse(remoteLike.Payload))
    using (var undoActivity = JsonDocument.Parse(remoteUndo.Payload))
    {
        var previous = undoActivity.RootElement.GetProperty("object");
        Check(remoteLike.Target == remoteReply.Actor && remoteUndo.Target == remoteReply.Actor
            && like.RootElement.GetProperty("type").GetString() == "Like"
            && like.RootElement.GetProperty("object").GetString() == remoteReply.Id
            && undoActivity.RootElement.GetProperty("type").GetString() == "Undo"
            && previous.GetProperty("type").GetString() == "Like"
            && previous.GetProperty("id").GetString() == like.RootElement.GetProperty("id").GetString(),
            "A native Like of a remote reply must address the author, and Undo must refer to the original Like.");
    }
    Check((await transport.Deliver(user.Domain, remoteLike.Id, default)).Contains("superseded"),
        "A pending Like must not be sent after the local user has already undone it.");
    Console.WriteLine($"PASS: {checks} badge social smoke checks. No external network or real databases used.");
}
finally
{
    SQLiteConnection.ClearAllPools();
    GC.Collect();
    GC.WaitForPendingFinalizers();
    Directory.SetCurrentDirectory(previousDirectory);
    Environment.SetEnvironmentVariable("DB_DATA", null);
    try { Directory.Delete(data, recursive: true); }
    catch (IOException ex) { Console.Error.WriteLine($"Test cleanup failed for {data}: {ex.Message}"); }
}

sealed class FixtureAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var provider = Request.Headers["X-Test-Provider"].ToString();
        if (provider.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, provider + "-user"),
            new("urn:mastodon:hostname", provider == "mastodon" ? "remote.example" : provider + ".com")
        };
        if (provider != "mastodon") claims.Add(new(WalletLoginExtensions.LoginProviderClaim, provider));
        var properties = new AuthenticationProperties();
        properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = "fixture-token" }]);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), properties, "test")));
    }
}

sealed class FixtureHttpFactory : IHttpClientFactory
{
    public List<string> Calls { get; } = [];
    public HttpClient CreateClient(string name) => new(new Handler(Calls));

    private sealed class Handler(List<string> calls) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            calls.Add(request.RequestUri!.AbsoluteUri);
            if (request.Headers.Authorization?.ToString() != "Bearer fixture-token")
                throw new Exception("Mastodon request did not carry its OAuth token.");
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/api/v1/statuses")
            {
                if (!request.Headers.TryGetValues("Idempotency-Key", out var keys) || !Guid.TryParse(keys.Single(), out _))
                    throw new Exception("Mastodon publish did not forward its idempotency key.");
                if (request.Content == null || !(await request.Content.ReadAsStringAsync(token)).Contains("in_reply_to_id=remote-status-id"))
                    throw new Exception("Mastodon publish did not use the instance-local parent ID.");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"remote-reply","uri":"https://remote.example/users/test/statuses/reply"}""",
                    System.Text.Encoding.UTF8, "application/json")
            };
        }

    }
}

sealed class SignatureFixture(string publicKey) : HttpMessageHandler
{
    public int ValidSignatures { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var parameters = Regex.Matches(request.Headers.GetValues("Signature").Single(), "(\\w+)=\"([^\"]*)\"")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        var canonical = string.Join("\n", parameters["headers"].Split(' ').Select(h => h == "(request-target)"
            ? $"{h}: {request.Method.Method.ToLowerInvariant()} {request.RequestUri!.PathAndQuery}"
            : $"{h}: {request.Headers.GetValues(h).Single()}"));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(publicKey);
        if (!rsa.VerifyData(Encoding.UTF8.GetBytes(canonical), Convert.FromBase64String(parameters["signature"]),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new Exception("Invalid outbound signature.");
        if (request.Content != null && request.Headers.GetValues("Digest").Single()
            != "SHA-256=" + Convert.ToBase64String(SHA256.HashData(await request.Content.ReadAsByteArrayAsync(token))))
            throw new Exception("Invalid outbound digest.");
        if (request.Headers.Host != request.RequestUri!.Authority) throw new Exception("Incorrect Host header.");
        ValidSignatures++;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
    }
}
