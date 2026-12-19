using Stonk.Backtest.Cli;

// The research tool (stonk-research): the backtest commands unchanged, plus
// "sync" and "recipe verify". It holds no broker code. Its outside calls are the
// optional newer-release check (docs/release.md) and mf-history fetch; all of them
// go through the proxy in HTTPS_PROXY / HTTP_PROXY / ALL_PROXY when one is set.
Console.OutputEncoding = System.Text.Encoding.UTF8;
try
{
    OutboundProxy.FromEnvironment(Environment.GetEnvironmentVariable).Install();
}
catch (OutboundProxyException ex)
{
    Console.Error.WriteLine("프록시 설정 오류: " + ex.Message);
    return 2;
}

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
