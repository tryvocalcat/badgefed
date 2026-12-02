#:project ..\src\BadgeFed\BadgeFed.csproj
#:property PublishAot=false

using System.Data.SQLite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BadgeFed.Wallet.Core;
using BadgeFed.Wallet.Services;
using BadgeFed.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

var previousDirectory = Directory.GetCurrentDirectory();
var data = Directory.CreateTempSubdirectory("wallet-import-smoke-").FullName;
Environment.SetEnvironmentVariable("DB_DATA", data);
Directory.SetCurrentDirectory(Path.Combine(previousDirectory, "src", "BadgeFed"));
var checks = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    checks++;
}
void Reject(Action action, string message)
{
    try { action(); }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException) { checks++; return; }
    throw new Exception(message);
}
try
{
    var wallet = new WalletDbService();
    var sender = new TestEmailSender();
    var mail = new MailService(Options.Create(new EmailSettings { SenderEmail = "noreply@example.org" }), sender);
    var imports = new WalletImportService(wallet, new EphemeralDataProtectionProvider(), () => mail);
    var user = wallet.GetOrCreateFromExternalLogin("example.org", "alice", "github.com", "alice", "Alice", null);
    var other = wallet.GetOrCreateFromExternalLogin("example.org", "bob", "github.com", "bob", "Bob", null);
    const string email = "alice+imports@example.org";
    await imports.SendCodeAsync(user.Id, email);
    var code = sender.Code;
    Check(code.Length == 8, "An eight-digit code must be sent.");
    Check(imports.GetEmail(user.Id) == null, "Email must not be verified before code entry.");
    Reject(() => imports.VerifyCode(other.Id, code), "Code must be bound to the wallet.");
    Reject(() => imports.VerifyCode(user.Id, "0000000x"), "Incorrect codes must fail.");
    imports.VerifyCode(user.Id, code);
    Check(imports.GetEmail(user.Id) == email, "Correct code must verify email.");
    Reject(() => imports.VerifyCode(user.Id, code), "A code must be single use.");
    await imports.SendCodeAsync(user.Id, "replacement@example.org");
    Check(imports.GetEmail(user.Id) == email, "A pending replacement must not change the verified address.");
    Reject(() => imports.VerifyCode(user.Id, "invalid!"), "An invalid replacement code must fail.");
    Check(imports.GetEmail(user.Id) == email, "A failed replacement must preserve the verified address.");

    var ob2 = """{"type":"Assertion","id":"https://issuer.example/assertions/1","recipient":{"type":"email","hashed":false,"identity":"alice+imports@example.org"},"badge":{"name":"First","issuer":{"name":"Issuer"}}}""";
    var ob3 = """{"type":["VerifiableCredential","OpenBadgeCredential"],"id":"https://issuer.example/credentials/2","issuer":{"name":"Issuer"},"credentialSubject":{"identifier":[{"type":"IdentityObject","identityType":"emailAddress","hashed":false,"identityHash":"alice+imports@example.org"}],"achievement":{"name":"Second"}}}""";
    Check(imports.Import(user.Id, ob2), "OB2 should import.");
    Check(imports.Import(user.Id, ob3), "OB3 should import.");
    Check(!imports.Import(user.Id, ob2), "Duplicate imports must be ignored.");
    Reject(() => imports.Import(other.Id, ob2), "Import requires a verified email.");
    Reject(() => imports.Import(user.Id, ob2.Replace(email, "bob@example.org")), "Wrong recipient must be rejected.");
    Check(imports.GetBadges(user.Id, false).Count == 0, "Imports start private.");
    var imported = imports.GetBadges(user.Id);
    Check(imported.Count == 2 && wallet.GetBadges(user.Id).Count == 0, "Imports must not enter the federated badge store.");
    imports.SetHidden(other.Id, imported[0].Id, false);
    Check(imports.GetBadges(user.Id, false).Count == 0, "Another user cannot change visibility.");
    imports.SetHidden(user.Id, imported[0].Id, false);
    Check(imports.GetBadges(user.Id, false).Count == 1, "Showing a badge makes it public.");
    var html = new WalletProfileRenderer().Render(user, [], [], "https://example.org/@alice", "/logo.png", imports.GetBadges(user.Id, false));
    Check(html.Contains("Not issuer-verified") && !html.Contains(email), "Public profile must label imports without revealing email.");
    imports.RemoveBadge(other.Id, imported[0].Id);
    Check(imports.GetBadges(user.Id).Count == 2, "Another user cannot remove an import.");

    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(email + "salt"))).ToLowerInvariant();
    var hashed2 = ob2.Replace($"\"hashed\":false,\"identity\":\"{email}\"", $"\"hashed\":true,\"salt\":\"salt\",\"identity\":\"sha256${hash}\"");
    Check(ManualBadgeParser.Parse(hashed2, email).Version == "2.0", "OB2 salted hash must match.");
    var hashed3 = ob3.Replace($"\"hashed\":false,\"identityHash\":\"{email}\"", $"\"hashed\":true,\"salt\":\"salt\",\"identityHash\":\"sha256${hash}\"");
    Check(ManualBadgeParser.Parse(hashed3, email).Version == "3.0", "OB3 salted hash must match.");
    Reject(() => ManualBadgeParser.Parse(hashed3, "bob@example.org"), "Wrong hashed identity must be rejected.");
    string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    var jwt = Base64("{\"alg\":\"RS256\"}") + "." + Base64("{\"vc\":" + ob3 + "}") + ".signature";
    Check(ManualBadgeParser.Parse(jwt, email).Version == "3.0", "VC-JWT payload should import without treating its signature as verified.");
    Reject(() => ManualBadgeParser.Parse(new string('a', ManualBadgeParser.MaxBytes + 1), email), "Oversized credentials must be rejected.");

    await imports.SendCodeAsync(other.Id, "bob@example.org");
    var expiredCode = sender.Code;
    using (var connection = new SQLiteConnection($"Data Source={wallet.DbPath};Version=3;"))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE WalletEmailChallenges SET ExpiresUtc=@expired WHERE WalletUserId=@user";
        command.Parameters.AddWithValue("@expired", DateTime.UtcNow.AddSeconds(-1).ToString("O"));
        command.Parameters.AddWithValue("@user", other.Id);
        command.ExecuteNonQuery();
    }
    Reject(() => imports.VerifyCode(other.Id, expiredCode), "Expired code must fail.");
    await imports.SendCodeAsync(other.Id, "bob@example.org");
    var lastCode = sender.Code;
    for (var i = 0; i < 5; i++) Reject(() => imports.VerifyCode(other.Id, "invalid!"), "Invalid attempt must fail.");
    Reject(() => imports.VerifyCode(other.Id, lastCode), "Five failed attempts must lock the code.");
    await imports.SendCodeAsync(other.Id, "bob@example.org");
    try
    {
        await imports.SendCodeAsync(other.Id, "bob@example.org");
        throw new Exception("Email rate limit was not enforced.");
    }
    catch (InvalidOperationException) { checks++; }
    try
    {
        await imports.SendCodeAsync(user.Id, "bob@example.org");
        throw new Exception("Per-address email rate limit was not enforced across wallets.");
    }
    catch (InvalidOperationException) { checks++; }
    sender.Fail = true;
    try
    {
        await imports.SendCodeAsync(user.Id, "failure@example.org");
        throw new Exception("Email delivery failure was not surfaced.");
    }
    catch (WalletEmailDeliveryException) { checks++; }
    Reject(() => imports.VerifyCode(user.Id, sender.Code), "A failed delivery must not leave a usable code.");
    imports.RemoveEmail(user.Id);
    Check(imports.GetEmail(user.Id) == null && imports.GetBadges(user.Id).Count == 2, "Removing email keeps imports.");
    wallet.DeleteUser(user.Id);
    Check(imports.GetBadges(user.Id).Count == 0, "Account deletion removes imports.");
    Console.WriteLine($"Wallet import smoke: {checks} checks passed.");
}
finally
{
    Directory.SetCurrentDirectory(previousDirectory);
    Environment.SetEnvironmentVariable("DB_DATA", null);
    Directory.Delete(data, recursive: true);
}

sealed class TestEmailSender : IEmailSender
{
    public string Code { get; private set; } = "";
    public bool Fail { get; set; }
    public Task SendAsync(string toEmail, string subject, string body, string senderEmail, string senderName, bool isHtml = true)
    {
        Code = System.Text.RegularExpressions.Regex.Match(body, @"\b\d{8}\b").Value;
        if (Fail) throw new InvalidOperationException("Simulated delivery failure.");
        return Task.CompletedTask;
    }
}
