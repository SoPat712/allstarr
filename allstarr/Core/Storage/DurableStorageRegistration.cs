using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using allstarr.Core.ClientApiV2;

namespace allstarr.Core.Storage;

public static class DurableStorageRegistration
{
    public static IServiceCollection AddDurableStorage(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        DurableStorageState? preparedState = null,
        bool initializeOnStart = true)
    {
        var options = configuration.GetSection(StorageOptions.SectionName)
            .Get<StorageOptions>() ?? new StorageOptions();
        options.Validate();
        var dataDirectory = Path.GetFullPath(options.DataDirectory);
        foreach (var (key, relativePath) in new Dictionary<string, string>
        {
            ["Library:DownloadPath"] = "downloads",
            ["Library:KeptPath"] = "kept",
            ["Extensions:Directory"] = "extensions",
            ["Cache:MediaDirectory"] = Path.Combine("cache", "media"),
            ["Downloads:Workspace:RootPath"] = Path.Combine("cache", "download-workspaces"),
            [V2ConvertedDownloads.DirectoryKey] = Path.Combine("cache", "converted-downloads"),
            ["Intelligence:HistoryImport:RootPath"] = Path.Combine("cache", "listening-history-imports")
        })
        {
            if (string.IsNullOrWhiteSpace(configuration[key]))
                configuration[key] = Path.Combine(dataDirectory, relativePath);
        }
        services.AddSingleton(Options.Create(options));
        services.AddSingleton(options);
        if (preparedState == null) services.AddSingleton<DurableStorageState>();
        else services.AddSingleton(preparedState);
        services.AddSingleton<SqlitePragmaInterceptor>();
        services.AddSingleton<RequestTimingDbInterceptor>();
        services.AddSingleton<DurableBackupService>();
        services.AddDbContextFactory<AllstarrDbContext>((provider, builder) =>
            // Lists of IDs go to SQLite as one JSON value. EF Core 10 otherwise spreads each into a parameter per value,
            // which made queries over thousands of IDs take tenths of a second instead of milliseconds.
            builder.UseSqlite(options.ConnectionString, sqlite => sqlite
                    .CommandTimeout(options.CommandTimeoutSeconds)
                    .UseParameterizedCollectionMode(ParameterTranslationMode.Parameter))
                .AddInterceptors(provider.GetRequiredService<SqlitePragmaInterceptor>(), provider.GetRequiredService<RequestTimingDbInterceptor>()));
        services.AddSingleton<DurableStorageInitializer>();
        if (initializeOnStart) services.AddHostedService(provider => provider.GetRequiredService<DurableStorageInitializer>());
        return services;
    }
}
