using System.Data.SQLite;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using BadgeFed.Wallet.Core;
using BadgeFed.Wallet.Models;
using BadgeFed.Services;
using Microsoft.AspNetCore.DataProtection;

namespace BadgeFed.Wallet.Services;

public sealed class WalletImportService
{
    private readonly string _connectionString;
    private readonly IDataProtector _protector;
    private readonly Func<MailService> _mail;

    public WalletImportService(WalletDbService wallet, IDataProtectionProvider protection, Func<MailService> mail)
    {
        _connectionString = $"Data Source={wallet.DbPath};Version=3;";
        _protector = protection.CreateProtector("CommunityCredentials.Wallet.EmailVerification.v1");
        _mail = mail;
    }

    private SQLiteConnection Open()
    {
        var connection = new SQLiteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public string? GetEmail(long userId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Email FROM WalletImportEmails WHERE WalletUserId=@user";
        command.Parameters.AddWithValue("@user", userId);
        return command.ExecuteScalar() as string;
    }

    public async Task SendCodeAsync(long userId, string input)
    {
        var email = input.Trim();
        if (email.Length > 254 || !MailAddress.TryCreate(email, out var address) ||
            !string.Equals(address.Address, email, StringComparison.Ordinal))
            throw new ArgumentException("Enter a valid email address.");

        var now = DateTime.UtcNow;
        var code = RandomNumberGenerator.GetInt32(0, 100000000).ToString("D8");
        var protectedCode = _protector.Protect(code);
        using (var connection = Open())
        using (var transaction = connection.BeginTransaction())
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM WalletEmailSendLog WHERE SentUtc < @cutoff;
                SELECT COUNT(*) FROM WalletEmailSendLog
                WHERE (WalletUserId=@user OR Email=@email COLLATE NOCASE) AND SentUtc >= @cutoff;
                """;
            command.Parameters.AddWithValue("@cutoff", now.AddMinutes(-15).ToString("O"));
            command.Parameters.AddWithValue("@user", userId);
            command.Parameters.AddWithValue("@email", email);
            if (Convert.ToInt64(command.ExecuteScalar()) >= 3)
                throw new InvalidOperationException("Too many verification emails. Please try again in 15 minutes.");
            command.CommandText = """
                INSERT INTO WalletEmailSendLog(WalletUserId, Email, SentUtc) VALUES(@user,@email,@now);
                INSERT INTO WalletEmailChallenges(WalletUserId,Email,ProtectedCode,ExpiresUtc,Attempts)
                VALUES(@user,@email,@code,@expires,0)
                ON CONFLICT(WalletUserId) DO UPDATE SET Email=excluded.Email, ProtectedCode=excluded.ProtectedCode,
                    ExpiresUtc=excluded.ExpiresUtc, Attempts=0;
                """;
            command.Parameters.AddWithValue("@now", now.ToString("O"));
            command.Parameters.AddWithValue("@expires", now.AddMinutes(10).ToString("O"));
            command.Parameters.AddWithValue("@code", protectedCode);
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        try
        {
            await _mail().SendEmailAsync(email, "Verify your wallet import email",
                $"Your verification code is {code}. It expires in 10 minutes. If you did not request it, ignore this email.",
                isHtml: false);
        }
        catch (Exception ex)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM WalletEmailChallenges WHERE WalletUserId=@user AND ProtectedCode=@code";
            command.Parameters.AddWithValue("@user", userId);
            command.Parameters.AddWithValue("@code", protectedCode);
            command.ExecuteNonQuery();
            throw new WalletEmailDeliveryException("Unable to send the verification email.", ex);
        }

    }

    public void VerifyCode(long userId, string code)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Email,ProtectedCode,ExpiresUtc,Attempts FROM WalletEmailChallenges WHERE WalletUserId=@user";
        command.Parameters.AddWithValue("@user", userId);
        string email, protectedCode, expires;
        int attempts;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) throw new InvalidOperationException("Request a new verification code.");
            email = reader.GetString(0);
            protectedCode = reader.GetString(1);
            expires = reader.GetString(2);
            attempts = reader.GetInt32(3);
        }
        if (!DateTime.TryParse(expires, null, System.Globalization.DateTimeStyles.RoundtripKind, out var expiry) ||
            expiry <= DateTime.UtcNow || attempts >= 5)
            throw new InvalidOperationException("The code has expired or reached its attempt limit. Request a new code.");
        var expected = _protector.Unprotect(protectedCode);
        var valid = code.Length == 8 && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(code), Encoding.UTF8.GetBytes(expected));
        if (!valid)
        {
            command.CommandText = "UPDATE WalletEmailChallenges SET Attempts=Attempts+1 WHERE WalletUserId=@user";
            command.ExecuteNonQuery();
            transaction.Commit();
            throw new ArgumentException("Incorrect code. After five attempts, request a new code.");
        }
        command.CommandText = """
            INSERT INTO WalletImportEmails(WalletUserId,Email,VerifiedUtc) VALUES(@user,@email,@now)
            ON CONFLICT(WalletUserId) DO UPDATE SET Email=excluded.Email, VerifiedUtc=excluded.VerifiedUtc;
            DELETE FROM WalletEmailChallenges WHERE WalletUserId=@user;
            """;
        command.Parameters.AddWithValue("@email", email);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void RemoveEmail(long userId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM WalletImportEmails WHERE WalletUserId=@user; DELETE FROM WalletEmailChallenges WHERE WalletUserId=@user;";
        command.Parameters.AddWithValue("@user", userId);
        command.ExecuteNonQuery();
    }

    public bool Import(long userId, string json)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Email FROM WalletImportEmails WHERE WalletUserId=@user";
        command.Parameters.AddWithValue("@user", userId);
        var email = command.ExecuteScalar() as string
            ?? throw new InvalidOperationException("Verify an email before importing a badge.");
        var badge = ManualBadgeParser.Parse(json, email);
        command.CommandText = """
            INSERT OR IGNORE INTO WalletImportedBadges
                (WalletUserId,CredentialId,Version,Title,Description,Image,IssuerName,IssuedOn)
            VALUES(@user,@credential,@version,@title,@description,@image,@issuer,@issued);
            """;
        command.Parameters.AddWithValue("@credential", badge.CredentialId);
        command.Parameters.AddWithValue("@version", badge.Version);
        command.Parameters.AddWithValue("@title", badge.Title);
        command.Parameters.AddWithValue("@description", (object?)badge.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("@image", (object?)badge.Image ?? DBNull.Value);
        command.Parameters.AddWithValue("@issuer", (object?)badge.IssuerName ?? DBNull.Value);
        command.Parameters.AddWithValue("@issued", (object?)badge.IssuedOn ?? DBNull.Value);
        var inserted = command.ExecuteNonQuery() != 0;
        transaction.Commit();
        return inserted;
    }

    public List<ImportedWalletBadge> GetBadges(long userId, bool includeHidden = true)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,CredentialId,Version,Title,Description,Image,IssuerName,IssuedOn,Hidden FROM WalletImportedBadges WHERE WalletUserId=@user" +
            (includeHidden ? "" : " AND Hidden=0") + " ORDER BY Id DESC";
        command.Parameters.AddWithValue("@user", userId);
        using var reader = command.ExecuteReader();
        var badges = new List<ImportedWalletBadge>();
        string? Value(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
        while (reader.Read())
            badges.Add(new ImportedWalletBadge(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), Value(4), Value(5), Value(6), Value(7), reader.GetInt64(8) != 0));
        return badges;
    }

    public void SetHidden(long userId, long badgeId, bool hidden)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE WalletImportedBadges SET Hidden=@hidden WHERE WalletUserId=@user AND Id=@id";
        command.Parameters.AddWithValue("@user", userId);
        command.Parameters.AddWithValue("@id", badgeId);
        command.Parameters.AddWithValue("@hidden", hidden ? 1 : 0);
        command.ExecuteNonQuery();
    }

    public void RemoveBadge(long userId, long badgeId)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM WalletImportedBadges WHERE WalletUserId=@user AND Id=@id";
        command.Parameters.AddWithValue("@user", userId);
        command.Parameters.AddWithValue("@id", badgeId);
        command.ExecuteNonQuery();
    }
}

public sealed class WalletEmailDeliveryException(string message, Exception innerException)
    : Exception(message, innerException);
