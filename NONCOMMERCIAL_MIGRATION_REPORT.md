# Non-commercial fork migration report

Date: 2026-12-02

## Status

**The feature migration is not complete.** This report is the only change committed on
`migration/noncommercial-features`; the branch does not yet contain the wallet, social,
claiming, or email-import implementation. Do not treat it as a release or enable any
of those features based on this report.

The comparison used BadgeFed main at `e2c41486c746f57749d3e5fa932e8bee213e79f7`
and community-credentials at `1b09dd777e1458ed50a96c80e1b499a225825678`,
plus the fork's uncommitted email-import changes. Their common ancestor is
`3d453c3f5ccd95c20468ad8032d425b2e062aaff`. No fork changes were modified.

An experimental port exists only in the agent's isolated session workspace. It is
incomplete and is not part of this branch. Its application build succeeded on Windows,
but the build does not verify federation, UI, feature-flag behavior, or compatibility.
The WSL checkout has no .NET SDK installed.

## Scope and comparison

| Area | Fork capability | Migration considerations |
| --- | --- | --- |
| Wallet | External-provider login, wallet actor/inbox, badge sync, profile links, visibility, administration | Port the identity, storage, routes, UI, discovery, worker and account-deletion paths together. Preserve upstream actor URLs and badge federation. |
| Email imports | Uncommitted email verification and manual OB2/OB3 JSON/VC-JWT import | Bring the uncommitted files as well as tracked files. Imports are recipient-matched, not issuer-verified; they remain separate from ActivityPub and hidden by default. |
| Social | Native badge replies, images and likes for GitHub/LinkedIn; Mastodon API path for Mastodon users | Native publishing is already default-off through `NativeSocial:Enabled` in the fork. Retain the Mastodon path and do not silently substitute wallet identities when remote calls fail. |
| Claiming | Profile ownership checks and claim flow | Depends on wallet login and profile matching; gate UI and endpoints together. |
| OIDC | OpenIddict broker code and independent storage | Fork code exists but its registration method is not called in the fork's current `Program.cs`. Do not describe it as active or enable it accidentally; assess security and operational requirements before wiring it. |
| Issuance | Upstream now has Open Badges 3 credential, issuer, achievement and key endpoints and signed VC-JWT issuance | Preserve upstream implementation and its tests. The fork's manual import is a separate feature and is not equivalent to upstream issuance. |
| Other changes | Sessionize import, analytics queue, job processing, federation helpers and administrative UX | Review each diff against the common ancestor and upstream; do not overwrite newer upstream changes wholesale. |
| Payments | Fork contains Stripe, billing settings, subscriptions, migrations and related screens | Do not port these. At the user's direction, preserve the pre-existing upstream no-op billing interface and hooks for compatibility. |

Both trees target .NET 10 despite older fork contributor guidance mentioning .NET 9.
Upstream main includes additional Open Badges and ActivityPub testing projects that must
not be removed when applying fork changes.

## Feature-flag requirements

Use explicit configuration with documented defaults and dependencies. A sensible
compatibility baseline is default-off for newly ported wallet, email import, claiming,
and native social functionality. A disabled feature must not merely hide a link:
check direct endpoints, OAuth callbacks, public actor and WebFinger discovery, background
workers, user interface, and authorization. Preserve existing upstream Mastodon and
badge federation behavior with all new flags disabled.

Wallet-dependent features should fail configuration validation or remain unavailable
when the wallet is disabled. In particular, do not expose OIDC routes without its
required services or silently enable a broker from copied source. Ensure activity
delivery and deletion semantics remain correct when features are turned off after use.

## Validation and release gates

- Run upstream Open Badges 3 and ActivityPub tests, plus build and existing fork
  social and wallet-import smoke tests against the port.
- Test flag combinations and direct requests, including WebFinger, wallet actor/inbox,
  OAuth callbacks, claim routes and social write endpoints.
- Test existing badge issuance, verification, acceptance, signed VC-JWT and Mastodon
  interactions with the new features disabled.
- Verify email expiry, attempt and send limits, delivery failures, private-by-default
  imports, public labels, and per-user access. Configure persistent shared Data
  Protection keys and email delivery for deployments that enable email imports.
- Exercise real federation, delivery retries, image handling, moderation and deletion
  before considering the native social feature production-ready. Local smoke tests
  alone do not establish interoperability.
- Confirm wallet/issuer slug collision handling and database migration/backups for
  existing deployments.
- Check that no `BadgeFed.CommunityCredentials` namespace or fork Stripe implementation
  appears in the upstream application.

## Future synchronization back to the fork

Do not merge the fork wholesale into BadgeFed or copy its older versions of upstream
Open Badges files over main. Once the upstream migration is reviewed, synchronize
back by reconciling upstream namespaces, routes, configuration defaults, database
migrations and tests with the fork's existing wallet databases and identities.
Data Protection purpose strings, cookie/authentication schemes, actor URLs and stored
identifiers may be compatibility contracts even when namespaces change. Plan and test
any required data conversion; renaming C# namespaces alone is not a data migration.
