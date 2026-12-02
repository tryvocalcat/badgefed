using System.Text.Json;
using BadgeFed.Wallet.Core;
using BadgeFed.Wallet.Models;
using BadgeFed.Wallet.Services;
using BadgeFed.Services;
using Microsoft.AspNetCore.Mvc;

namespace BadgeFed.Wallet.Controllers;

/// <summary>
/// Serves the wallet user's ActivityPub actor (so BadgeFed issuers can deliver badges),
/// their public profile page, and their inbox. Routes live under <c>/@{slug}</c> to keep
/// receivers cleanly separated from the issuer/admin area at <c>/admin</c>.
/// </summary>
[ApiController]
[ServiceFilter(typeof(BadgeFed.Social.BadgeSocialInboxFilter))]
public class WalletActorController : ControllerBase
{
    private readonly WalletDbService _db;
    private readonly WalletProfileRenderer _renderer;
    private readonly WalletImportService _imports;
    private readonly FeatureFlags _features;
    private readonly ICustomAssetPathService _assets;
    private readonly ILogger<WalletActorController> _logger;

    public WalletActorController(WalletDbService db, WalletProfileRenderer renderer, WalletImportService imports, FeatureFlags features, ICustomAssetPathService assets, ILogger<WalletActorController> logger)
    {
        _db = db;
        _renderer = renderer;
        _imports = imports;
        _features = features;
        _assets = assets;
        _logger = logger;
    }

    private string ActorId(string slug) => $"{Request.Scheme}://{Request.Host.Value}/@{slug}";

    /// <summary>
    /// Resolves the same logo the main site header shows: a per-domain custom logo
    /// (<c>logo.{domain}.png</c>) when present, otherwise the default <c>/logo.h.png</c>.
    /// Mirrors <c>Components/Logo.razor</c> so the public profile header matches the site.
    /// </summary>
    private string ResolveLogoUrl()
    {
        var domain = Request.Host.Value;
        if (string.IsNullOrWhiteSpace(domain))
        {
            domain = "localhost";
        }

        foreach (var ch in Path.GetInvalidFileNameChars())
        {
            domain = domain.Replace(ch, '_');
        }

        var logoFileName = $"logo.{domain}.png";
        var logoPath = Path.Combine(_assets.GetImagesPath(), logoFileName);
        return System.IO.File.Exists(logoPath) ? _assets.GetImageUrl(logoFileName) : "/logo.h.png";
    }

    /// <summary>
    /// GET /@{slug} — returns the ActivityPub actor document for AP clients (content
    /// negotiated) or the human-readable public profile page otherwise.
    /// </summary>
    [HttpGet("@{slug}")]
    public IActionResult GetProfile(string slug)
    {
        var host = Request.Host.Host;
        var user = _db.GetUserBySlug(host, slug);
        if (user == null)
        {
            if (_db.IsDeletedSlug(host, slug))
                return new ContentResult
                {
                    StatusCode = 410, ContentType = "application/activity+json",
                    Content = JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        ["@context"] = "https://www.w3.org/ns/activitystreams", ["id"] = ActorId(slug),
                        ["type"] = "Tombstone", ["formerType"] = "Person"
                    })
                };
            return NotFound("Wallet profile not found");
        }

        Response.Headers["Vary"] = "Accept";
        var accept = Request.Headers["Accept"].ToString();

        if (BadgeFed.Core.ActivityPubHelper.IsActivityPubRequest(accept))
        {
            return Content(JsonSerializer.Serialize(BuildActorDocument(user)), "application/activity+json");
        }

        var badges = _db.GetBadges(user.Id, includeHidden: false)
            .Where(b => b.GetWalletStatus() == "external" || b.IsFullyProcessed)
            .ToList();
        var links = _db.GetLinks(user.Id);
        var imports = _features.WalletImports ? _imports.GetBadges(user.Id, includeHidden: false) : [];
        var html = _renderer.Render(user, badges, links, ActorId(slug), ResolveLogoUrl(), imports);
        return Content(html, "text/html");
    }

    /// <summary>
    /// POST /@{slug}/inbox — receives ActivityPub activities. Badge-bearing Create(Note)
    /// activities are parsed and stored; everything else is accepted and ignored.
    /// </summary>
    [HttpPost("@{slug}/inbox")]
    public IActionResult PostInbox(string slug, [FromBody] JsonElement? activity)
    {
        var host = Request.Host.Host;
        var user = _db.GetUserBySlug(host, slug);
        if (user == null)
        {
            return NotFound("Wallet profile not found");
        }

        if (activity == null)
        {
            return BadRequest("Invalid activity");
        }

        try
        {
            var parsed = WalletBadgeParser.Parse(activity.Value);
            if (parsed != null)
            {
                // Categorise the incoming badge the same way ManageGrants does (see
                // GetRecordStatus): a grant notification carries an accept link and is a badge
                // still awaiting acceptance, so it must land in the "pending" bucket (not
                // external) so its accept link is shown. Everything else received over
                // federation is an already-live badge imported into the wallet, i.e. external.
                var isPendingGrant = !string.IsNullOrWhiteSpace(parsed.AcceptUrl);

                _db.UpsertBadge(new WalletBadge
                {
                    WalletUserId = user.Id,
                    NoteId = parsed.NoteId,
                    Title = parsed.Title,
                    Image = AbsolutizeImage(parsed.Image, parsed.IssuerUrl ?? parsed.NoteId),
                    Description = parsed.Description,
                    IssuedOn = parsed.IssuedOn,
                    IssuerName = parsed.IssuerName,
                    IssuerUrl = parsed.IssuerUrl,
                    IsExternal = !isPendingGrant,
                    AcceptUrl = parsed.AcceptUrl,
                });
                _logger.LogInformation(
                    "Wallet {Slug} received badge '{Title}' (status={Status})",
                    slug,
                    parsed.Title,
                    isPendingGrant ? "pending" : "external");
            }
            else
            {
                _logger.LogInformation("Wallet {Slug} inbox: no badge found in activity, ignoring", slug);
            }

            return Accepted();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing wallet inbox activity for {Slug}", slug);
            return StatusCode(500, "Error processing activity");
        }
    }

    /// <summary>ActivityPub followers collection stub (empty) so remote servers don't 404.</summary>
    [HttpGet("@{slug}/followers")]
    public IActionResult GetFollowers(string slug)
    {
        var user = _db.GetUserBySlug(Request.Host.Host, slug);
        if (user == null)
        {
            return NotFound();
        }

        var collection = new Dictionary<string, object?>
        {
            ["@context"] = "https://www.w3.org/ns/activitystreams",
            ["id"] = $"{ActorId(slug)}/followers",
            ["type"] = "OrderedCollection",
            ["totalItems"] = 0,
            ["orderedItems"] = Array.Empty<string>(),
        };
        return Content(JsonSerializer.Serialize(collection), "application/activity+json");
    }

    private Dictionary<string, object?> BuildActorDocument(WalletUser user)
    {
        var actorId = ActorId(user.Slug);
        var doc = new Dictionary<string, object?>
        {
            ["@context"] = new object[]
            {
                "https://www.w3.org/ns/activitystreams",
                "https://w3id.org/security/v1",
            },
            ["id"] = actorId,
            ["type"] = "Person",
            ["preferredUsername"] = user.Slug,
            ["name"] = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Slug : user.DisplayName,
            ["summary"] = user.Bio ?? string.Empty,
            ["inbox"] = $"{actorId}/inbox",
            ["outbox"] = $"{actorId}/outbox",
            ["followers"] = $"{actorId}/followers",
            ["url"] = actorId,
            ["discoverable"] = true,
            ["publicKey"] = new Dictionary<string, object?>
            {
                ["id"] = $"{actorId}#main-key",
                ["owner"] = actorId,
                ["publicKeyPem"] = user.PublicKeyPem,
            },
        };

        if (!string.IsNullOrWhiteSpace(user.AvatarUrl))
        {
            doc["icon"] = new Dictionary<string, object?>
            {
                ["type"] = "Image",
                ["url"] = user.AvatarUrl,
            };
        }

        return doc;
    }

    private static string? AbsolutizeImage(string? image, string? reference)
    {
        if (string.IsNullOrWhiteSpace(image) || string.IsNullOrWhiteSpace(reference))
        {
            return image;
        }

        if (image.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            image.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return image;
        }

        if (Uri.TryCreate(reference, UriKind.Absolute, out var refUri) && image.StartsWith('/'))
        {
            return $"{refUri.Scheme}://{refUri.Host}{(refUri.IsDefaultPort ? string.Empty : $":{refUri.Port}")}{image}";
        }

        return image;
    }
}
