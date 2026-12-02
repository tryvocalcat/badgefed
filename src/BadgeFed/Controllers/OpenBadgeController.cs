using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using System.Security.Cryptography;
using BadgeFed.Services;
using BadgeFed.Models;

namespace BadgeFed.Controllers
{
    [ApiController]
    [Route("openbadge")]
    public class OpenBadgeController : ControllerBase
    {
        private readonly LocalScopedDb _localDbService;
        private readonly OpenBadgeService _openBadgeService;
        private readonly ILogger<OpenBadgeController> _logger;
        private readonly FederationAnalyticsService _analytics;

        public OpenBadgeController(LocalScopedDb localDbService, OpenBadgeService openBadgeService, ILogger<OpenBadgeController> logger, FederationAnalyticsService analytics)
        {
            _localDbService = localDbService;
            _openBadgeService = openBadgeService;
            _logger = logger;
            _analytics = analytics;
        }

        private bool IsBrowserRequest(string acceptHeader)
        {
            if (string.IsNullOrEmpty(acceptHeader)) return false;
            var accept = acceptHeader.ToLower();
            return accept.Contains("text/html") || accept.Contains("application/xhtml+xml") || accept.Contains("application/xml");
        }

        [HttpGet("issuer/{domain}/{username}")]
        public IActionResult GetIssuer(string domain, string username)
        {
            Response.Headers["Vary"] = "Accept";

            _logger.LogInformation("[{RequestHost}] Fetching OpenBadge issuer for {Username}@{Domain}", Request.Host, username, domain);

            var accept = Request.Headers["Accept"].ToString();

            if (IsBrowserRequest(accept))
            {
                _logger.LogInformation("[{RequestHost}] Browser request for OpenBadge issuer {Username}@{Domain}, redirecting to view", Request.Host, username, domain);
                return Redirect($"/view/actor/{domain}/{username}");
            }

            var actor = _localDbService.GetActorByFilter($"Username = \"{username}\" AND Domain = \"{domain}\"");
            
            if (actor == null)
            {
                _logger.LogWarning("[{RequestHost}] Issuer not found: {Username}@{Domain}", Request.Host, username, domain);
                return NotFound("Issuer not found");
            }
            
            _logger.LogInformation("[{RequestHost}] Successfully retrieved issuer: {Username}@{Domain}", Request.Host, username, domain);

            _analytics.TrackEventAutoGroup(
                FederationEventType.OpenBadgeIssuerRequested,
                actorUri: $"https://{domain}/actors/{domain}/{username}",
                remoteHost: Request.Headers["X-Forwarded-For"].FirstOrDefault() ?? Request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                requestIp: Request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                userAgent: Request.Headers["User-Agent"].ToString());

            var json = _openBadgeService.GetIssuerJson(actor);
            return Content(json, "application/json");
        }

        [HttpGet("class/{id}")]
        public IActionResult GetBadgeClass(long id)
        {
            Response.Headers["Vary"] = "Accept";

            _logger.LogInformation("[{RequestHost}] Fetching OpenBadge class for badge ID: {BadgeId}", Request.Host, id);

            var accept = Request.Headers["Accept"].ToString();

            if (IsBrowserRequest(accept))
            {
                _logger.LogInformation("[{RequestHost}] Browser request for OpenBadge class {BadgeId}, redirecting to view", Request.Host, id);
                return Redirect($"/view/badge/{id}/grants");
            }

            var badge = _localDbService.GetBadgeDefinitionById(id);
            
            if (badge == null)
            {
                _logger.LogWarning("[{RequestHost}] Badge not found for OpenBadge class request: {BadgeId}", Request.Host, id);
                return NotFound("Badge not found");
            }
            
            _logger.LogInformation("[{RequestHost}] Successfully retrieved OpenBadge class for badge ID: {BadgeId}", Request.Host, id);

            var actor = _localDbService.GetActorById(badge.IssuedBy);

            _analytics.TrackEventAutoGroup(
                FederationEventType.OpenBadgeClassRequested,
                actorUri: actor?.Uri?.ToString(),
                objectUri: $"https://{Request.Host}/openbadge/class/{id}",
                remoteHost: Request.Headers["X-Forwarded-For"].FirstOrDefault() ?? Request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                requestIp: Request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                userAgent: Request.Headers["User-Agent"].ToString());

            var json = _openBadgeService.GetBadgeClassJson(badge, actor);
            return Content(json, "application/json");
        }

        [HttpGet("{noteId}")]
        public IActionResult GetOpenBadge(string noteId)
        {
            Response.Headers["Vary"] = "Accept";

            _logger.LogInformation("[{RequestHost}] Fetching OpenBadge for noteId: {NoteId}", Request.Host, noteId);

            var accept = Request.Headers["Accept"].ToString();

            if (IsBrowserRequest(accept))
            {
                _logger.LogInformation("[{RequestHost}] Browser request for OpenBadge {NoteId}, redirecting to view", Request.Host, noteId);
                return Redirect($"/view/grant/{noteId}");
            }

            var record = _openBadgeService.GetOpenBadgeFromBadgeRecord(noteId);
            
            if (record == null)
            {
                _logger.LogWarning("[{RequestHost}] Badge record not found for OpenBadge request: {NoteId}", Request.Host, noteId);
                return NotFound("Badge not found");
            }
            
            _logger.LogInformation("[{RequestHost}] Successfully retrieved OpenBadge for noteId: {NoteId}", Request.Host, noteId);

            _analytics.TrackEvent(
                FederationEventType.OpenBadgeAssertionRequested,
                objectUri: $"https://{Request.Host}/openbadge/{noteId}",
                remoteHost: Request.Headers["X-Forwarded-For"].FirstOrDefault() ?? Request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                requestIp: Request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                userAgent: Request.Headers["User-Agent"].ToString());

            var json = _openBadgeService.GetOpenBadgeJson(record);
            return Content(json, "application/json");
        }

        /// <summary>
        /// Gets the Open Badges 3.0 profile for an issuer.
        /// </summary>
        /// <param name="domain">The issuer's domain.</param>
        /// <param name="username">The issuer's username.</param>
        /// <returns>The issuer profile, or 404 when the issuer is unknown.</returns>
        [HttpGet("v3/issuer/{domain}/{username}")]
        [Produces("application/ld+json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult GetV3Issuer(string domain, string username)
        {
            var actor = _localDbService.GetActorByUsernameAndDomain(username, domain);
            if (actor == null)
            {
                return NotFound("Issuer not found");
            }

            return new JsonResult(_openBadgeService.GetV3IssuerObject(actor))
            {
                ContentType = "application/ld+json"
            };
        }

        /// <summary>
        /// Gets the public RSA JWK for an Open Badges 3.0 issuer.
        /// </summary>
        /// <param name="domain">The issuer's domain.</param>
        /// <param name="username">The issuer's username.</param>
        /// <returns>The issuer's public key, or 404 when the key is unavailable.</returns>
        [HttpGet("v3/key/{domain}/{username}")]
        [Produces("application/jwk+json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public IActionResult GetV3IssuerKey(string domain, string username)
        {
            var actor = _localDbService.GetActorByUsernameAndDomain(username, domain);
            if (actor == null || string.IsNullOrWhiteSpace(actor.PublicKeyPemClean))
            {
                return NotFound("Issuer key not found");
            }

            try
            {
                return new JsonResult(_openBadgeService.GetV3PublicJwk(actor))
                {
                    ContentType = "application/jwk+json"
                };
            }
            catch (CryptographicException ex)
            {
                _logger.LogError(ex, "Invalid Open Badges 3.0 public key for {Username}@{Domain}", username, domain);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Issuer key is unavailable");
            }
            catch (ArgumentException ex)
            {
                _logger.LogError(ex, "Invalid Open Badges 3.0 public key for {Username}@{Domain}", username, domain);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Issuer key is unavailable");
            }
        }

        /// <summary>
        /// Gets the Open Badges 3.0 Achievement definition for a badge.
        /// </summary>
        /// <param name="id">The local badge identifier.</param>
        /// <returns>The Achievement definition, or 404 when the badge is unknown.</returns>
        [HttpGet("v3/achievement/{id:long}")]
        [Produces("application/ld+json")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public IActionResult GetV3Achievement(long id)
        {
            var badge = _localDbService.GetBadgeDefinitionById(id);
            if (badge == null)
            {
                return NotFound("Achievement not found");
            }

            var actor = _localDbService.GetActorById(badge.IssuedBy);
            if (actor == null)
            {
                return NotFound("Achievement issuer not found");
            }

            try
            {
                return new JsonResult(_openBadgeService.GetV3AchievementObject(badge, actor))
                {
                    ContentType = "application/ld+json"
                };
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError(ex, "Invalid Open Badges 3.0 achievement for badge {BadgeId}", id);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Achievement is unavailable");
            }
        }

        /// <summary>
        /// Gets the signed Open Badges 3.0 credential for an accepted local grant.
        /// </summary>
        /// <param name="noteId">The grant note identifier.</param>
        /// <returns>The signed credential, or an error when the grant is unavailable.</returns>
        [HttpGet("v3/credential/{noteId}")]
        [Produces("text/plain")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public IActionResult GetV3Credential(string noteId)
        {
            var record = _openBadgeService.GetOpenBadgeFromBadgeRecord(noteId);
            if (record == null ||
                record.IsExternal ||
                !record.AcceptedOn.HasValue ||
                record.Badge == null ||
                record.Badge.Id <= 0 ||
                record.Actor == null ||
                record.Actor.Id <= 0 ||
                !Uri.TryCreate(record.IssuedToSubjectUri, UriKind.Absolute, out var subjectUri) ||
                (subjectUri.Scheme != Uri.UriSchemeHttp && subjectUri.Scheme != Uri.UriSchemeHttps))
            {
                return NotFound("Credential not found");
            }

            if (string.IsNullOrWhiteSpace(record.Actor.PrivateKeyPemClean) ||
                string.IsNullOrWhiteSpace(record.Actor.PublicKeyPemClean))
            {
                _logger.LogWarning("Open Badges 3.0 signing keys are unavailable for grant {NoteId}", noteId);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Credential signing is unavailable");
            }

            try
            {
                var jwt = _openBadgeService.GetV3CredentialJwt(record);
                return Content(jwt, "text/plain");
            }
            catch (CryptographicException ex)
            {
                _logger.LogError(ex, "Failed to sign Open Badges 3.0 credential for grant {NoteId}", noteId);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Credential signing is unavailable");
            }
            catch (ArgumentException ex)
            {
                _logger.LogError(ex, "Failed to sign Open Badges 3.0 credential for grant {NoteId}", noteId);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Credential signing is unavailable");
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError(ex, "Invalid Open Badges 3.0 data for grant {NoteId}", noteId);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Credential is unavailable");
            }
        }
    }
} 