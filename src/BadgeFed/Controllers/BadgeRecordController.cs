using BadgeFed.Models;
using BadgeFed.Services;
using Microsoft.AspNetCore.Mvc;
using BadgeFed.Social;
using System.Text.Json;
using System.Text.Json.Nodes;
using ActivityPubDotNet.Core;

namespace BadgeFed.Controllers
{
    [ApiController]
    [Route("grant")]
    public class BadgeController : ControllerBase
    {
        private LocalScopedDb _localDbService;
        private BadgeService _badgeService { get; }
        private readonly ILogger<BadgeController> _logger;
        private readonly FederationAnalyticsService _analytics;

        private readonly SocialStore _social;

        public BadgeController(LocalScopedDb localDbService, BadgeService badgeService, ILogger<BadgeController> logger, FederationAnalyticsService analytics, SocialStore social)
        {
            _localDbService = localDbService;
            _badgeService = badgeService;
            _logger = logger;
            _analytics = analytics;
            _social = social;
        }

        [HttpGet("{noteId}/comments")]
        public IActionResult GetReplies(string noteId, [FromQuery] bool page = false, [FromQuery] long after = 0)
        {
            if (after < 0) return BadRequest("Invalid replies page cursor.");
            var record = _localDbService.GetGrantByNoteId(noteId);
            if (record == null || !HasPublicReplies(record, noteId)) return NotFound();
            var first = _social.ReplyPage(Request.Host.Host, record.NoteId, page ? after : 0);
            Response.Headers.CacheControl = "no-cache";
            var body = page
                ? JsonSerializer.SerializeToNode(first)!.AsObject()
                : JsonSerializer.SerializeToNode(new ActivityPubNote.Collection { Id = first.PartOf, First = first })!.AsObject();
            body["@context"] = "https://www.w3.org/ns/activitystreams";
            return Content(body.ToJsonString(), "application/activity+json");
        }

        private bool HasPublicReplies(BadgeRecord record, string noteId)
        {
            if (record.IsExternal || !Uri.TryCreate(record.NoteId, UriKind.Absolute, out var canonical)
                || !canonical.Authority.Equals(Request.Host.Value, StringComparison.OrdinalIgnoreCase)
                || canonical.AbsolutePath != $"/grant/{Uri.EscapeDataString(noteId)}")
                return false;
            try { BadgeSocialService.PublicBadge(_localDbService, record.NoteId); }
            catch (SocialValidationException ex)
            {
                _logger.LogDebug("Replies unavailable for badge {NoteId}: {Reason}", noteId, ex.Message);
                return false;
            }
            return true;
        }

        [HttpGet("{noteId}")]
        public IActionResult GetBadge(string noteId)
        {
            // Response varies by Accept header (ActivityPub gets JSON, browsers get redirect)
            Response.Headers["Vary"] = "Accept";
            
            _logger.LogDebug("Fetching badge grant for noteId: {NoteId}", noteId);
            
            var userAgent = Request.Headers["User-Agent"].ToString();
            var referer = Request.Headers["Referer"].ToString();
            
            _logger.LogInformation("[{RequestHost}] Fetching badge grant for noteId: {NoteId} | User-Agent: {UserAgent} | Referer: {Referer}", 
                Request.Host, noteId, userAgent, referer);
            
            var accept = Request.Headers["Accept"].ToString();

            if (!BadgeFed.Core.ActivityPubHelper.IsActivityPubRequest(accept))
            {
                _logger.LogInformation("[{RequestHost}] Non-ActivityPub request for badge {NoteId}, redirecting to view", Request.Host, noteId);
                return Redirect($"/view/grant/{noteId}");
            }

            var record = _localDbService.GetGrantByNoteId(noteId);
            if (record == null) return NotFound();

            if (record.IsExternal)
            {
                _logger.LogInformation("[{RequestHost}] Badge {NoteId} is external, redirecting to {ExternalUrl}", Request.Host, noteId, record.NoteId);
                // TODO: avoid loop defensive if it is the same as current url
                return Redirect(record.NoteId);
            }
            
            _logger.LogInformation("[{RequestHost}] Successfully retrieved badge grant {NoteId}", Request.Host, noteId);

            _analytics.TrackEvent(
                FederationEventType.BadgeRequested,
                objectUri: $"https://{Request.Host}/grant/{noteId}",
                remoteHost: Request.Headers["X-Forwarded-For"].FirstOrDefault() ?? Request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                requestIp: Request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                userAgent: userAgent);

            var actor = _localDbService.GetActorByUri(record.IssuedBy);

            record.Actor = actor;
            
            var note = _badgeService.GetNoteFromBadgeRecord(record);
            if (HasPublicReplies(record, noteId))
                note.Replies.First = _social.ReplyPage(Request.Host.Host, record.NoteId, 0);

            var options = new System.Text.Json.JsonSerializerOptions
            {
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
            };

            var json = System.Text.Json.JsonSerializer.Serialize(note, options);
            json = json.Replace("\"_context\":", "\"@context\":");

            Response.Headers.CacheControl = "no-cache";
            
            return Content(json, "application/activity+json");
        }
    }
}