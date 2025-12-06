using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Voxta.Client;
using Voxta.DiscordClient;

var configuration = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json")
    .AddJsonFile("appsettings.Development.json", optional: true)
    .AddEnvironmentVariables()
    .Build();

var loggerFactory = LoggerFactory.Create(builder =>
{
    builder.SetMinimumLevel(LogLevel.Debug);
    builder.AddFilter("Discord", LogLevel.Warning);
    builder.AddFilter("System.Net.Http", LogLevel.Warning);
    builder.AddFilter("Microsoft", LogLevel.Warning);
    builder.AddFilter("Voxta.Client", LogLevel.Debug);
    builder.AddFilter("Voxta.DiscordClient", LogLevel.Debug);
    builder.AddSimpleConsole(options =>
    {
        options.IncludeScopes = false;
        options.SingleLine = true;
        options.TimestampFormat = "[HH:mm:ss] ";
    });
});

var services = new ServiceCollection();
services.AddSingleton<IConfiguration>(configuration);
services.AddSingleton(loggerFactory);
services.AddHttpClient();
services.AddLogging();

// Voxta Client SDK services
services.AddVoxtaApiClient();
services.AddTransient<VoxtaTokenProvider>();
services.AddSingleton<IDeviceAuthorization, DeviceAuthorization>();
services.AddSingleton<ITokenStorage, TokenStorage>();

// Discord Client services
services.AddOptions<DiscordOptions>()
    .Bind(configuration.GetSection("Discord"))
    .ValidateDataAnnotations();

services.AddSingleton<DiscordChatSessionFactory>();
services.AddSingleton<DiscordClientApp>();

var provider = services.BuildServiceProvider();

var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var logger = loggerFactory.CreateLogger<Program>();
logger.LogInformation("Starting Voxta Discord Client...");

var client = provider.GetRequiredService<DiscordClientApp>();
await client.RunAsync(cts.Token);
