namespace BadgeFed.Wallet.Models;

/// <summary>
/// A badge received by a <see cref="WalletUser"/> over ActivityPub and stored in the
/// separate wallet database. Populated from an incoming <c>Create(Note)</c> activity by
/// <see cref="Core.WalletBadgeParser"/>.
/// </summary>
public class WalletBadge
{
    public long Id { get; set; }

    public long WalletUserId { get; set; }

    /// <summary>The ActivityPub Note/assertion id — used to de-duplicate re-delivered badges.</summary>
    public string NoteId { get; set; } = string.Empty;

    public string? IssuerName { get; set; }
    public string? IssuerUrl { get; set; }

    public string Title { get; set; } = string.Empty;
    public string? Image { get; set; }
    public string? Description { get; set; }
    public string? IssuedOn { get; set; }
    public string? AcceptedOn { get; set; }
    public string? FingerPrint { get; set; }
    public bool IsExternal { get; set; }

    /// <summary>
    /// When the badge arrives as a grant notification (not yet accepted), this holds the
    /// BadgeFed accept link so the receiver can finish claiming it.
    /// </summary>
    public string? AcceptUrl { get; set; }

    /// <summary>Whether the receiver has hidden this badge from their public profile.</summary>
    public bool Hidden { get; set; }

    public DateTime ReceivedUtc { get; set; }

    /// <summary>
    /// Builds the public BadgeFed grant page URL (<c>/view/grant/{id}</c>) from
    /// <see cref="NoteId"/>, so the badge can link back to its verifiable grant. Returns
    /// <c>null</c> when the note id isn't a usable absolute URL.
    /// </summary>
    public string? GetGrantPageUrl()
    {
        if (string.IsNullOrWhiteSpace(NoteId) ||
            !Uri.TryCreate(NoteId, UriKind.Absolute, out var noteUri))
        {
            return null;
        }

        var segments = noteUri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        // The assertion id is the grant id with an "/assertion" suffix — drop it so the link
        // points at the grant page rather than the raw assertion.
        var grantId = segments
            .LastOrDefault(s => !string.Equals(s, "assertion", StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrWhiteSpace(grantId))
        {
            return null;
        }

        return $"{noteUri.Scheme}://{noteUri.Authority}/view/grant/{Uri.EscapeDataString(grantId)}";
    }

    /// <summary>
    /// Builds a LinkedIn "Add to profile" certification URL for this badge, mirroring the
    /// feature on the public verify page (<c>ShareHelper.GetLinkedInCertificationLink</c>).
    /// The wallet does not know the issuer's numeric LinkedIn organization id, so it uses the
    /// issuer name (<c>organizationName</c>) instead. The badge grant page acts as the
    /// verifiable certificate URL.
    /// </summary>
    public string GetLinkedInAddToProfileUrl()
    {
        var certUrl = GetGrantPageUrl()
            ?? (Uri.TryCreate(NoteId, UriKind.Absolute, out _) ? NoteId : null);

        var certId = string.IsNullOrWhiteSpace(NoteId)
            ? string.Empty
            : NoteId.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;

        var (issueYear, issueMonth) = ParseIssueDate();

        var query = new List<string>
        {
            "startTask=CERTIFICATION_NAME",
            $"name={Uri.EscapeDataString(string.IsNullOrWhiteSpace(Title) ? "Badge" : Title)}",
        };

        if (!string.IsNullOrWhiteSpace(IssuerName))
        {
            query.Add($"organizationName={Uri.EscapeDataString(IssuerName)}");
        }

        if (!string.IsNullOrWhiteSpace(issueYear))
        {
            query.Add($"issueYear={issueYear}");
        }

        if (!string.IsNullOrWhiteSpace(issueMonth))
        {
            query.Add($"issueMonth={issueMonth}");
        }

        if (!string.IsNullOrWhiteSpace(certUrl))
        {
            query.Add($"certUrl={Uri.EscapeDataString(certUrl)}");
        }

        if (!string.IsNullOrWhiteSpace(certId))
        {
            query.Add($"certId={Uri.EscapeDataString(certId)}");
        }

        return $"https://www.linkedin.com/profile/add?{string.Join('&', query)}";
    }

    private (string Year, string Month) ParseIssueDate()
    {
        if (!string.IsNullOrWhiteSpace(IssuedOn) &&
            DateTime.TryParse(IssuedOn, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var issued))
        {
            return (issued.Year.ToString(), issued.Month.ToString());
        }

        return (string.Empty, string.Empty);
    }

    /// <summary>
    /// Mirror ManageGrants status priority:
    /// external -> processed (fingerprint) -> accepted -> pending.
    /// </summary>
    public string GetWalletStatus()
    {
        if (IsExternal)
        {
            return "external";
        }

        if (!string.IsNullOrWhiteSpace(FingerPrint))
        {
            return "processed";
        }

        if (!string.IsNullOrWhiteSpace(AcceptedOn))
        {
            return "accepted";
        }

        return "pending";
    }

    public bool NeedsAcceptance => string.Equals(GetWalletStatus(), "pending", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns true when this badge is issued by the current server/domain.
    /// Unknown hosts are treated as internal so pending grants are not exposed publicly.
    /// </summary>
    public bool IsInternalTo(string domain)
    {
        var normalized = (domain ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return true;
        }

        var issuerHost = GetHost(IssuerUrl);
        var noteHost = GetHost(NoteId);

        if (!string.IsNullOrWhiteSpace(issuerHost))
        {
            return string.Equals(issuerHost, normalized, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(noteHost))
        {
            return string.Equals(noteHost, normalized, StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    public bool IsExternalTo(string domain) => !IsInternalTo(domain);

    /// <summary>
    /// Fully processed wallet badges match ManageGrants 'processed' state and have a public grant URL.
    /// </summary>
    public bool IsFullyProcessed =>
        string.Equals(GetWalletStatus(), "processed", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(GetGrantPageUrl());

    private static string? GetHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        return uri.Host;
    }
}
