using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ActivityPubDotNet.Core;
using BadgeFed.Models;

namespace BadgeFed.Services;

/// <summary>Verifies ActivityPub-linked BadgeFed credentials before import.</summary>
public sealed class OpenBadgeV3ImportService
{
    private const int MaximumDocumentBytes = 128 * 1024;
    private const string NoteVocabulary = "https://vocalcat.com/badgefed/1.0#activityPubNote";
    private static readonly HttpClient Client = CreateClient();
    private readonly HttpClient _client;

    /// <summary>Creates a verifier with a restricted federation HTTP client.</summary>
    public OpenBadgeV3ImportService() : this(Client) { }

    internal OpenBadgeV3ImportService(HttpClient client) => _client = client;

    /// <summary>Validates an attachment and maps its signed credential to a badge record.</summary>
    /// <param name="token">The compact signed credential.</param>
    /// <param name="note">The ActivityPub note carrying the credential.</param>
    /// <returns>The verified record, ready for persistence.</returns>
    /// <exception cref="InvalidDataException">The credential or its issuer is invalid.</exception>
    public async Task<BadgeRecord> VerifyAsync(string token, ActivityPubNote note)
    {
        if (token.Length > MaximumDocumentBytes)
            throw new InvalidDataException("Credential exceeds the size limit.");

        var segments = token.Split('.');
        if (segments.Length != 3 || segments.Any(string.IsNullOrEmpty))
            throw new InvalidDataException("Credential is not a compact JWS.");

        using var header = ParseSegment(segments[0]);
        using var payload = ParseSegment(segments[1]);
        var h = header.RootElement;
        var p = payload.RootElement;
        if (GetString(h, "alg") != "RS256" || GetString(h, "typ") != "JWT" ||
            h.TryGetProperty("crit", out _) || h.TryGetProperty("jwk", out _))
            throw new InvalidDataException("Unsupported credential signing header.");

        var kid = RequireHttps(GetString(h, "kid"));
        var vc = GetObject(p, "vc");
        var issuer = GetObject(vc, "issuer");
        var subject = GetObject(vc, "credentialSubject");
        var achievement = GetObject(subject, "achievement");
        RequireOnlyProperties(vc, "@context", "id", "type", "name", "issuer", "badgefedActivityPubNote",
            "validFrom", "validUntil", "awardedDate", "credentialSubject");
        RequireOnlyProperties(issuer, "id", "type", "name", "url");
        RequireOnlyProperties(subject, "id", "type", "achievement");
        RequireOnlyProperties(achievement, "id", "type", "name", "description", "criteria", "image");
        GetString(issuer, "name");
        if (vc.TryGetProperty("name", out _))
            GetText(vc, "name");
        var actorUri = RequireHttps(GetString(issuer, "url"));
        var issuerUri = RequireHttps(GetString(issuer, "id"));
        var credentialUri = RequireHttps(GetString(vc, "id"));
        var subjectUri = RequireHttps(GetString(subject, "id"));
        var noteUri = RequireHttps(note.Id);
        RequireHttps(GetString(achievement, "id"));

        if (actorUri.Authority != issuerUri.Authority || actorUri.Authority != kid.Authority ||
            noteUri.Authority != actorUri.Authority ||
            GetString(issuer, "type") != "Profile" ||
            GetString(subject, "type") != "AchievementSubject" ||
            GetString(achievement, "type") != "Achievement" ||
            !HasType(vc, "VerifiableCredential") || !HasType(vc, "AchievementCredential") ||
            GetString(p, "iss") != issuerUri.OriginalString ||
            GetString(p, "jti") != credentialUri.OriginalString ||
            GetString(p, "sub") != subjectUri.OriginalString ||
            GetString(vc, "badgefedActivityPubNote") != note.Id ||
            note.AttributedTo != actorUri.OriginalString ||
            !HasExpectedContext(vc))
            throw new InvalidDataException("Credential identity or ActivityPub note binding is invalid.");

        if (!vc.TryGetProperty("validFrom", out var from) || !TryGetDate(from, out var validFrom) ||
            !p.TryGetProperty("nbf", out var nbf) || nbf.ValueKind != JsonValueKind.Number ||
            !nbf.TryGetInt64(out var nbfSeconds) ||
            validFrom.ToUnixTimeSeconds() != nbfSeconds || validFrom > DateTimeOffset.UtcNow)
            throw new InvalidDataException("Credential validity start is invalid.");

        if (vc.TryGetProperty("awardedDate", out var awarded) &&
            !TryGetDate(awarded, out _))
            throw new InvalidDataException("Credential award date is invalid.");

        if (vc.TryGetProperty("validUntil", out var until))
        {
            if (!TryGetDate(until, out var validUntil) ||
                !p.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number ||
                !exp.TryGetInt64(out var expSeconds) ||
                validUntil.ToUnixTimeSeconds() != expSeconds || validUntil <= DateTimeOffset.UtcNow)
                throw new InvalidDataException("Credential expiry is invalid.");
        }
        else if (p.TryGetProperty("exp", out _))
            throw new InvalidDataException("Credential expiry claims do not match.");

        var title = GetString(achievement, "name");
        var description = GetText(achievement, "description");
        var criteriaObject = GetObject(achievement, "criteria");
        RequireOnlyProperties(criteriaObject, "narrative");
        var criteria = GetText(criteriaObject, "narrative");
        // The 500-character activity log entry prefixes the issuer URI with "Issued by ".
        if (title.Length < 2 || title.Length > 100 || description.Length > 500 || criteria.Length > 500 ||
            actorUri.OriginalString.Length > 490)
            throw new InvalidDataException("Credential metadata cannot be stored.");
        var image = string.Empty;
        if (achievement.TryGetProperty("image", out _))
        {
            var imageObject = GetObject(achievement, "image");
            RequireOnlyProperties(imageObject, "id", "type");
            if (GetString(imageObject, "type") != "Image")
                throw new InvalidDataException("Achievement image type is invalid.");
            image = GetString(imageObject, "id");
            RequireHttps(image);
        }

        using var profile = await FetchJsonAsync(issuerUri);
        var profileRoot = profile.RootElement;
        if (GetString(profileRoot, "id") != issuerUri.OriginalString ||
            GetString(profileRoot, "type") != "Profile" ||
            GetString(profileRoot, "url") != actorUri.OriginalString ||
            GetString(profileRoot, "verificationMethod") != kid.OriginalString)
            throw new InvalidDataException("Issuer profile does not authorize the actor and key.");

        using var actor = await FetchJsonAsync(actorUri);
        var actorRoot = actor.RootElement;
        var publicKey = GetObject(actorRoot, "publicKey");
        if (GetString(actorRoot, "id") != actorUri.OriginalString ||
            GetString(publicKey, "owner") != actorUri.OriginalString)
            throw new InvalidDataException("ActivityPub actor does not authorize its public key.");

        using var actorRsa = RSA.Create();
        actorRsa.ImportFromPem(GetString(publicKey, "publicKeyPem"));
        using var jwk = await FetchJsonAsync(kid);
        var key = jwk.RootElement;
        if (GetString(key, "kty") != "RSA" || GetString(key, "kid") != kid.OriginalString ||
            GetString(key, "alg") != "RS256" || GetString(key, "use") != "sig")
            throw new InvalidDataException("Credential JWK is invalid.");

        using var rsa = RSA.Create();
        rsa.ImportParameters(new RSAParameters
        {
            Modulus = Decode(GetString(key, "n")),
            Exponent = Decode(GetString(key, "e"))
        });
        if (rsa.KeySize < 2048 || actorRsa.KeySize < 2048 ||
            !CryptographicOperations.FixedTimeEquals(rsa.ExportSubjectPublicKeyInfo(), actorRsa.ExportSubjectPublicKeyInfo()) ||
            !rsa.VerifyData(Encoding.ASCII.GetBytes($"{segments[0]}.{segments[1]}"),
                Decode(segments[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("Credential signature or issuer key is invalid.");

        return new BadgeRecord
        {
            Context = "https://purl.imsglobal.org/spec/ob/v3p0/context-3.0.3.json",
            Title = title,
            Description = description,
            IssuedBy = actorUri.OriginalString,
            IssuedToSubjectUri = subjectUri.OriginalString,
            IssuedToName = subjectUri.OriginalString,
            IssuedOn = validFrom.UtcDateTime,
            AcceptedOn = DateTime.UtcNow,
            EarningCriteria = criteria,
            Image = image,
            NoteId = note.Id,
            IsExternal = true,
            Visibility = "Public"
        };
    }

    private async Task<JsonDocument> FetchJsonAsync(Uri uri)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaximumDocumentBytes)
            throw new InvalidDataException("Federation document exceeds the size limit.");
        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, timeout.Token)) != 0)
        {
            if (buffer.Length + read > MaximumDocumentBytes)
                throw new InvalidDataException("Federation document exceeds the size limit.");
            buffer.Write(chunk, 0, read);
        }
        return ParseJson(buffer.ToArray());
    }

    private static JsonDocument ParseSegment(string segment) => ParseJson(Decode(segment));

    private static JsonDocument ParseJson(byte[] bytes)
    {
        var document = JsonDocument.Parse(bytes);
        try
        {
            RejectDuplicateProperties(document.RootElement);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new InvalidDataException("JSON contains duplicate properties.");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                RejectDuplicateProperties(item);
        }
    }

    private static JsonElement GetObject(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Missing or invalid {property}.");
        return value;
    }

    private static string GetString(JsonElement element, string property)
    {
        var text = GetText(element, property);
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException($"Missing or invalid {property}.");
        return text;
    }

    private static string GetText(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"Missing or invalid {property}.");
        return value.GetString()!;
    }

    private static void RequireOnlyProperties(JsonElement element, params string[] permitted)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!permitted.Contains(property.Name, StringComparer.Ordinal))
                throw new InvalidDataException($"Unsupported credential property: {property.Name}.");
        }
    }

    private static bool TryGetDate(JsonElement element, out DateTimeOffset date)
    {
        date = default;
        if (element.ValueKind != JsonValueKind.String)
            return false;
        var text = element.GetString()!;
        var hasZone = text.EndsWith('Z') ||
            (text.Length >= 6 && (text[^6] == '+' || text[^6] == '-') && text[^3] == ':');
        return hasZone && element.TryGetDateTimeOffset(out date);
    }

    private static bool HasType(JsonElement element, string expected) =>
        element.TryGetProperty("type", out var types) && types.ValueKind == JsonValueKind.Array &&
        types.GetArrayLength() == 2 && types.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String) &&
        types.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == expected);

    private static bool HasExpectedContext(JsonElement vc)
    {
        if (!vc.TryGetProperty("@context", out var context) || context.ValueKind != JsonValueKind.Array ||
            context.GetArrayLength() != 3 ||
            context[0].ValueKind != JsonValueKind.String ||
            context[0].GetString() != "https://www.w3.org/ns/credentials/v2" ||
            context[1].ValueKind != JsonValueKind.String ||
            context[1].GetString() != "https://purl.imsglobal.org/spec/ob/v3p0/context-3.0.3.json" ||
            context[2].ValueKind != JsonValueKind.Object)
            return false;
        RequireOnlyProperties(context[2], "badgefedActivityPubNote");
        var term = GetObject(context[2], "badgefedActivityPubNote");
        RequireOnlyProperties(term, "@id", "@type");
        return GetString(term, "@id") == NoteVocabulary && GetString(term, "@type") == "@id";
    }

    private static Uri RequireHttps(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidDataException("Expected an absolute HTTPS URI without credentials or fragment.");
        return uri;
    }

    private static byte[] Decode(string value)
    {
        if (value.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
            throw new InvalidDataException("Invalid base64url encoding.");
        var base64 = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '='));
    }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
                foreach (var address in addresses)
                {
                    if (!IsPublic(address))
                        throw new HttpRequestException("Federation host resolves to a non-public address.");
                }
                foreach (var address in addresses)
                {
                    var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (SocketException)
                    {
                        socket.Dispose();
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
                throw new HttpRequestException("Unable to connect to the federation host.");
            }
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/activity+json, application/ld+json, application/json, application/jwk+json");
        return client;
    }

    private static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return (b[0] & 0xe0) == 0x20 &&
                !(b[0] == 0x20 && b[1] == 0x02) &&
                !(b[0] == 0x20 && b[1] == 0x01 && b[2] < 0x02) &&
                !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8);
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        return b[0] != 0 && b[0] != 10 && b[0] != 127 && b[0] < 224 &&
            !(b[0] == 100 && b[1] >= 64 && b[1] <= 127) &&
            !(b[0] == 169 && b[1] == 254) &&
            !(b[0] == 172 && b[1] >= 16 && b[1] <= 31) &&
            !(b[0] == 192 && (b[1] == 0 || b[1] == 168)) &&
            !(b[0] == 198 && (b[1] == 18 || b[1] == 19));
    }
}
