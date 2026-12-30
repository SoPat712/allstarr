using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace allstarr.Tests;

/// <summary>The application as it starts, for tests that read what it registers and send no request.</summary>
internal sealed class RegistryHost : WebApplicationFactory<Program>
{
    private readonly SqliteTestDatabase _database =
        Task.Run(() => SqliteTestDatabase.CreateConfiguredBackendAsync("Jellyfin")).GetAwaiter().GetResult();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var data = _database.StorageOptions.DataDirectory;
        builder.UseTestSettings(data, "Jellyfin");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Extensions:Directory"] = Path.Combine(data, "extensions"),
                ["Cache:GenreDirectory"] = Path.Combine(data, "genres")
            }));
        builder.ConfigureServices(services =>
        {
            services.AddSingleton<IStartupFilter, TestRateLimiterCleanup>();
            services.RemoveAll<IHostedService>();
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        // The factory can dispose more than once; the database folder goes with the first.
        if (!disposing || !Directory.Exists(_database.StorageOptions.DataDirectory)) return;
        _database.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
