using BadgeFed.Models;
using BadgeFed.Services;
using Microsoft.AspNetCore.Mvc;
using BadgeFed.Wallet.Services;

namespace BadgeFed.Controllers
{
    [Route(".well-known")]
    [ApiController]
    public class WebFingerController : ControllerBase
    {
        private readonly IConfiguration _configuration;
        private readonly LocalScopedDb _localDbService;
        private readonly ILogger<WebFingerController> _logger;
        private readonly FederationAnalyticsService _analytics;
        private readonly WalletDbService _wallet;

        public WebFingerController(IConfiguration configuration, LocalScopedDb localDbService, ILogger<WebFingerController> logger,
            FederationAnalyticsService analytics, WalletDbService wallet)
        {
            _configuration = configuration;
            _localDbService = localDbService;
            _logger = logger;
            _analytics = analytics;
            _wallet = wallet;
        }

        [HttpGet("webfinger")]
        public IActionResult GetWebFinger([FromQuery] string resource)
        {
            _logger.LogDebug("[{RequestHost}] WebFinger request for resource: {Resource}", Request.Host, resource);
            
            if (string.IsNullOrEmpty(resource) || !resource.StartsWith("acct:"))
            {
                _logger.LogWarning("[{RequestHost}] Invalid WebFinger resource parameter: {Resource}", Request.Host, resource);
                return BadRequest("Invalid resource parameter");
            }

            var account = resource.Substring("acct:".Length);
            var parts = account.Split('@');
            if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace)
                || !parts[1].Equals(Request.Host.Host, StringComparison.OrdinalIgnoreCase)
                || !System.Text.RegularExpressions.Regex.IsMatch(parts[0], @"^[a-zA-Z0-9_.-]+$"))
                return BadRequest("Invalid account resource");
            var domain = parts[1];
            var actorName = parts[0];

            var actor = _localDbService.GetActorByFilter($"Username = '{actorName}' AND Domain = '{domain}'");

            if (actor == null)
            {
                var user = new FeatureFlags(_configuration).Wallet ? _wallet.GetUserBySlug(domain, actorName) : null;
                if (user != null)
                {
                    var uri = $"{Request.Scheme}://{Request.Host}/@{user.Slug}";
                    return new JsonResult(new
                    {
                        subject = $"acct:{user.Slug}@{domain}", aliases = new[] { uri },
                        links = new[] { new { rel = "self", type = "application/activity+json", href = uri } }
                    }) { ContentType = "application/jrd+json" };
                }
                _logger.LogWarning("[{RequestHost}] Account not found for WebFinger request: {Account}", Request.Host, account);
                return NotFound("Account not found on this domain");
            }
            
            _logger.LogInformation("[{RequestHost}] Successfully processed WebFinger request for: {Account}", Request.Host, account);

            _analytics.TrackEventAutoGroup(
                FederationEventType.WebFingerRequested,
                actorUri: $"https://{domain}/actors/{domain}/{actorName}",
                remoteHost: Request.Headers["X-Forwarded-For"].FirstOrDefault() ?? Request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                requestIp: Request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                userAgent: Request.Headers["User-Agent"].ToString());

            var subject = $"acct:{actorName}@{domain}";
            var aliases = new[] { 
                $"https://{domain}/actors/{domain}/{actorName}",
                $"https://{domain}/actor/{actorName}",
                $"https://{domain}/view/actor/{domain}/{actorName}",
             };

            var links = new[]
            {
                new
                {
                    rel = "self",
                    type = "application/activity+json",
                    href = $"https://{domain}/actors/{domain}/{actorName}"
                },
                new
                {
                    rel = "http://webfinger.net/rel/profile-page",
                    type = "text/html",
                    href = $"{actor.InformationUri}"
                }
            };

            return new JsonResult(new { subject, aliases, links })
            {
                ContentType = "application/jrd+json"
            };
        }

        [HttpGet("nodeinfo")]
        [ResponseCache(Duration = 172800)]
        public IActionResult GetNodeInfo()
        {
            var domain = Request.Host.Value;

            var links = new[]
            {
                new
                {
                    rel = "http://nodeinfo.diaspora.software/ns/schema/2.1",
                    href = $"https://{domain}/nodeinfo/2.1"
                }
            };

            return new JsonResult(new { links })
            {
                ContentType = "application/json"
            };
        }
    }
}