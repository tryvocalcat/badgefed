using System.Text.Json;
using ActivityPub.Testing.Cli;
using Xunit;

namespace ActivityPub.Testing.Tests;

public sealed class CliApplicationTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task GivenWarning_WhenRenderingJson_StrictModeControlsExitCode(bool strict, int expected)
    {
        using var client = new HttpClient();
        using var input = new StringReader(ActivityPubValidatorTests.Actor.Replace("\"preferredUsername\":\"alice\",", ""));
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] args = strict
            ? ["validate", "-", "--kind", "actor", "--json", "--strict"]
            : ["validate", "-", "--kind", "actor", "--json"];

        var exit = await CliApplication.RunAsync(args, client, input, output, error);

        Assert.Equal(expected, exit);
        using var report = JsonDocument.Parse(output.ToString());
        Assert.True(report.RootElement.GetProperty("isValid").GetBoolean());
        Assert.Equal("warning", report.RootElement.GetProperty("issues")[0].GetProperty("severity").GetString());
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData("check", "not-a-url")]
    [InlineData("check", "https://example.test/alice", "--max-pages", "0")]
    [InlineData("check", "https://example.test/alice", "--timeout")]
    [InlineData("check", "https://example.test/alice", "--typo")]
    [InlineData("check", "https://example.test/alice", "--json", "--json")]
    [InlineData("validate", "-")]
    public async Task GivenBadArguments_WhenRun_ReturnsUsageError(params string[] args)
    {
        using var client = new HttpClient();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await CliApplication.RunAsync(args, client, TextReader.Null, output, error);
        Assert.Equal(2, exit);
        Assert.Contains("Error:", error.ToString());
    }

    [Fact]
    public async Task GivenInvalidJson_WhenValidated_ReturnsFindingsAndFailureExitCode()
    {
        using var client = new HttpClient();
        using var input = new StringReader("{");
        using var output = new StringWriter();
        var exit = await CliApplication.RunAsync(["validate", "-", "--kind", "actor"], client, input, output, TextWriter.Null);
        Assert.Equal(1, exit);
        Assert.Contains("AP-JSON", output.ToString());
    }

    [Fact]
    public async Task GivenOnlineCommand_WhenRun_UsesSdkAndReportsSuccess()
    {
        using var handler = new ActivityPubProbeTests.DocumentHandler();
        handler.Documents["/outbox"] = ActivityPubValidatorTests.EmptyOutbox;
        using var client = new HttpClient(handler);
        using var output = new StringWriter();
        var exit = await CliApplication.RunAsync(["outbox", "https://example.test/outbox"],
            client, TextReader.Null, output, TextWriter.Null);
        Assert.Equal(0, exit);
        Assert.Contains("PASS - 1 document", output.ToString());
    }
}
