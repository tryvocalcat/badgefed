using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ActivityPub.Testing.Cli;

/// <summary>Hosts command parsing and rendering separately from the reusable SDK.</summary>
public static class CliApplication
{
    private const string Help = """
        ActivityPub implementation checks (.NET 10)

        aptest check <actor-url> [options]       Check actor and advertised outbox
        aptest outbox <outbox-url> [options]     Check outbox directly
        aptest validate <file|-> --kind <actor|outbox|activity> [--json] [--strict]

        Options:
          --json             Machine-readable report on stdout (no progress text)
          --strict           Also fail on recommendations and coverage warnings
          --max-pages <n>    Collection documents to inspect (default: 3, minimum: 1)
          --max-items <n>    Linked activities to fetch (default: 20, minimum: 0)
          --timeout <n>      Seconds per request, including body (default: 10)
          -h, --help         Show help

        Examples:
          aptest check https://social.example/users/alice
          aptest outbox https://social.example/users/alice/outbox --json --strict
          aptest validate actor.json --kind actor
          Get-Content actor.json -Raw | aptest validate - --kind actor --json

        Exit codes: 0 = checked requirements passed; 1 = findings; 2 = usage/file error;
                    130 = cancelled.
        Read-only GETs only. Redirects are not followed by the standalone CLI.
        Only use trusted targets: advertised links may request other hosts.
        This is a bounded compact-JSON profile, not full ActivityPub certification.
        """;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>Executes a command with injectable IO and HTTP transport.</summary>
    /// <param name="args">Command-line arguments without the executable name.</param>
    /// <param name="client">Caller-owned HTTP client.</param>
    /// <param name="input">Standard input for validate -.</param>
    /// <param name="output">Report output.</param>
    /// <param name="error">Usage, file, and cancellation errors.</param>
    /// <param name="cancellationToken">Cancels execution.</param>
    /// <returns>Documented process exit code.</returns>
    public static async Task<int> RunAsync(string[] args, HttpClient client, TextReader input,
        TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
        {
            await output.WriteLineAsync(Help);
            return 0;
        }
        try
        {
            var command = args[0];
            if (command is not ("check" or "outbox" or "validate"))
                throw new ArgumentException($"Unknown command '{command}'.");
            if (args.Length < 2 || (args[1].StartsWith('-') && args[1] != "-"))
                throw new ArgumentException($"'{command}' requires a URL or file.");
            var json = false;
            var strict = false;
            DocumentKind? kind = null;
            var options = new ProbeOptions();
            HashSet<string> seen = [];
            for (var index = 2; index < args.Length; index++)
            {
                var option = args[index];
                if (!seen.Add(option))
                    throw new ArgumentException($"Duplicate option '{option}'.");
                switch (option)
                {
                    case "--json": json = true; break;
                    case "--strict": strict = true; break;
                    case "--kind" when command == "validate":
                        kind = Value() switch
                        {
                            "actor" => DocumentKind.Actor,
                            "outbox" => DocumentKind.Outbox,
                            "activity" => DocumentKind.Activity,
                            _ => throw new ArgumentException("--kind must be actor, outbox, or activity.")
                        };
                        break;
                    case "--max-pages" when command != "validate":
                        options = options with { MaxPages = Number(1, 1000) }; break;
                    case "--max-items" when command != "validate":
                        options = options with { MaxItems = Number(0, 10000) }; break;
                    case "--timeout" when command != "validate":
                        options = options with { RequestTimeout = TimeSpan.FromSeconds(Number(1, 3600)) }; break;
                    default: throw new ArgumentException($"Unknown option '{option}' for '{command}'.");
                }
                continue;

                string Value()
                {
                    if (++index >= args.Length)
                        throw new ArgumentException($"Missing value for '{option}'.");
                    return args[index];
                }
                int Number(int min, int max)
                {
                    if (!int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                        || value < min || value > max)
                        throw new ArgumentException($"'{option}' requires an integer from {min} to {max}.");
                    return value;
                }
            }

            ValidationReport report;
            if (command == "validate")
            {
                if (kind is null)
                    throw new ArgumentException("Specify --kind actor, outbox, or activity.");
                var text = args[1] == "-"
                    ? await input.ReadToEndAsync(cancellationToken)
                    : await File.ReadAllTextAsync(args[1], cancellationToken);
                report = ActivityPubValidator.Validate(text, kind.Value);
            }
            else
            {
                if (!Uri.TryCreate(args[1], UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
                    || !string.IsNullOrEmpty(uri.UserInfo))
                    throw new ArgumentException("Use an absolute HTTP(S) URL without credentials.");
                var probe = new ActivityPubProbe(client, options);
                report = command == "check"
                    ? await probe.CheckActorAsync(uri, cancellationToken)
                    : await probe.CheckOutboxAsync(uri, cancellationToken);
            }
            if (json)
                await output.WriteLineAsync(JsonSerializer.Serialize(report, JsonOptions));
            else
            {
                foreach (var issue in report.Issues)
                    await output.WriteLineAsync($"{issue.Severity.ToString().ToUpperInvariant()} {issue.Code} {issue.Path}: {issue.Message}\n  {issue.Specification}");
                var failed = !report.IsValid || (strict && report.HasWarnings);
                await output.WriteLineAsync($"{(failed ? "FAIL" : "PASS")} - {report.DocumentsChecked} document(s) checked; {report.Issues.Count} finding(s).");
            }
            return !report.IsValid || (strict && report.HasWarnings) ? 1 : 0;
        }
        catch (ArgumentException exception)
        {
            await error.WriteLineAsync($"Error: {exception.Message}\nRun aptest --help for usage.");
            return 2;
        }
        catch (IOException exception)
        {
            await error.WriteLineAsync($"File error: {exception.Message}");
            return 2;
        }
        catch (UnauthorizedAccessException exception)
        {
            await error.WriteLineAsync($"File access error: {exception.Message}");
            return 2;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Cancelled.");
            return 130;
        }
    }
}
