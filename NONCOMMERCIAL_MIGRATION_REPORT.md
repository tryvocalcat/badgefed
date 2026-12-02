# Non-commercial fork migration report

## Baseline and status

This branch ports the major non-commercial wallet, claiming and social features for
testing; it is not a production release. The comparison used BadgeFed main at
`e2c41486c746f57749d3e5fa932e8bee213e79f7`, community-credentials at
`1b09dd777e1458ed50a96c80e1b499a225825678`, and the fork's uncommitted manual import
changes. Their common ancestor is `3d453c3f5ccd95c20468ad8032d425b2e062aaff`.
The fork was not modified by the migration. Both projects target .NET 10.

| Area | Branch changes and important differences from main |
| --- | --- |
| Wallet | Provider login, profile and ActivityPub actor/inbox, identity links, sync, visibility, management, wallet administration and WebFinger integration. Uses a separate wallet database. |
| Manual imports | Verified email for recipient matching only; paste/upload OB2 or OB3 JSON or VC-JWT into the wallet. Imports are separate from federation, hidden by default, and labelled as not issuer-verified. |
| Claiming | Profile ownership and wallet-based badge claiming. |
| Social | Native badge replies, likes and image handling for wallet identities, social delivery jobs and moderation; existing Mastodon interactions remain a separate path. |
| General improvements | Federation helpers, job and analytics processing, Sessionize import, administrative views, export and related UX changes, and a SQLite badge-record foreign-key repair migration. |
| Issuance | Retains upstream Open Badges 3 signing, credential and issuer endpoints; manual imports do not issue credentials. |
| Third-party social broker | The obsolete GoToSocial OIDC broker is excluded; native social replaces that approach. Existing provider login remains available. |
| Payments | No fork Stripe implementation, charging pages, billing settings or commercial migrations were ported. Pre-existing upstream no-op billing interfaces and hooks remain as requested. |

This is not a guarantee that every non-commercial fork change was migrated: review
the remaining fork diff before claiming exhaustive parity.

## Feature switches

The following configuration keys default to `false`. Environment variables use
double underscores, for example `Features__Wallet=true`. Set them in deployment
configuration and restart the application; there is no database/admin toggle.

| Key | Effect and dependency |
| --- | --- |
| `Features:Wallet` | Wallet UI, actor, authentication callbacks, discovery and administration. |
| `Features:WalletImports` | Email verification and manual imports; requires wallet. Existing imports are not publicly displayed while disabled. |
| `Features:WalletSync` | Wallet badge synchronization; requires wallet. |
| `Features:Claiming` | Claim UI and endpoints; requires wallet. |
| `NativeSocial:Enabled` | Enables the existing native-social subsystem; requires wallet. |
| `Features:SocialReplies` | Native social reply creation; requires wallet and native social. |
| `Features:SocialLikes` | Native social likes; requires wallet and native social. |
| `Features:SocialImages` | Native social image uploads; also requires native replies. |

For example, enable the wallet and imports with `Features__Wallet=true` and
`Features__WalletImports=true`. For native replies add `NativeSocial__Enabled=true`
and `Features__SocialReplies=true`; enable likes and images separately. Disabling
the write switches does not delete data: read/deletion paths can remain available.
Mastodon API interactions are not switched off by the native-social switches.
Existing upstream issuance and federation must remain usable with new switches off.

Configure at least one wallet login provider using the existing `GitHubConfig`,
`LinkedInConfig` or `GoogleConfig` credentials, or the Mastodon login setup. Add the
appropriate `/signin-wallet-*` callback URLs to the providers. Configure email
delivery through `EmailSettings` and persist/share ASP.NET Data Protection keys across
restarts and instances before enabling imports. Verification uses an eight-digit
code, a ten-minute lifetime, five attempts, and three sends per user/address per
15 minutes. A failed delivery is reported rather than silently verifying an email.

Imports require an embedded badge/achievement and a recipient email match, including
supported salted SHA-256 identities. Import is **not** signature, issuer, revocation
or full-schema verification; do not treat it as proof of issuance. It does not fetch
all badges assigned to an address from external issuers.

## Verification and release gates

- Windows .NET build and local automated checks: 38 wallet import checks, 167 social
  smoke checks, and 24 targeted upstream Open Badges/ActivityPub, migration and
  feature-switch tests passed. Smoke tests use local fixtures, not real services.
- Feature-switch unit tests exercise dependencies and the middleware's route decision,
  not an exhaustive HTTP, browser, OAuth or long-lived Blazor circuit test.
- Real email delivery, OAuth providers, live federation, social delivery retries,
  moderation and image handling have not been verified. Test these and existing
  Mastodon workflows before production.
- Back up and test migrations on representative existing databases. Migration 2.4.0
  rebuilds `BadgeRecord` to repair the malformed foreign key. Test custom
  indexes/triggers and issuer/wallet slug collisions.
- Build output reports existing package advisories, including Magick.NET 14.7.0.
  Review and remediate dependencies independently before deployment.
- The WSL checkout has no .NET SDK; automated validation was run in the Windows
  migration workspace, not in WSL.

## Synchronizing back to the fork

Reconcile routes, namespace changes, feature defaults, storage and migrations rather
than copying older fork versions over upstream Open Badges files. The email-verification
Data Protection purpose string retains its original fork name as a compatibility
contract; cookie/authentication schemes, actor URLs and stored identifiers may also
be contracts. Verify existing wallet data, key persistence, recipient identity and
account-deletion semantics before switching an existing deployment.
Existing wallet databases may retain the unused `SocialActivated` column; it is not
removed or used by the application.
