using BadgeFed.Claiming.Core;
using BadgeFed.Models;
using BadgeFed.Services;

namespace BadgeFed.Claiming.Services;

/// <summary>
/// Lets a recipient claim a badge by proving they own the profile it was granted to (e.g. by
/// signing in with LinkedIn), instead of needing the per-grant accept link from the email.
/// Acceptance mirrors <c>AcceptGrant.razor</c>: upsert the recipient, accept the record, then
/// sign and queue the broadcast.
/// </summary>
public class BadgeClaimService
{
    private readonly LocalScopedDb _db;
    private readonly BadgeProcessor _badgeProcessor;
    private readonly JobQueueService _jobQueue;
    private readonly JobSignal _jobSignal;
    private readonly ILogger<BadgeClaimService> _logger;

    public BadgeClaimService(
        LocalScopedDb db,
        BadgeProcessor badgeProcessor,
        JobQueueService jobQueue,
        JobSignal jobSignal,
        ILogger<BadgeClaimService> logger)
    {
        _db = db;
        _badgeProcessor = badgeProcessor;
        _jobQueue = jobQueue;
        _jobSignal = jobSignal;
        _logger = logger;
    }

    public enum ClaimStatus
    {
        /// <summary>A grant is waiting to be accepted.</summary>
        Pending,
        /// <summary>The grant was already accepted and published.</summary>
        AlreadyAccepted,
        /// <summary>The grant was accepted and is still being signed/published.</summary>
        Processing,
        /// <summary>No grant of this badge was issued to the profile.</summary>
        NotFound,
    }

    public record ClaimLookup(ClaimStatus Status, BadgeRecord? Record);

    /// <summary>
    /// Finds the grant of <paramref name="badgeId"/> issued to <paramref name="verifiedProfileUrl"/>.
    /// The URL must come from a verified sign-in, never from user input.
    /// </summary>
    public ClaimLookup FindClaim(long badgeId, string verifiedProfileUrl)
    {
        var matches = GetMatchingRecords(badgeId, verifiedProfileUrl);

        var pending = matches
            .Where(IsPending)
            .OrderByDescending(r => r.IssuedOn)
            .FirstOrDefault();
        if (pending != null)
        {
            return new ClaimLookup(ClaimStatus.Pending, pending);
        }

        var published = matches
            .Where(r => !string.IsNullOrEmpty(r.NoteId))
            .OrderByDescending(r => r.IssuedOn)
            .FirstOrDefault();
        if (published != null)
        {
            return new ClaimLookup(ClaimStatus.AlreadyAccepted, published);
        }

        var processing = matches.OrderByDescending(r => r.IssuedOn).FirstOrDefault();
        return processing != null
            ? new ClaimLookup(ClaimStatus.Processing, processing)
            : new ClaimLookup(ClaimStatus.NotFound, null);
    }

    /// <summary>
    /// Accepts the grant on behalf of the verified profile owner. Returns the (possibly signed)
    /// record, or <c>null</c> when the grant is no longer claimable by this profile.
    /// </summary>
    public async Task<BadgeRecord?> AcceptAsync(long recordId, string verifiedProfileUrl, string name)
    {
        // Re-read and re-check so a stale page can't accept someone else's (or an already accepted) grant.
        var record = _db.GetBadgeToAccept(recordId);
        if (record == null || record.IsExternal || !IsPending(record) ||
            !ProfileUrlMatcher.IsMatch(record.IssuedToSubjectUri, verifiedProfileUrl))
        {
            return null;
        }

        var recipient = _db.GetRecipientByIssuedTo(record);
        recipient.Name = name;
        recipient.ProfileUri = record.IssuedToSubjectUri;
        _db.UpsertRecipient(recipient);

        record.IssuedToName = name;
        _db.AcceptBadgeRecord(record);

        _jobSignal.Signal();

        try
        {
            var signed = await _badgeProcessor.SignAndGenerateBadge(record.Id);
            if (signed != null)
            {
                await _jobQueue.QueueGrantBroadcastAsync(
                    signed.Id,
                    "ClaimBadge",
                    $"Queued after profile claim of grant {signed.Id}");
                return signed;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error signing claimed badge record {RecordId}", record.Id);
        }

        return record;
    }

    private List<BadgeRecord> GetMatchingRecords(long badgeId, string verifiedProfileUrl)
    {
        var target = ProfileUrlMatcher.Normalize(verifiedProfileUrl);
        if (target == null)
        {
            return new List<BadgeRecord>();
        }

        // Narrow by badge + host in SQL, then match the exact profile in code so URL variants
        // (www., trailing slash, casing...) still line up.
        var host = target.Split('/', 2)[0];
        var filter = new LocalDbService.Filter
        {
            Where = "br.BadgeId = @BadgeId " +
                    "AND COALESCE(br.IsExternal, 0) = 0 " +
                    "AND COALESCE(br.IssuedToSubjectUri, '') LIKE @HostPattern",
            Parameters = new Dictionary<string, object>
            {
                ["@BadgeId"] = badgeId,
                ["@HostPattern"] = $"%{host}%",
            },
        };

        return _db.GetBadgeRecords(filter)
            .Where(r => string.Equals(ProfileUrlMatcher.Normalize(r.IssuedToSubjectUri), target, StringComparison.Ordinal))
            .ToList();
    }

    private static bool IsPending(BadgeRecord record) =>
        !string.IsNullOrEmpty(record.AcceptKey) && record.AcceptedOn == null && string.IsNullOrEmpty(record.NoteId);
}
