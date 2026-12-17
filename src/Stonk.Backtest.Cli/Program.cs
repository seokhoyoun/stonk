using Stonk.Backtest.Cli;

// The backtest command line. It reads minute-bar files and writes reports;
// it holds no broker code and makes no network calls.
Console.OutputEncoding = System.Text.Encoding.UTF8;
return await BacktestCommandLine.RunAsync(args, Console.Out, Console.Error);
