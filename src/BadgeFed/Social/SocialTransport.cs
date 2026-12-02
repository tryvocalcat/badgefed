using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ActivityPubDotNet.Core;
using BadgeFed.Wallet.Services;
using BadgeFed.Services;

namespace BadgeFed.Social;

public sealed class SocialTransport(WalletDbService wallet, SocialStore store, ILogger<SocialTransport> logger)
{
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return false;
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return (b[0] & 0xe0) == 0x20
                && !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || (b[2] == 0x0d && b[3] == 0xb8)))
                && !(b[0] == 0x20 && b[1] == 0x02) && !(b[0] == 0x3f && b[1] == 0xff);
        return b[0] != 0 && b[0] != 10 && b[0] != 127 && b[0] < 224
            && !(b[0] == 100 && b[1] is >= 64 and <= 127)
            && !(b[0] == 169 && b[1] == 254) && !(b[0] == 172 && b[1] is >= 16 and <= 31)
            && !(b[0] == 192 && (b[1] == 168 || (b[1] == 0 && b[2] is 0 or 2) || (b[1] == 88 && b[2] == 99)))
            && !(b[0] == 198 && (b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100)))
            && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
    }

    public static Uri RemoteUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.Port != 443 || uri.UserInfo.Length != 0)
            throw new SocialValidationException("Social federation requires a public HTTPS URL.");
        return uri;
    }

    private static HttpClient Client()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
                if (addresses.Length == 0 || addresses.Any(a => !IsPublicAddress(a)))
                    throw new HttpRequestException("Social federation blocked a non-public network address.");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(addresses[0], context.DnsEndPoint.Port), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 256 * 1024 };
        HttpClientUserAgent.EnsurePresent(client);
        return client;
    }

    public async Task<JsonDocument> Fetch(string url, CancellationToken token)
    {
        using var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, RemoteUri(url));
        request.Headers.Accept.ParseAdd("application/activity+json");
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
    }

    public async Task<string> Deliver(string domain, string id, CancellationToken token)
    {
        var delivery = store.Delivery(domain, id);
        if (delivery == null) return "No delivery sent: this outbox item is missing or already finalized.";
        using var payload = JsonDocument.Parse(delivery.Payload);
        var type = payload.RootElement.GetProperty("type").GetString();
        if (type == "Like" && store.LikeActivityId(domain, delivery.Actor, delivery.ReplyId)
            != payload.RootElement.GetProperty("id").GetString())
        {
            store.SkipDelivery(id);
            return "No delivery sent: the Like was superseded.";
        }
        if (type is "Create" or "Like")
        {
            var reply = store.Reply(delivery.ReplyId)
                ?? throw new InvalidOperationException("Social delivery reply no longer exists.");
            if (reply.Deleted)
            {
                store.SkipDelivery(id);
                return "No delivery sent: the reply was deleted.";
            }
            try { BadgeSocialService.PublicBadge(new LocalScopedDb(domain), reply.Parent); }
            catch (SocialValidationException ex)
            {
                logger.LogInformation("Suppressed social delivery {Delivery}: {Reason}", id, ex.Message);
                store.SkipDelivery(id);
                return $"No delivery sent: {ex.Message}";
            }
        }
        var user = wallet.GetUserById(delivery.OwnerId)
            ?? throw new InvalidOperationException("Social delivery owner no longer exists.");
        if (user.Domain != domain) throw new InvalidOperationException("Social delivery domain mismatch.");
        using var actor = await Fetch(delivery.Target, token);
        if (actor.RootElement.GetProperty("id").GetString() != delivery.Target)
            throw new SocialValidationException("Remote actor identity changed.");
        var inbox = RemoteUri(actor.RootElement.GetProperty("inbox").GetString()!);
        using var client = Client();
        var helper = new ActorHelper(user.PrivateKeyPem, delivery.Actor + "#main-key", logger);
        await helper.SendPostSignedRequest(delivery.Payload, inbox, client, token);
        store.Delivered(id);
        return $"Remote inbox returned HTTP success: {inbox}. This does not confirm the remote server displayed the activity.";
    }

    public async Task<bool> Verify(HttpRequest request, byte[] body, string actor, CancellationToken token)
    {
        var parameters = Regex.Matches(request.Headers["Signature"].ToString(), "(\\w+)=\"([^\"]*)\"")
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        if (!parameters.TryGetValue("keyId", out var keyId) || !parameters.TryGetValue("signature", out var signature)
            || !parameters.TryGetValue("headers", out var signedHeaders)) return false;
        var headers = signedHeaders.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!new[] { "(request-target)", "host", "date", "digest" }.All(headers.Contains)) return false;
        if (!DateTimeOffset.TryParse(request.Headers.Date, out var date)
            || (DateTimeOffset.UtcNow - date).Duration() > TimeSpan.FromMinutes(5)) return false;
        var digest = "SHA-256=" + Convert.ToBase64String(SHA256.HashData(body));
        if (request.Headers["Digest"] != digest) return false;
        var actorUri = RemoteUri(actor);
        if (RemoteUri(keyId).Host != actorUri.Host) return false;
        using var document = await Fetch(actor, token);
        var root = document.RootElement;
        static string? Text(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (Text(root, "id") != actor || !root.TryGetProperty("publicKey", out var key)
            || Text(key, "id") != keyId || Text(key, "owner") != actor || Text(key, "publicKeyPem") is not { } pem)
            return false;
        var canonical = string.Join("\n", headers.Select(h => h == "(request-target)"
            ? $"(request-target): {request.Method.ToLowerInvariant()} {request.PathBase}{request.Path}{request.QueryString}"
            : $"{h}: {request.Headers[h]}"));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        return rsa.VerifyData(Encoding.UTF8.GetBytes(canonical), Convert.FromBase64String(signature),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }
}
