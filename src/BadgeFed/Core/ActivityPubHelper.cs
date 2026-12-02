namespace BadgeFed.Core
{
    public class ActivityPubHelper
    {
        public static string? GetHandleFromActorUrl(string? actorUrl)
        {
            if (!Uri.TryCreate(actorUrl, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host))
                return null;

            var path = uri.AbsolutePath.TrimEnd('/');
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var username = segments switch
            {
                ["users", var user, ..] => user,
                [var wallet] when wallet.StartsWith('@') => wallet[1..],
                _ => null
            };
            if (string.IsNullOrEmpty(username)) return null;

            return $"@{username}@{uri.Host}";
        }

        public static bool IsActivityPubRequest(string acceptHeader)
        {
            var accept = acceptHeader.ToLower();
            return accept.Contains("application/json") || accept.Contains("application/activity") || accept.Contains("application/ld+json");
        }
    }
}