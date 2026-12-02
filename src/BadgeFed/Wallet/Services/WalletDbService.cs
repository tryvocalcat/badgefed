using System.Data.SQLite;
using System.Security.Cryptography;
using System.Text;
using BadgeFed.Wallet.Models;
using BadgeFed.Services;

namespace BadgeFed.Wallet.Services;

/// <summary>
/// Data access for the wallet (badge "receiver") feature. Deliberately backed by its own
/// SQLite database file (<c>wallet.db</c>), completely separate from BadgeFed's issuer/admin
/// database, per the community-credentials integration design. Reuses
/// <see cref="LocalDbService.GetDbPath"/> so it honours the same <c>DB_DATA</c> directory.
/// </summary>
public class WalletDbService
{
    private readonly string _connectionString;

    public string DbPath { get; }

    public WalletDbService()
    {
        DbPath = LocalDbService.GetDbPath("wallet.db");
        _connectionString = $"Data Source={DbPath};Version=3;";
        EnsureCreated();
    }

    private SQLiteConnection GetConnection() => new SQLiteConnection(_connectionString);

    private void EnsureCreated()
    {
        using var connection = GetConnection();
        connection.Open();

        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS WalletUsers (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Domain TEXT NOT NULL,
                Slug TEXT NOT NULL COLLATE NOCASE,
                DisplayName TEXT,
                Bio TEXT,
                AvatarUrl TEXT,
                MastodonUser TEXT,
                MastodonServer TEXT,
                PublicKeyPem TEXT NOT NULL,
                PrivateKeyPem TEXT NOT NULL,
                CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                UpdatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                UNIQUE (Domain, Slug)
            );

            CREATE TABLE IF NOT EXISTS WalletActorTombstones (
                Domain TEXT NOT NULL,
                Slug TEXT NOT NULL COLLATE NOCASE,
                DeletedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                PRIMARY KEY (Domain, Slug)
            );

            CREATE TABLE IF NOT EXISTS WalletBadges (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                WalletUserId INTEGER NOT NULL,
                NoteId TEXT NOT NULL,
                IssuerName TEXT,
                IssuerUrl TEXT,
                Title TEXT NOT NULL,
                Image TEXT,
                Description TEXT,
                IssuedOn TEXT,
                AcceptedOn TEXT,
                FingerPrint TEXT,
                IsExternal INTEGER NOT NULL DEFAULT 0,
                AcceptUrl TEXT,
                Hidden INTEGER NOT NULL DEFAULT 0,
                ReceivedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                UNIQUE (WalletUserId, NoteId),
                FOREIGN KEY (WalletUserId) REFERENCES WalletUsers(Id)
            );

            CREATE INDEX IF NOT EXISTS IX_WalletUsers_Domain_Slug ON WalletUsers(Domain, Slug);
            CREATE INDEX IF NOT EXISTS IX_WalletBadges_User ON WalletBadges(WalletUserId);

            CREATE TABLE IF NOT EXISTS WalletLinks (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                WalletUserId INTEGER NOT NULL,
                Provider TEXT,
                Url TEXT NOT NULL,
                Verified INTEGER NOT NULL DEFAULT 0,
                CreatedUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                UNIQUE (WalletUserId, Url),
                FOREIGN KEY (WalletUserId) REFERENCES WalletUsers(Id)
            );

            CREATE INDEX IF NOT EXISTS IX_WalletLinks_User ON WalletLinks(WalletUserId);

            CREATE TABLE IF NOT EXISTS WalletImportEmails (
                WalletUserId INTEGER PRIMARY KEY,
                Email TEXT NOT NULL,
                VerifiedUtc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS WalletEmailChallenges (
                WalletUserId INTEGER PRIMARY KEY,
                Email TEXT NOT NULL,
                ProtectedCode TEXT NOT NULL,
                ExpiresUtc TEXT NOT NULL,
                Attempts INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS WalletEmailSendLog (
                WalletUserId INTEGER NOT NULL,
                Email TEXT NOT NULL COLLATE NOCASE,
                SentUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_WalletEmailSendLog_Email ON WalletEmailSendLog(Email, SentUtc);
            CREATE TABLE IF NOT EXISTS WalletImportedBadges (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                WalletUserId INTEGER NOT NULL,
                CredentialId TEXT NOT NULL,
                Version TEXT NOT NULL,
                Title TEXT NOT NULL,
                Description TEXT,
                Image TEXT,
                IssuerName TEXT,
                IssuedOn TEXT,
                Hidden INTEGER NOT NULL DEFAULT 1,
                UNIQUE(WalletUserId, CredentialId)
            );
        ";
        cmd.ExecuteNonQuery();

        EnsureColumn(connection, "WalletBadges", "AcceptedOn", "TEXT");
        EnsureColumn(connection, "WalletBadges", "FingerPrint", "TEXT");
        EnsureColumn(connection, "WalletBadges", "IsExternal", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "WalletUsers", "SocialActivated", "INTEGER NOT NULL DEFAULT 0");
    }

    // ===== Users =====

    public WalletUser? GetUserBySlug(string domain, string slug)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM WalletUsers WHERE Domain = @domain AND Slug = @slug LIMIT 1";
        cmd.Parameters.AddWithValue("@domain", domain);
        cmd.Parameters.AddWithValue("@slug", slug);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadUser(reader) : null;
    }

    public WalletUser? GetUserByMastodon(string domain, string mastodonUser, string mastodonServer)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"SELECT * FROM WalletUsers
            WHERE Domain = @domain COLLATE NOCASE
              AND MastodonUser = @user
              AND MastodonServer = @server COLLATE NOCASE
            LIMIT 1";
        cmd.Parameters.AddWithValue("@domain", domain);
        cmd.Parameters.AddWithValue("@user", mastodonUser);
        cmd.Parameters.AddWithValue("@server", mastodonServer);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadUser(reader) : null;
    }

    private WalletUser? GetUserByVerifiedFediverseProfile(string domain, string username, string server)
    {
        var normalizedServer = server.Trim()
            .Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim('/');
        var normalizedUsername = username.Trim().TrimStart('@');
        var profileUrl = $"https://{normalizedServer}/@{normalizedUsername}";

        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"SELECT users.*
            FROM WalletUsers users
            INNER JOIN WalletLinks links ON links.WalletUserId = users.Id
            WHERE users.Domain = @domain COLLATE NOCASE
              AND links.Verified = 1
              AND links.Provider = 'mastodon' COLLATE NOCASE
              AND RTRIM(links.Url, '/') = @profileUrl COLLATE NOCASE
            LIMIT 1";
        cmd.Parameters.AddWithValue("@domain", domain);
        cmd.Parameters.AddWithValue("@profileUrl", profileUrl);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadUser(reader) : null;
    }

    /// <summary>
    /// Finds the wallet user for the given Mastodon identity, or creates one on first sign-in.
    /// A unique slug is derived from the Mastodon username.
    /// </summary>
    public WalletUser GetOrCreateFromMastodon(string domain, string mastodonUser, string mastodonServer,
        string? displayName, string? avatarUrl)
        => GetOrCreateFromExternalLogin(domain, mastodonUser, mastodonServer, mastodonUser, displayName, avatarUrl);

    /// <summary>
    /// Finds the wallet user for a given external-login identity (Mastodon, GitHub, LinkedIn,
    /// Google, …), or creates one on first sign-in. The identity is keyed on
    /// (<paramref name="externalId"/>, <paramref name="providerHost"/>); the URL slug is derived
    /// from <paramref name="slugSeed"/> so providers whose stable id is not human-friendly
    /// (e.g. a Google email or a LinkedIn member id) still get a readable handle.
    /// </summary>
    public WalletUser GetOrCreateFromExternalLogin(string domain, string externalId, string providerHost,
        string slugSeed, string? displayName, string? avatarUrl)
    {
        domain = domain.Trim().ToLowerInvariant();
        externalId = externalId.Trim().TrimStart('@');
        providerHost = providerHost.Trim()
            .Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim('/')
            .ToLowerInvariant();

        var existing = GetUserByMastodon(domain, externalId, providerHost)
            ?? GetUserByVerifiedFediverseProfile(domain, externalId, providerHost);
        if (existing != null)
        {
            return existing;
        }

        var slug = GenerateUniqueSlug(domain, slugSeed);
        var (publicKeyPem, privateKeyPem) = GenerateKeyPair();

        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO WalletUsers (Domain, Slug, DisplayName, AvatarUrl, MastodonUser, MastodonServer, PublicKeyPem, PrivateKeyPem)
            VALUES (@domain, @slug, @displayName, @avatarUrl, @user, @server, @publicKey, @privateKey);
            SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("@domain", domain);
        cmd.Parameters.AddWithValue("@slug", slug);
        cmd.Parameters.AddWithValue("@displayName", (object?)displayName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@avatarUrl", (object?)avatarUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@user", externalId);
        cmd.Parameters.AddWithValue("@server", providerHost);
        cmd.Parameters.AddWithValue("@publicKey", publicKeyPem);
        cmd.Parameters.AddWithValue("@privateKey", privateKeyPem);

        var id = (long)cmd.ExecuteScalar();

        return GetUserBySlug(domain, slug)!;
    }

    public void UpdateProfile(long id, string? displayName, string? bio, string? avatarUrl)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"UPDATE WalletUsers
            SET DisplayName = @displayName, Bio = @bio, AvatarUrl = @avatarUrl, UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = @id";
        cmd.Parameters.AddWithValue("@displayName", (object?)displayName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@bio", (object?)bio ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@avatarUrl", (object?)avatarUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Opts a wallet user in/out of the federated social single sign-on (GoToSocial OIDC broker).
    /// </summary>
    public void SetSocialActivated(long id, bool activated)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"UPDATE WalletUsers
            SET SocialActivated = @activated, UpdatedUtc = CURRENT_TIMESTAMP
            WHERE Id = @id";
        cmd.Parameters.AddWithValue("@activated", activated ? 1 : 0);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Returns every wallet user, optionally scoped to a single domain, newest first.</summary>
    public List<WalletUser> GetAllUsers(string? domain = null)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = string.IsNullOrWhiteSpace(domain)
            ? "SELECT * FROM WalletUsers ORDER BY CreatedUtc DESC"
            : "SELECT * FROM WalletUsers WHERE Domain = @domain ORDER BY CreatedUtc DESC";
        if (!string.IsNullOrWhiteSpace(domain))
        {
            cmd.Parameters.AddWithValue("@domain", domain);
        }

        var users = new List<WalletUser>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            users.Add(ReadUser(reader));
        }
        return users;
    }

    public WalletUser? GetUserById(long id)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM WalletUsers WHERE Id = @id LIMIT 1";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadUser(reader) : null;
    }

    /// <summary>Maps each wallet user id to its number of stored badges (for admin overviews).</summary>
    public Dictionary<long, int> GetBadgeCountsByUser()
        => GetCountsByUser("SELECT WalletUserId, COUNT(*) FROM WalletBadges GROUP BY WalletUserId");

    /// <summary>Maps each wallet user id to its number of profile links (for admin overviews).</summary>
    public Dictionary<long, int> GetLinkCountsByUser()
        => GetCountsByUser("SELECT WalletUserId, COUNT(*) FROM WalletLinks GROUP BY WalletUserId");

    private Dictionary<long, int> GetCountsByUser(string sql)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;

        var counts = new Dictionary<long, int>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            counts[Convert.ToInt64(reader.GetValue(0))] = Convert.ToInt32(reader.GetValue(1));
        }
        return counts;
    }

    /// <summary>
    /// Permanently deletes a wallet user together with all of their badges and links.
    /// Intended for administrative use only.
    /// </summary>
    public void DeleteUser(long id)
    {
        using var connection = GetConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();

        using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='SocialReplies'";
            if (Convert.ToInt64(exists.ExecuteScalar()) != 0)
            {
                BadgeFed.Social.SocialStore.AssertAccountDeletionReady(connection, transaction, id);

                using var cleanup = connection.CreateCommand();
                cleanup.Transaction = transaction;
                cleanup.CommandText = """
                    DELETE FROM SocialLikes WHERE Actor IN (SELECT Actor FROM SocialReplies WHERE OwnerId=@id)
                       OR Actor IN (SELECT 'https://' || Domain || '/@' || Slug FROM WalletUsers WHERE Id=@id);
                    DELETE FROM SocialConsent WHERE OwnerId=@id;
                    DELETE FROM SocialRequests WHERE OwnerId=@id;
                    DELETE FROM SocialOutbox WHERE OwnerId=@id;
                    """;
                cleanup.Parameters.AddWithValue("@id", id);
                cleanup.ExecuteNonQuery();
            }
        }

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "DELETE FROM WalletBadges WHERE WalletUserId = @id";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = "DELETE FROM WalletLinks WHERE WalletUserId = @id";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = """
                DELETE FROM WalletImportEmails WHERE WalletUserId = @id;
                DELETE FROM WalletEmailChallenges WHERE WalletUserId = @id;
                DELETE FROM WalletEmailSendLog WHERE WalletUserId = @id;
                DELETE FROM WalletImportedBadges WHERE WalletUserId = @id;
                """;
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                INSERT OR IGNORE INTO WalletActorTombstones(Domain, Slug)
                    SELECT Domain, Slug FROM WalletUsers WHERE Id=@id;
                DELETE FROM WalletUsers WHERE Id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public bool IsDeletedSlug(string domain, string slug)
    {
        using var connection = GetConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM WalletActorTombstones WHERE Domain=@domain AND Slug=@slug";
        command.Parameters.AddWithValue("@domain", domain);
        command.Parameters.AddWithValue("@slug", slug);
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    // ===== Badges =====

    public List<WalletBadge> GetBadges(long walletUserId, bool includeHidden = true)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = includeHidden
            ? "SELECT * FROM WalletBadges WHERE WalletUserId = @id ORDER BY ReceivedUtc DESC"
            : "SELECT * FROM WalletBadges WHERE WalletUserId = @id AND Hidden = 0 ORDER BY ReceivedUtc DESC";
        cmd.Parameters.AddWithValue("@id", walletUserId);

        var badges = new List<WalletBadge>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            badges.Add(ReadBadge(reader));
        }
        return badges;
    }

    /// <summary>Inserts a received badge, ignoring re-delivery of an already-stored NoteId.</summary>
    public void UpsertBadge(WalletBadge badge)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO WalletBadges (WalletUserId, NoteId, IssuerName, IssuerUrl, Title, Image, Description, IssuedOn, AcceptedOn, FingerPrint, IsExternal, AcceptUrl)
            VALUES (@userId, @noteId, @issuerName, @issuerUrl, @title, @image, @description, @issuedOn, @acceptedOn, @fingerPrint, @isExternal, @acceptUrl)
            ON CONFLICT(WalletUserId, NoteId) DO UPDATE SET
                IssuerName = COALESCE(excluded.IssuerName, IssuerName),
                IssuerUrl = COALESCE(excluded.IssuerUrl, IssuerUrl),
                Title = excluded.Title,
                Image = COALESCE(excluded.Image, Image),
                Description = COALESCE(excluded.Description, Description),
                IssuedOn = COALESCE(excluded.IssuedOn, IssuedOn),
                AcceptedOn = COALESCE(excluded.AcceptedOn, AcceptedOn),
                FingerPrint = COALESCE(excluded.FingerPrint, FingerPrint),
                IsExternal = MAX(IsExternal, excluded.IsExternal),
                AcceptUrl = COALESCE(excluded.AcceptUrl, AcceptUrl);";
        cmd.Parameters.AddWithValue("@userId", badge.WalletUserId);
        cmd.Parameters.AddWithValue("@noteId", badge.NoteId);
        cmd.Parameters.AddWithValue("@issuerName", (object?)badge.IssuerName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@issuerUrl", (object?)badge.IssuerUrl ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@title", badge.Title);
        cmd.Parameters.AddWithValue("@image", (object?)badge.Image ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@description", (object?)badge.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@issuedOn", (object?)badge.IssuedOn ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@acceptedOn", (object?)badge.AcceptedOn ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@fingerPrint", (object?)badge.FingerPrint ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@isExternal", badge.IsExternal ? 1 : 0);
        cmd.Parameters.AddWithValue("@acceptUrl", (object?)badge.AcceptUrl ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void SetBadgeHidden(long walletUserId, long badgeId, bool hidden)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE WalletBadges SET Hidden = @hidden WHERE Id = @id AND WalletUserId = @userId";
        cmd.Parameters.AddWithValue("@hidden", hidden ? 1 : 0);
        cmd.Parameters.AddWithValue("@id", badgeId);
        cmd.Parameters.AddWithValue("@userId", walletUserId);
        cmd.ExecuteNonQuery();
    }

    // ===== Links =====

    public List<WalletLink> GetLinks(long walletUserId)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT * FROM WalletLinks WHERE WalletUserId = @id ORDER BY Verified DESC, CreatedUtc ASC";
        cmd.Parameters.AddWithValue("@id", walletUserId);

        var links = new List<WalletLink>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            links.Add(ReadLink(reader));
        }
        return links;
    }

    /// <summary>Adds a link (defaults to unverified). Ignores duplicates for the same URL.</summary>
    public void AddLink(long walletUserId, string url, string? provider = null, bool verified = false)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO WalletLinks (WalletUserId, Provider, Url, Verified)
            VALUES (@userId, @provider, @url, @verified)
            ON CONFLICT(WalletUserId, Url) DO UPDATE SET
                Provider = COALESCE(excluded.Provider, Provider),
                Verified = MAX(Verified, excluded.Verified);";
        cmd.Parameters.AddWithValue("@userId", walletUserId);
        cmd.Parameters.AddWithValue("@provider", (object?)provider ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@url", url);
        cmd.Parameters.AddWithValue("@verified", verified ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    public void DeleteLink(long walletUserId, long linkId)
    {
        using var connection = GetConnection();
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM WalletLinks WHERE Id = @id AND WalletUserId = @userId";
        cmd.Parameters.AddWithValue("@id", linkId);
        cmd.Parameters.AddWithValue("@userId", walletUserId);
        cmd.ExecuteNonQuery();
    }

    // ===== Helpers =====

    private static void EnsureColumn(SQLiteConnection connection, string table, string column, string declaration)
    {
        using var check = connection.CreateCommand();
        check.CommandText = $"PRAGMA table_info({table})";

        var found = false;
        using (var reader = check.ExecuteReader())
        {
            while (reader.Read())
            {
                var name = reader["name"] as string;
                if (string.Equals(name, column, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }
        }

        if (found)
        {
            return;
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {declaration}";
        alter.ExecuteNonQuery();
    }

    private string GenerateUniqueSlug(string domain, string mastodonUser)
    {
        var baseSlug = SanitizeSlug(mastodonUser);
        if (string.IsNullOrEmpty(baseSlug))
        {
            baseSlug = "user";
        }

        var slug = baseSlug;
        var counter = 1;
        while (GetUserBySlug(domain, slug) != null || IsDeletedSlug(domain, slug))
        {
            slug = $"{baseSlug}{counter++}";
        }
        return slug;
    }

    private static string SanitizeSlug(string value)
    {
        var sb = new StringBuilder();
        foreach (var ch in value.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
            }
            else if (ch is '-' or '_' or '.')
            {
                sb.Append('-');
            }
        }
        return sb.ToString().Trim('-');
    }

    private static (string publicKeyPem, string privateKeyPem) GenerateKeyPair()
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = FormatPem(rsa.ExportPkcs8PrivateKey(), "PRIVATE KEY");
        var publicKeyPem = FormatPem(rsa.ExportSubjectPublicKeyInfo(), "PUBLIC KEY");
        return (publicKeyPem, privateKeyPem);
    }

    private static string FormatPem(byte[] keyBytes, string keyType)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"-----BEGIN {keyType}-----");
        var base64 = Convert.ToBase64String(keyBytes);
        for (var i = 0; i < base64.Length; i += 64)
        {
            sb.AppendLine(base64.Substring(i, Math.Min(64, base64.Length - i)));
        }
        sb.AppendLine($"-----END {keyType}-----");
        return sb.ToString();
    }

    private static WalletUser ReadUser(SQLiteDataReader reader) => new()
    {
        Id = Convert.ToInt64(reader["Id"]),
        Domain = reader["Domain"] as string ?? string.Empty,
        Slug = reader["Slug"] as string ?? string.Empty,
        DisplayName = reader["DisplayName"] as string,
        Bio = reader["Bio"] as string,
        AvatarUrl = reader["AvatarUrl"] as string,
        MastodonUser = reader["MastodonUser"] as string,
        MastodonServer = reader["MastodonServer"] as string,
        PublicKeyPem = reader["PublicKeyPem"] as string ?? string.Empty,
        PrivateKeyPem = reader["PrivateKeyPem"] as string ?? string.Empty,
        SocialActivated = HasColumn(reader, "SocialActivated") && Convert.ToInt64(reader["SocialActivated"]) != 0,
        CreatedUtc = ParseDate(reader["CreatedUtc"]),
        UpdatedUtc = ParseDate(reader["UpdatedUtc"]),
    };

    private static bool HasColumn(SQLiteDataReader reader, string name)
    {
        for (var i = 0; i < reader.FieldCount; i++)
        {
            if (string.Equals(reader.GetName(i), name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static WalletBadge ReadBadge(SQLiteDataReader reader) => new()
    {
        Id = Convert.ToInt64(reader["Id"]),
        WalletUserId = Convert.ToInt64(reader["WalletUserId"]),
        NoteId = reader["NoteId"] as string ?? string.Empty,
        IssuerName = reader["IssuerName"] as string,
        IssuerUrl = reader["IssuerUrl"] as string,
        Title = reader["Title"] as string ?? string.Empty,
        Image = reader["Image"] as string,
        Description = reader["Description"] as string,
        IssuedOn = reader["IssuedOn"] as string,
        AcceptedOn = reader["AcceptedOn"] as string,
        FingerPrint = reader["FingerPrint"] as string,
        IsExternal = Convert.ToInt64(reader["IsExternal"]) != 0,
        AcceptUrl = reader["AcceptUrl"] as string,
        Hidden = Convert.ToInt64(reader["Hidden"]) != 0,
        ReceivedUtc = ParseDate(reader["ReceivedUtc"]),
    };

    private static WalletLink ReadLink(SQLiteDataReader reader) => new()
    {
        Id = Convert.ToInt64(reader["Id"]),
        WalletUserId = Convert.ToInt64(reader["WalletUserId"]),
        Provider = reader["Provider"] as string,
        Url = reader["Url"] as string ?? string.Empty,
        Verified = Convert.ToInt64(reader["Verified"]) != 0,
        CreatedUtc = ParseDate(reader["CreatedUtc"]),
    };

    private static DateTime ParseDate(object value)
        => DateTime.TryParse(value as string, out var dt) ? dt : DateTime.UtcNow;
}