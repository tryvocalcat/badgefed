using BadgeFed.Wallet.Models;
using BadgeFed.Services;

namespace BadgeFed.Wallet.Services;

/// <summary>
/// Finds badge records in the main BadgeFed database for wallet-owned recipient URIs and
/// copies them into the wallet database so users can manually recover/sync historical badges.
/// </summary>
public class WalletBadgeSyncService
{
    private readonly LocalDbFactory _localDbFactory;
    private readonly WalletDbService _walletDb;
    private readonly ILogger<WalletBadgeSyncService> _logger;

    public WalletBadgeSyncService(LocalDbFactory localDbFactory, WalletDbService walletDb, ILogger<WalletBadgeSyncService> logger)
    {
        _localDbFactory = localDbFactory;
        _walletDb = walletDb;
        _logger = logger;
    }

    public record SyncResult(int MatchedRecords, int ImportedRecords, int CandidateUriCount);

    public SyncResult SyncForUser(WalletUser user, IReadOnlyList<WalletLink> links, string actorUrl)
    {
        var candidateUris = BuildCandidateUris(user, links, actorUrl);
        if (candidateUris.Count == 0)
        {
            return new SyncResult(0, 0, 0);
        }

        var mainDb = _localDbFactory.GetInstance(user.Domain);
        var parameters = new Dictionary<string, object>();
        var placeholders = new List<string>();

        for (var i = 0; i < candidateUris.Count; i++)
        {
            var key = $"@uri{i}";
            placeholders.Add(key);
            parameters[key] = candidateUris[i];
        }

        var filter = new LocalDbService.Filter
        {
            Where = $"LOWER(COALESCE(br.IssuedToSubjectUri, '')) IN ({string.Join(",", placeholders)})",
            Parameters = parameters,
        };

        var records = mainDb.GetBadgeRecords(filter, includeBadge: true);
        var imported = 0;

        foreach (var record in records)
        {
            var noteId = string.IsNullOrWhiteSpace(record.NoteId) ? $"db-record-{record.Id}" : record.NoteId;
            var image = SelectImage(record);

            _walletDb.UpsertBadge(new WalletBadge
            {
                WalletUserId = user.Id,
                NoteId = noteId,
                IssuerName = GetIssuerName(record.IssuedBy),
                IssuerUrl = record.IssuedBy,
                Title = !string.IsNullOrWhiteSpace(record.Title) ? record.Title : (record.Badge?.Title ?? "Badge"),
                Image = image,
                Description = !string.IsNullOrWhiteSpace(record.Description) ? record.Description : record.Badge?.Description,
                IssuedOn = record.IssuedOn == default ? null : record.IssuedOn.ToUniversalTime().ToString("O"),
                AcceptedOn = record.AcceptedOn?.ToUniversalTime().ToString("O"),
                FingerPrint = string.IsNullOrWhiteSpace(record.FingerPrint) ? null : record.FingerPrint,
                IsExternal = record.IsExternal,
                AcceptUrl = string.IsNullOrWhiteSpace(record.FingerPrint) ? BuildAcceptUrl(record.Id, record.AcceptKey) : null,
            });

            imported++;
        }

        _logger.LogInformation(
            "Wallet sync for {Slug}: matched={Matched} imported={Imported} uriCandidates={Uris}",
            user.Slug,
            records.Count,
            imported,
            candidateUris.Count);

        return new SyncResult(records.Count, imported, candidateUris.Count);
    }

    private static List<string> BuildCandidateUris(WalletUser user, IReadOnlyList<WalletLink> links, string actorUrl)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(actorUrl))
        {
            AddWithVariants(set, actorUrl);
        }

        if (!string.IsNullOrWhiteSpace(user.MastodonUser) && !string.IsNullOrWhiteSpace(user.MastodonServer))
        {
            // Mastodon/GotoSocial profile URLs are commonly either /@user or /users/user.
            set.Add(NormalizeUri($"https://{user.MastodonServer}/@{user.MastodonUser}"));
            set.Add(NormalizeUri($"https://{user.MastodonServer}/users/{user.MastodonUser}"));
        }

        foreach (var link in links)
        {
            if (!link.Verified || string.IsNullOrWhiteSpace(link.Url))
            {
                continue;
            }

            AddWithVariants(set, link.Url);
        }

        return set.Select(s => s.ToLowerInvariant()).ToList();
    }

    /// <summary>
    /// Adds the normalized URI to the set, plus any equivalent host variants. LinkedIn profile
    /// URLs are commonly written both with and without the <c>www.</c> prefix
    /// (<c>linkedin.com/in/user</c> vs <c>www.linkedin.com/in/user</c>), so a badge issued to one
    /// form should still match a link stored in the other.
    /// </summary>
    private static void AddWithVariants(HashSet<string> set, string url)
    {
        var normalized = NormalizeUri(url);
        set.Add(normalized);

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
        {
            return;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host == "linkedin.com" || host == "www.linkedin.com")
        {
            var otherHost = host == "www.linkedin.com" ? "linkedin.com" : "www.linkedin.com";
            var builder = new UriBuilder(uri) { Host = otherHost };
            set.Add(NormalizeUri(builder.Uri.ToString()));
        }
    }

    private static string NormalizeUri(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            var normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            return string.IsNullOrWhiteSpace(normalized) ? value.Trim() : normalized;
        }

        return value.Trim();
    }

    private static string? SelectImage(BadgeFed.Models.BadgeRecord record)
    {
        var image = !string.IsNullOrWhiteSpace(record.Image) ? record.Image : record.Badge?.Image;
        if (string.IsNullOrWhiteSpace(image))
        {
            return null;
        }

        if (image.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            image.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            image.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return image;
        }

        var reference = !string.IsNullOrWhiteSpace(record.NoteId) ? record.NoteId : record.IssuedBy;
        if (string.IsNullOrWhiteSpace(reference))
        {
            return image;
        }

        if (Uri.TryCreate(reference, UriKind.Absolute, out var refUri) && image.StartsWith('/'))
        {
            return $"{refUri.Scheme}://{refUri.Host}{(refUri.IsDefaultPort ? string.Empty : $":{refUri.Port}")}{image}";
        }

        return image;
    }

    private static string? GetIssuerName(string? issuerUrl)
    {
        if (string.IsNullOrWhiteSpace(issuerUrl))
        {
            return null;
        }

        if (Uri.TryCreate(issuerUrl, UriKind.Absolute, out var uri))
        {
            return uri.Host;
        }

        return issuerUrl;
    }

    private static string? BuildAcceptUrl(long id, string? acceptKey)
    {
        if (id <= 0 || string.IsNullOrWhiteSpace(acceptKey))
        {
            return null;
        }

        return $"/accept/grant/{id}/{acceptKey}";
    }
}
