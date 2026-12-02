using System.Data.SQLite;
using BadgeFed.Services;
using Xunit;

namespace BadgeFed.Tests;

public class BadgeRecordMigrationTests
{
    [Fact]
    public async Task RebuildPreservesRecordsAndEnablesExternalBadgeInserts()
    {
        var path = Path.Combine(Path.GetTempPath(), $"badge-migration-{Guid.NewGuid():N}.db");
        try
        {
            using (var db = new SQLiteConnection($"Data Source={path};Version=3;"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "init.sql"));
                cmd.ExecuteNonQuery();
                var migrations = Path.Combine(Directory.GetCurrentDirectory(), "assets", "migrations");
                if (Directory.Exists(migrations))
                {
                    foreach (var file in Directory.GetFiles(migrations, "*.sql"))
                    {
                        cmd.CommandText = "INSERT OR IGNORE INTO DbMigrations (Version, Name) VALUES (@version, 'fixture')";
                        cmd.Parameters.Clear();
                        cmd.Parameters.AddWithValue("@version", Path.GetFileName(file).Split('_')[0]);
                        cmd.ExecuteNonQuery();
                    }
                    cmd.Parameters.Clear();
                }
                cmd.CommandText = """
                    ALTER TABLE BadgeRecord ADD COLUMN BoostedOn DATETIME NULL;
                    ALTER TABLE BadgeRecord ADD COLUMN RevokedAt DATETIME NULL;
                    ALTER TABLE BadgeRecord ADD COLUMN RevocationReason TEXT NULL;
                    CREATE INDEX IX_BadgeRecord_BoostedOn ON BadgeRecord(BoostedOn);
                    INSERT INTO BadgeRecord (Id, Title, IssuedBy, IssuedOn, IssuedToEmail, IssuedToName, IssuedToSubjectUri)
                    VALUES (1, 'Badge', 'issuer', CURRENT_TIMESTAMP, 'a@example.test', 'A', 'https://example.test/a');
                    """;
                cmd.ExecuteNonQuery();
            }
            var service = new DatabaseMigrationService(new LocalDbService(path));
            using (var db = new SQLiteConnection($"Data Source={path};Version=3;"))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "DELETE FROM DbMigrations WHERE Version = '2.4.0'";
                cmd.ExecuteNonQuery();
            }
            await service.ApplyMigration(new Migration
            {
                Version = "2.4.0", Name = "repair",
                Content = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "2.4.0_fix_badgerecord_badge_fk.sql"))
            });
            using var connection = new SQLiteConnection($"Data Source={path};Version=3;Foreign Keys=True;");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO BadgeRecord (Id, Title, IssuedBy, IssuedOn, IssuedToEmail, IssuedToName, IssuedToSubjectUri, IsExternal)
                VALUES (2, 'External', 'issuer', CURRENT_TIMESTAMP, 'b@example.test', 'B', 'https://example.test/b', 1);
                SELECT COUNT(*) FROM BadgeRecord;
                """;
            Assert.Equal(2L, (long)command.ExecuteScalar());
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('UpdateBadgeRecordTimestamp','IX_BadgeRecord_BoostedOn')";
            Assert.Equal(2L, (long)command.ExecuteScalar());
        }
        finally
        {
            SQLiteConnection.ClearAllPools();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            File.Delete(path);
        }
    }
}
