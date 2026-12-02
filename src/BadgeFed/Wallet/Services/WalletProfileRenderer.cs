using System.Net;
using System.Text;
using BadgeFed.Wallet.Core;
using BadgeFed.Wallet.Models;

namespace BadgeFed.Wallet.Services;

/// <summary>
/// Renders a wallet user's public, server-rendered profile page — the "badge wallet" a
/// receiver shares. Ported and simplified from FediProfile's profile template into a
/// self-contained HTML document so it slots into BadgeFed without extra static assets.
/// </summary>
public class WalletProfileRenderer
{
    public string Render(WalletUser user, IReadOnlyList<WalletBadge> badges, IReadOnlyList<WalletLink> links, string profileUrl, string logoUrl, IReadOnlyList<ImportedWalletBadge>? imports = null)
    {
        var displayName = WebUtility.HtmlEncode(
            string.IsNullOrWhiteSpace(user.DisplayName) ? user.Slug : user.DisplayName!);
        var handle = WebUtility.HtmlEncode(user.FediverseHandle);
        var bio = string.IsNullOrWhiteSpace(user.Bio) ? string.Empty : WebUtility.HtmlEncode(user.Bio!);

        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"en\"><head>");
        sb.Append("<meta charset=\"utf-8\"/>");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"/>");
        sb.Append($"<title>{displayName} · Badges</title>");
        sb.Append($"<meta property=\"og:title\" content=\"{displayName} · Badges\"/>");
        if (!string.IsNullOrEmpty(bio))
        {
            sb.Append($"<meta property=\"og:description\" content=\"{bio}\"/>");
        }
        sb.Append($"<link rel=\"alternate\" type=\"application/activity+json\" href=\"{WebUtility.HtmlEncode(profileUrl)}\"/>");
        sb.Append("<link rel=\"stylesheet\" href=\"https://cdnjs.cloudflare.com/ajax/libs/font-awesome/6.7.2/css/all.min.css\" integrity=\"sha512-Evv84Mr4kqVGRNSgIGL/F/aIDqQb7xQ2vcrdIwxfjThSH8CSR7PBEakCr51Ck+w+/U6swU2Im1vVX0SVk9ABhg==\" crossorigin=\"anonymous\" referrerpolicy=\"no-referrer\"/>");
        sb.Append("<style>");
        sb.Append(Css);
        sb.Append("</style></head><body>");

        // Community Credentials navbar — mirrors the main site header (Components/PublicNavMenu
        // + Logo) so the public profile is visually consistent with the rest of the site. This
        // is a standalone HTML document, so the markup is replicated rather than sharing the
        // Blazor component.
        sb.Append("<nav class=\"cc-nav\"><div class=\"cc-nav-inner\">");
        sb.Append($"<a class=\"cc-brand\" href=\"/\"><img src=\"{WebUtility.HtmlEncode(logoUrl)}\" alt=\"BadgeFed\"/></a>");
        sb.Append("<div class=\"cc-links\">");
        sb.Append("<a href=\"/\"><i class=\"fas fa-home\"></i><span>Home</span></a>");
        sb.Append("<a href=\"/explore\"><i class=\"fas fa-award\"></i><span>Explore Badges</span></a>");
        sb.Append("<a href=\"/search\"><i class=\"fas fa-search\"></i><span>Search Grants</span></a>");
        sb.Append("<a href=\"/pages/how-to-accept-a-badge.html\"><i class=\"fas fa-hand-holding-heart\"></i><span>How to Accept</span></a>");
        sb.Append("<a href=\"/wallet\"><i class=\"fas fa-wallet\"></i><span>Badge Wallet</span></a>");
        sb.Append("</div></div></nav>");

        sb.Append("<main class=\"card\">");

        // Avatar
        if (!string.IsNullOrWhiteSpace(user.AvatarUrl))
        {
            sb.Append($"<img class=\"avatar\" src=\"{WebUtility.HtmlEncode(user.AvatarUrl)}\" alt=\"\"/>");
        }
        else
        {
            var initial = WebUtility.HtmlEncode((displayName.Length > 0 ? displayName[0] : '?').ToString().ToUpperInvariant());
            sb.Append($"<div class=\"avatar avatar-fallback\">{initial}</div>");
        }

        sb.Append($"<h1>{displayName}</h1>");
        sb.Append($"<p class=\"handle\">{handle}</p>");
        if (!string.IsNullOrEmpty(bio))
        {
            sb.Append($"<p class=\"bio\">{bio}</p>");
        }

        // Profile links
        if (links.Count > 0)
        {
            sb.Append("<div class=\"links\">");
            foreach (var link in links)
            {
                var providerKey = link.Provider ?? WalletLinkService.DetectProvider(link.Url);
                var verifiedClass = link.Verified ? " is-verified" : string.Empty;
                var title = link.Verified ? "Verified profile" : string.Empty;
                sb.Append($"<a class=\"link-chip{verifiedClass}\" href=\"{WebUtility.HtmlEncode(link.Url)}\" target=\"_blank\" rel=\"noopener me\" title=\"{title}\">");
                sb.Append($"<span class=\"link-ico\">{WalletLinkIcons.Svg(providerKey)}</span>");
                sb.Append($"<span class=\"link-label\">{WebUtility.HtmlEncode(LinkLabel(link.Url))}</span>");
                if (link.Verified)
                {
                    sb.Append("<span class=\"link-check\" aria-label=\"verified\">\u2713</span>");
                }
                sb.Append("</a>");
            }
            sb.Append("</div>");
        }

        sb.Append("<h2 class=\"section-title\">Badges</h2>");

        if (badges.Count == 0)
        {
            sb.Append("<p class=\"empty\">No badges to show yet.</p>");
        }
        else
        {
            sb.Append("<div class=\"badges\">");
            foreach (var badge in badges)
            {
                var grantUrl = badge.GetGrantPageUrl();
                sb.Append("<figure class=\"badge\">");
                if (!string.IsNullOrWhiteSpace(grantUrl))
                {
                    sb.Append($"<a class=\"badge-link\" href=\"{WebUtility.HtmlEncode(grantUrl)}\" target=\"_blank\" rel=\"noopener\" title=\"View badge grant\">");
                }
                if (!string.IsNullOrWhiteSpace(badge.Image))
                {
                    sb.Append($"<img src=\"{WebUtility.HtmlEncode(badge.Image)}\" alt=\"\" loading=\"lazy\"/>");
                }
                else
                {
                    sb.Append("<div class=\"badge-placeholder\">🏅</div>");
                }
                sb.Append($"<figcaption>{WebUtility.HtmlEncode(badge.Title)}</figcaption>");
                if (!string.IsNullOrWhiteSpace(grantUrl))
                {
                    sb.Append("</a>");
                }
                if (!string.IsNullOrWhiteSpace(badge.IssuerName))
                {
                    sb.Append($"<span class=\"issuer\">{WebUtility.HtmlEncode(badge.IssuerName!)}</span>");
                }
                sb.Append("</figure>");
            }
            sb.Append("</div>");
        }

        if (imports is { Count: > 0 })
        {
            sb.Append("<h2 class=\"section-title\">Manually imported badges</h2><p>Not issuer-verified.</p><div class=\"badges\">");
            foreach (var badge in imports)
            {
                sb.Append("<figure class=\"badge\">");
                if (!string.IsNullOrWhiteSpace(badge.Image))
                    sb.Append($"<img src=\"{WebUtility.HtmlEncode(badge.Image)}\" alt=\"\" loading=\"lazy\"/>");
                else
                    sb.Append("<div class=\"badge-placeholder\">🏅</div>");
                sb.Append($"<figcaption>{WebUtility.HtmlEncode(badge.Title)}</figcaption>");
                if (!string.IsNullOrWhiteSpace(badge.IssuerName))
                    sb.Append($"<span class=\"issuer\">{WebUtility.HtmlEncode(badge.IssuerName)}</span>");
                sb.Append("<span class=\"issuer\">Not issuer-verified</span></figure>");
            }
            sb.Append("</div>");
        }
        sb.Append("<footer class=\"foot\">Powered by BadgeFed</footer>");
        sb.Append("</main></body></html>");
        return sb.ToString();
    }

    private static string LinkLabel(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var host = uri.Host.Replace("www.", string.Empty);
            var path = uri.AbsolutePath.Trim('/');
            return string.IsNullOrEmpty(path) ? host : $"{host}/{path}";
        }
        return url;
    }

    private const string Css = @"
:root{color-scheme:light dark}
*{box-sizing:border-box}
body{margin:0;font-family:system-ui,-apple-system,'Segoe UI',Roboto,sans-serif;background:#f4f5f7;color:#1a1a2e;display:flex;flex-direction:column;align-items:center;min-height:100vh}
@media (prefers-color-scheme:dark){body{background:#12121c;color:#f0f0f5}.card{background:#1c1c2b !important;box-shadow:none !important}.cc-nav{background:#1c1c2b !important;border-bottom-color:#2a2a3d !important}.cc-links a{color:#c9c9de}}
.cc-nav{width:100%;background:#fff;border-bottom:1px solid #e6e6ef}
.cc-nav-inner{max-width:1100px;margin:0 auto;padding:.75rem 1.5rem;display:flex;align-items:center;justify-content:space-between;gap:1rem;flex-wrap:wrap}
.cc-brand{display:inline-flex;align-items:center;text-decoration:none}
.cc-brand img{height:44px;width:auto;display:block}
.cc-links{display:flex;gap:1.75rem;align-items:center;flex-wrap:wrap}
.cc-links a{display:inline-flex;align-items:center;gap:.4rem;color:#3b3b5c;text-decoration:none;font-weight:600;font-size:.95rem}
.cc-links a i{color:#7c3aed;font-size:.95rem}
.cc-links a:hover{color:#6366f1}
.card{background:#fff;max-width:640px;width:100%;border-radius:20px;box-shadow:0 10px 40px rgba(0,0,0,.08);padding:2.5rem 2rem;text-align:center;margin:2rem 1rem}
.avatar{width:120px;height:120px;border-radius:50%;object-fit:cover;margin:0 auto 1rem;display:block}
.avatar-fallback{display:flex;align-items:center;justify-content:center;font-size:3rem;font-weight:700;color:#fff;background:linear-gradient(135deg,#6366f1,#a855f7)}
h1{margin:.25rem 0;font-size:1.6rem}
.handle{color:#6366f1;font-weight:600;margin:.25rem 0 1rem;font-family:ui-monospace,monospace}
.bio{color:#555;margin:0 auto 1.5rem;max-width:34rem}
.links{display:flex;flex-wrap:wrap;justify-content:center;gap:.5rem;margin:0 auto 1.5rem}
.link-chip{display:inline-flex;align-items:center;gap:.4rem;padding:.4rem .75rem;border:1px solid #e2e2ec;border-radius:999px;text-decoration:none;color:#444;font-size:.85rem;font-weight:600}
.link-chip:hover{border-color:#6366f1;color:#6366f1}
.link-chip.is-verified{border-color:#bbf7d0;background:#f0fdf4}
.link-ico{display:inline-flex;color:#555}
.link-chip.is-verified .link-ico{color:#16a34a}
.link-check{color:#16a34a;font-weight:800}
@media (prefers-color-scheme:dark){.link-chip{border-color:#33334a;color:#d5d5e5}.link-chip.is-verified{background:#14261b;border-color:#1f5133}}
.section-title{font-size:1rem;text-transform:uppercase;letter-spacing:.08em;color:#888;margin:2rem 0 1rem}
.badges{display:grid;grid-template-columns:repeat(auto-fill,minmax(140px,1fr));gap:1.25rem}
.badge{margin:0;display:flex;flex-direction:column;align-items:center;gap:.4rem}
.badge img{width:96px;height:96px;object-fit:contain}
.badge-link{display:flex;flex-direction:column;align-items:center;gap:.4rem;text-decoration:none;color:inherit}
.badge-link:hover figcaption{color:#6366f1;text-decoration:underline}
.badge-placeholder{width:96px;height:96px;display:flex;align-items:center;justify-content:center;font-size:2.5rem;background:#eef;border-radius:12px}
.badge figcaption{font-weight:600;font-size:.9rem;line-height:1.2}
.issuer{font-size:.75rem;color:#999}
.empty{color:#999;padding:1.5rem 0}
.foot{margin-top:2.5rem;font-size:.75rem;color:#aaa}
";
}
