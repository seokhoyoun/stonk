using Stonk.Backtest.Cli;

// The research tool (stonk-research): the backtest commands unchanged, plus
// "sync" and "recipe verify". It holds no broker code. The only network call is
// the optional newer-release check (docs/release.md).
Console.OutputEncoding = System.Text.Encoding.UTF8;
using var cancel = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cancel.Cancel();
};
return await ResearchCommandLine.RunAsync(
    args,
    Console.Out,
    Console.Error,
    new ResearchEnvironment { UpdateChecker = new GitHubUpdateChecker() },
    cancel.Token);
