using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Stonk.Worker;

/// <summary>
/// The worker's settings and services for a one-off command, built the way the
/// worker builds them (same settings files, same environment) but with nothing
/// started: no trading loop, no recorder.
/// </summary>
internal static class WorkerCommandHost
{
    public static IHost Build()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration
            .AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddStonkWorkerCore(builder.Configuration);
        return builder.Build();
    }
}
