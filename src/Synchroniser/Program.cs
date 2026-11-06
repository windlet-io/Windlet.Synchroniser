using Windlet.Synchroniser.Contracts;
using Windlet.Synchroniser.Core;
using Windlet.Synchroniser.Services;

namespace Windlet.Synchroniser;

/// <summary>
/// Windlet.Synchroniser: the projector. Every read model Windlet.Api's data reader serves is written HERE, from the
/// components' events on the event store (one projection service, one index every account shares, its own position),
/// never by the components themselves. Once a projection lands and is searchable, what changed is told on the change stream
/// (`windlet-changes`, which Windlet.Api serves as each account's BEST event stream), so a page or an agent re-reads.
/// </summary>
public class Program
{
    public static void Main(string[] args)
    {
        Console.Title = "Windlet.Synchroniser";
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "http://localhost:5185");
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options => { options.SingleLine = true; options.TimestampFormat = "yyyy-MM-dd HH:mm:ss "; });
        builder.Logging.AddShippedLogs();
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

        var settings = BuildConfig().Get<Settings>() ?? new Settings();
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton<ICertManager, CertManager>();
        builder.Services.AddSingleton<RabbitChangeStream>();
        builder.Services.AddSingleton<IChangeStream>(p => p.GetRequiredService<RabbitChangeStream>());
        builder.Services.AddHostedService(p => p.GetRequiredService<RabbitChangeStream>());
        builder.Services.AddSingleton<WorkerGrpc>();
        builder.Services.AddHostedService(p => p.GetRequiredService<WorkerGrpc>());

        var app = builder.Build();
        app.MapGet("/health", () => "OK");
        app.Services.GetRequiredService<ILogger<Program>>().LogInformation("Projecting '{Prefix}*' into {Index}; GET /health",
            settings.StreamPrefix, settings.PlatformElasticSearchIndex);
        app.Run();
    }

    /// <summary>
    /// The settings file the environment adds: the one named, else none but appsettings.json. The testbed's file (`dev`, its local
    /// defaults) is read only when asked for (the launch profile asks), never by an image started without the variable.
    /// </summary>
    internal static string EnvironmentName(string? variable) => string.IsNullOrWhiteSpace(variable) ? "Production" : variable.Trim();

    private static IConfigurationRoot BuildConfig()
    {
        var env = EnvironmentName(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"));
        return new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
            .AddJsonFile($"appsettings.{env}.json", optional: true, reloadOnChange: false)
            .AddEnvironmentVariables()
            .Build();
    }
}
