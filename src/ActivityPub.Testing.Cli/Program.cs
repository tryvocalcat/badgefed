using ActivityPub.Testing.Cli;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, args) =>
{
    args.Cancel = true;
    cancellation.Cancel();
};
using var handler = new HttpClientHandler { AllowAutoRedirect = false };
using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
return await CliApplication.RunAsync(args, client, Console.In, Console.Out, Console.Error, cancellation.Token);
