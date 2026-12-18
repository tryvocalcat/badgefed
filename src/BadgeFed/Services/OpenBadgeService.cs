using System.Text.Json;
using System.Security.Cryptography;
using System.Globalization;
using BadgeFed.Models;

namespace BadgeFed.Services
{
    public class OpenBadgeService
    {
        private readonly LocalScopedDb _localDbService;
        private const string VcContext = "https://www.w3.org/ns/credentials/v2";
        private const string OpenBadgeContext = "https://purl.imsglobal.org/spec/ob/v3p0/context-3.0.3.json";

        public OpenBadgeService(LocalScopedDb localDbService)
        {
            _localDbService = localDbService;
        }

        public object GetIssuerObject(Actor actor)
        {
            var issuer = new
            {
                _context = "https://w3id.org/openbadges/v2",
                type = "Profile",
                id = $"https://{actor.Domain}/openbadge/issuer/{actor.Domain}/{actor.Username}",
                name = actor.FullName,
                url = actor.Uri, // this is critical for BadgeFed compatibility
                email = $"{actor.Username}@{actor.Domain}"
            };

            return issuer;
        }

        public string GetIssuerJson(Actor actor)
        {
            var issuer = GetIssuerObject(actor);
            
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };

            var json = JsonSerializer.Serialize(issuer, options);
            json = json.Replace("\"_context\":", "\"@context\":");

            return json;
        }

        public object GetBadgeClassObject(Badge badge, Actor actor)
        {
            var badgeClass = new
            {
                _context = "https://w3id.org/openbadges/v2",
                type = "BadgeClass",
                id = $"https://{actor.Domain}/openbadge/class/{badge.Id}",
                name = badge.Title,
                description = badge.Description,
                image = $"https://{actor.Domain}{badge.Image}",
                criteria = new
                {
                    narrative = badge.EarningCriteria
                },
                issuer = GetIssuerObject(actor)
            };

            return badgeClass;
        }

        public string GetBadgeClassJson(Badge badge, Actor actor)
        {
            var badgeClass = GetBadgeClassObject(badge, actor);
            
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };

            var json = JsonSerializer.Serialize(badgeClass, options);
            json = json.Replace("\"_context\":", "\"@context\":");

            return json;
        }

        public object GetOpenBadgeObject(BadgeRecord record)
        {
            if (record.Badge == null || record.Badge.Id <= 0)
            {
                record.Badge = _localDbService.GetBadgeDefinitionById(record.Badge?.Id ?? 0);
            }

            if (record.Actor == null)
            {
                record.Actor = _localDbService.GetActorByFilter($"Uri = \"{record.IssuedBy}\"") ?? new Actor();
            }

            var badge = _localDbService.GetBadgeById(record.Badge.Id);
            var actor = record.Actor;
            var noteId = record.NoteId.Substring(record.NoteId.LastIndexOf('/') + 1);

            var openBadge = new
            {
                _context = "https://w3id.org/openbadges/v2",
                type = "Assertion",
                id = $"https://{actor.Domain}/openbadge/{noteId}",
                recipient = new
                {
                    type = "url",
                    identity = record.IssuedToSubjectUri, // this is critical for BadgeFed compatibility
                    hashed = false
                },
                badge = new {
                    _context = "https://w3id.org/openbadges/v2",
                    type = "BadgeClass",
                    id = $"https://{actor.Domain}/openbadge/class/{badge.Id}",
                    name = badge.Title,
                    description = badge.Description,
                    image = $"https://{actor.Domain}{badge.Image}",
                    criteria = new
                    {
                        narrative = badge.EarningCriteria
                    },
                    issuer = GetIssuerObject(actor)
                },
                verification = new
                {
                    type = "hosted"
                },
                issuedOn = record.IssuedOn.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                evidence = new[]
                {
                    new
                    {
                        type = "Evidence",
                        id = $"https://{actor.Domain}/view/grant/{noteId}",
                        narrative = "This badge was issued through BadgeFed, a decentralized badge issuing platform using ActivityPub."
                    }
                }
            };

            return openBadge;
        }

        public string GetOpenBadgeJson(BadgeRecord record)
        {
            var openBadge = GetOpenBadgeObject(record);
            
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            };

            var json = JsonSerializer.Serialize(openBadge, options);
            json = json.Replace("\"_context\":", "\"@context\":");

            return json;
        }

        /// <summary>
        /// Creates the Open Badges 3.0 issuer profile for an actor.
        /// </summary>
        /// <param name="actor">The issuer actor.</param>
        /// <returns>The issuer profile as a JSON-serializable object.</returns>
        public object GetV3IssuerObject(Actor actor)
        {
            var issuerId = GetV3IssuerId(actor);
            var profile = new Dictionary<string, object?>
            {
                ["@context"] = new object[]
                {
                    VcContext,
                    OpenBadgeContext,
                    new Dictionary<string, object>
                    {
                        ["verificationMethod"] = new Dictionary<string, string>
                        {
                            ["@id"] = "https://vocalcat.com/badgefed/1.0#verificationMethod",
                            ["@type"] = "@id"
                        }
                    }
                },
                ["id"] = issuerId,
                ["type"] = "Profile",
                ["name"] = actor.FullName,
                ["url"] = actor.Uri?.ToString()
            };

            if (!string.IsNullOrWhiteSpace(actor.PublicKeyPemClean))
            {
                profile["verificationMethod"] = GetV3KeyId(actor);
            }

            return profile;
        }

        /// <summary>
        /// Exports an actor's RSA public key in JSON Web Key format.
        /// </summary>
        /// <param name="actor">The issuer actor.</param>
        /// <returns>The public RSA key as a JSON-serializable JWK.</returns>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the actor does not have a public key.
        /// </exception>
        public object GetV3PublicJwk(Actor actor)
        {
            if (string.IsNullOrWhiteSpace(actor.PublicKeyPemClean))
            {
                throw new InvalidOperationException("The issuer public key is unavailable.");
            }

            using var rsa = RSA.Create();
            rsa.ImportFromPem(actor.PublicKeyPemClean);
            if (rsa.KeySize < 2048)
            {
                throw new CryptographicException("The issuer RSA key must be at least 2048 bits.");
            }

            var parameters = rsa.ExportParameters(false);

            if (parameters.Modulus == null || parameters.Exponent == null)
            {
                throw new CryptographicException("The issuer public key is not a valid RSA key.");
            }

            return new
            {
                kty = "RSA",
                use = "sig",
                alg = "RS256",
                kid = GetV3KeyId(actor),
                n = Base64UrlEncode(parameters.Modulus),
                e = Base64UrlEncode(parameters.Exponent)
            };
        }

        /// <summary>
        /// Creates a standalone Open Badges 3.0 Achievement resource.
        /// </summary>
        /// <param name="badge">The BadgeFed badge definition.</param>
        /// <param name="actor">The issuer actor.</param>
        /// <returns>The Achievement as a JSON-serializable object.</returns>
        public object GetV3AchievementObject(Badge badge, Actor actor)
        {
            var achievement = GetV3Achievement(badge, actor);
            achievement["@context"] = new[] { VcContext, OpenBadgeContext };
            return achievement;
        }

        /// <summary>
        /// Creates a VC-JWT containing the Open Badges 3.0 credential for a grant.
        /// </summary>
        /// <param name="record">The accepted badge grant with its badge and issuer loaded.</param>
        /// <returns>A compact RS256-signed VC-JWT.</returns>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the issuer signing key or grant identifiers are unavailable.
        /// </exception>
        public string GetV3CredentialJwt(BadgeRecord record)
        {
            var actor = record.Actor;
            var badge = record.Badge;
            if (actor == null || badge == null ||
                badge.Id <= 0 ||
                string.IsNullOrWhiteSpace(actor.Domain) ||
                string.IsNullOrWhiteSpace(actor.Username) ||
                string.IsNullOrWhiteSpace(actor.PrivateKeyPemClean) ||
                string.IsNullOrWhiteSpace(actor.PublicKeyPemClean) ||
                string.IsNullOrWhiteSpace(record.NoteId))
            {
                throw new InvalidOperationException("The grant is missing required Open Badges 3.0 signing data.");
            }

            if (!Uri.TryCreate(record.IssuedToSubjectUri, UriKind.Absolute, out var recipientUri) ||
                (recipientUri.Scheme != Uri.UriSchemeHttp && recipientUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException("The recipient identifier must be an absolute HTTP or HTTPS URL.");
            }

            var credentialId = GetV3CredentialId(record, actor);
            var issuerId = GetV3IssuerId(actor);
            var issuedDate = DateTime.SpecifyKind(record.IssuedOn, DateTimeKind.Utc);
            var issuedAt = new DateTimeOffset(issuedDate);
            var achievement = GetV3Achievement(badge, actor);
            var credential = new Dictionary<string, object?>
            {
                ["@context"] = new object[]
                {
                    VcContext,
                    OpenBadgeContext,
                    new Dictionary<string, object>
                    {
                        ["badgefedActivityPubNote"] = new Dictionary<string, string>
                        {
                            ["@id"] = "https://vocalcat.com/badgefed/1.0#activityPubNote",
                            ["@type"] = "@id"
                        }
                    }
                },
                ["id"] = credentialId,
                ["type"] = new[] { "VerifiableCredential", "AchievementCredential" },
                ["name"] = badge.Title,
                ["issuer"] = new { id = issuerId, type = "Profile", name = actor.FullName, url = actor.Uri?.ToString() },
                ["badgefedActivityPubNote"] = record.NoteId,
                ["validFrom"] = issuedAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                ["awardedDate"] = issuedAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                ["credentialSubject"] = new
                {
                    id = record.IssuedToSubjectUri,
                    type = "AchievementSubject",
                    achievement
                }
            };

            var header = new
            {
                alg = "RS256",
                typ = "JWT",
                kid = GetV3KeyId(actor)
            };
            var payload = new Dictionary<string, object?>
            {
                ["iss"] = issuerId,
                ["jti"] = credentialId,
                ["nbf"] = issuedAt.ToUnixTimeSeconds(),
                ["sub"] = record.IssuedToSubjectUri,
                ["vc"] = credential
            };

            var encodedHeader = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(header));
            var encodedPayload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payload));
            var signingInput = $"{encodedHeader}.{encodedPayload}";

            using var rsa = RSA.Create();
            rsa.ImportFromPem(actor.PrivateKeyPemClean);
            if (rsa.KeySize < 2048)
            {
                throw new CryptographicException("The issuer RSA key must be at least 2048 bits.");
            }

            var signature = rsa.SignData(
                System.Text.Encoding.ASCII.GetBytes(signingInput),
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);

            using var publicRsa = RSA.Create();
            publicRsa.ImportFromPem(actor.PublicKeyPemClean);
            if (!publicRsa.VerifyData(
                System.Text.Encoding.ASCII.GetBytes(signingInput),
                signature,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1))
            {
                throw new CryptographicException("The issuer signing keys do not match.");
            }

            return $"{signingInput}.{Base64UrlEncode(signature)}";
        }

        public BadgeRecord? GetOpenBadgeFromBadgeRecord(string noteId)
        {
            var record = _localDbService.GetGrantByNoteId(noteId);
            
            if (record == null)
            {
                return null;
            }

            var badge = _localDbService.GetBadgeDefinitionById(record.Badge.Id);
            var actor = _localDbService.GetActorByFilter($"Uri = \"{record.IssuedBy}\"");

            if (badge != null && actor != null)
            {
                record.Badge = badge;
                record.Actor = actor;
            }

            return record;
        }

        private static string GetV3IssuerId(Actor actor) =>
            $"https://{actor.Domain}/openbadge/v3/issuer/{actor.Domain}/{Uri.EscapeDataString(actor.Username)}";

        private static string GetV3KeyId(Actor actor) =>
            $"https://{actor.Domain}/openbadge/v3/key/{actor.Domain}/{Uri.EscapeDataString(actor.Username)}";

        private static string GetV3AchievementId(Badge badge, Actor actor) =>
            $"https://{actor.Domain}/openbadge/v3/achievement/{badge.Id}";

        private static string GetV3CredentialId(BadgeRecord record, Actor actor)
        {
            var grantId = record.NoteId!.TrimEnd('/').Split('/').Last();
            return $"https://{actor.Domain}/openbadge/v3/credential/{Uri.EscapeDataString(grantId)}";
        }

        private static Dictionary<string, object> GetV3Achievement(Badge badge, Actor actor)
        {
            if (string.IsNullOrWhiteSpace(badge.Title) || badge.Description == null || badge.EarningCriteria == null)
                throw new InvalidOperationException("The badge is missing required Open Badges 3.0 achievement data.");

            var achievement = new Dictionary<string, object>
            {
                ["type"] = "Achievement",
                ["id"] = GetV3AchievementId(badge, actor),
                ["name"] = badge.Title,
                ["description"] = badge.Description,
                ["criteria"] = new { narrative = badge.EarningCriteria }
            };
            var image = GetBadgeImageUrl(badge, actor);
            if (!string.IsNullOrEmpty(image))
                achievement["image"] = new { id = image, type = "Image" };
            return achievement;
        }

        private static string GetBadgeImageUrl(Badge badge, Actor actor)
        {
            if (string.IsNullOrWhiteSpace(badge.Image))
            {
                return string.Empty;
            }

            if (Uri.TryCreate(badge.Image, UriKind.Absolute, out var imageUri) && !imageUri.IsFile)
            {
                return imageUri.ToString();
            }

            return $"https://{actor.Domain}{(badge.Image.StartsWith('/') ? string.Empty : "/")}{badge.Image}";
        }

        private static string Base64UrlEncode(byte[] value) =>
            Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
