using ImageMagick;
using BadgeFed.Wallet.Models;
using BadgeFed.Services;

namespace BadgeFed.Social;

public sealed class SocialImageService(SocialStore store)
{
    public const long MaxBytes = 10 * 1024 * 1024;
    private static readonly SemaphoreSlim Processor = new(1, 1);
    private static string DirectoryPath => Path.GetFullPath(LocalDbService.GetDbPath("social-media"));

    public static string PathFor(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new SocialValidationException("Invalid image ID.");
        return Path.Combine(DirectoryPath, id + ".jpg");
    }

    public async Task<SocialImage> Upload(WalletUser user, string origin, IFormFile file,
        string description, CancellationToken token)
    {
        description = description.Trim();
        if (description.Length == 0 || description.EnumerateRunes().Count() > 1500)
            throw new SocialValidationException("Add an image description (1-1500 characters).");
        if (file.Length is <= 0 or > MaxBytes)
            throw new SocialValidationException("Images must be at most 10 MiB.");
        await Processor.WaitAsync(token);
        var id = Guid.NewGuid().ToString("N");
        var written = false;
        try
        {
            using var input = new MemoryStream();
            await file.CopyToAsync(input, token);
            if (input.Length > MaxBytes) throw new SocialValidationException("Image exceeds 10 MiB.");
            var bytes = input.ToArray();
            var format = Detect(bytes);
            using var images = new MagickImageCollection();
            images.Ping(bytes, new MagickReadSettings { Format = format, FrameCount = 2 });
            if (images.Count != 1) throw new SocialValidationException("Only static images are supported.");
            var info = images[0];
            if (info.Width > 8192 || info.Height > 8192 || (long)info.Width * info.Height > 40_000_000)
                throw new SocialValidationException("Image exceeds 8192 pixels per side or 40 megapixels.");
            images.Clear();
            images.Read(bytes, new MagickReadSettings { Format = format, FrameCount = 1 });
            var image = images[0];
            image.AutoOrient();
            image.Strip();
            image.BackgroundColor = MagickColors.White;
            image.Alpha(AlphaOption.Remove);
            image.Resize(new MagickGeometry(2048, 2048) { Greater = true });
            image.Format = MagickFormat.Jpeg;
            image.Quality = 85;
            var output = image.ToByteArray();
            if (output.Length > MaxBytes) throw new SocialValidationException("Processed image exceeds 10 MiB.");

            using var db = store.Open();
            using var transaction = db.BeginTransaction();
            using var usage = SocialStore.Command(db, transaction,
                "SELECT COALESCE(SUM(Bytes),0) FROM SocialImages WHERE Domain=@d AND OwnerId=@o",
                ("@d", user.Domain), ("@o", user.Id));
            if (Convert.ToInt64(usage.ExecuteScalar()) + output.Length > 1024L * 1024 * 1024)
                throw new SocialValidationException("Your 1 GiB image quota has been reached.");
            using var total = SocialStore.Command(db, transaction, "SELECT COALESCE(SUM(Bytes),0) FROM SocialImages");
            if (Convert.ToInt64(total.ExecuteScalar()) + output.Length > 10L * 1024 * 1024 * 1024)
                throw new SocialValidationException("The server's 10 GiB image budget has been reached.");
            Directory.CreateDirectory(DirectoryPath);
            await File.WriteAllBytesAsync(PathFor(id), output, token);
            using var insert = SocialStore.Command(db, transaction,
                "INSERT INTO SocialImages(Id,Domain,OwnerId,Description,Bytes,Created) VALUES(@id,@d,@o,@n,@b,@c)",
                ("@id", id), ("@d", user.Domain), ("@o", user.Id), ("@n", description),
                ("@b", output.Length), ("@c", DateTime.UtcNow.ToString("O")));
            insert.ExecuteNonQuery();
            transaction.Commit();
            written = true;
            return new(id, $"{origin}/social/media/{id}", description);
        }
        catch (MagickException ex)
        {
            throw new SocialValidationException("The image could not be decoded: " + ex.GetType().Name);
        }
        finally
        {
            if (!written && File.Exists(PathFor(id))) File.Delete(PathFor(id));
            Processor.Release();
        }
    }

    public static MagickFormat Detect(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff) return MagickFormat.Jpeg;
        if (bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            return MagickFormat.Png;
        if (bytes.Length >= 12 && System.Text.Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF"
            && System.Text.Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP") return MagickFormat.WebP;
        throw new SocialValidationException("Only JPEG, PNG and static WebP images are supported.");
    }

    public void Clean(long? deletingOwner = null)
    {
        using var db = store.Open();
        using var transaction = db.BeginTransaction();
        using var select = SocialStore.Command(db, transaction, """
            SELECT i.Id FROM SocialImages i LEFT JOIN SocialReplies r ON r.Id=i.AttachedTo
            WHERE (i.AttachedTo IS NULL AND i.Created<@before) OR r.Deleted=1
               OR NOT EXISTS (SELECT 1 FROM WalletUsers u WHERE u.Id=i.OwnerId)
               OR i.OwnerId=@owner
            """, ("@before", DateTime.UtcNow.AddDays(-1).ToString("O")), ("@owner", (object?)deletingOwner ?? DBNull.Value));
        var ids = new List<string>();
        using (var reader = select.ExecuteReader())
            while (reader.Read()) ids.Add(reader.GetString(0));
        foreach (var id in ids)
        {
            File.Delete(PathFor(id));
            using var delete = SocialStore.Command(db, transaction, "DELETE FROM SocialImages WHERE Id=@id", ("@id", id));
            delete.ExecuteNonQuery();
        }
        transaction.Commit();
        if (!Directory.Exists(DirectoryPath)) return;
        using var known = SocialStore.Command(db, null, "SELECT COUNT(*) FROM SocialImages WHERE Id=@id");
        var idParameter = known.Parameters.Add("@id", System.Data.DbType.String);
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, "*.jpg", SearchOption.TopDirectoryOnly))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(id, "N", out _) || File.GetLastWriteTimeUtc(path) >= DateTime.UtcNow.AddDays(-1)) continue;
            idParameter.Value = id;
            if (Convert.ToInt64(known.ExecuteScalar()) == 0) File.Delete(path);
        }
    }
}
