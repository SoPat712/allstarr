using allstarr.Core.Jobs;

namespace allstarr.Core.ListeningHistory;

public enum ListeningHistoryImportClassification
{
    Completed,
    Partial,
    Skipped
}

public sealed record ListeningHistoryImportRow(
    long Sequence,
    string SourceService,
    string SourceUserKey,
    string SourceItemKey,
    DateTimeOffset StartedAt,
    DateTimeOffset ListenedAt,
    long MillisecondsPlayed,
    long? DurationMilliseconds,
    string Title,
    string Artist,
    string? Album,
    string? ProviderTrackReference,
    string? RecordingMusicBrainzId,
    string? Client,
    string? ReasonStart,
    string? ReasonEnd,
    bool Offline,
    DateTimeOffset? OfflineAt,
    bool PrivateSession,
    ListeningHistoryImportClassification Classification,
    string ReasonCode);

public sealed record ListeningHistoryImportScan(
    string Format,
    long Rows,
    long MusicRows,
    long Completed,
    long Partial,
    long Skipped,
    long Episodes,
    long NonTrack,
    long Malformed,
    long Duplicate,
    long RowsWithoutProviderIdentity,
    int SourceUserCount,
    int EstimatedMusicBrainzLookups,
    DateTimeOffset? Earliest,
    DateTimeOffset? Latest,
    IReadOnlyDictionary<string, long> ReasonCounts);

public sealed record ListeningHistoryImportScanContext(
    DateTimeOffset Now,
    int MaximumRows = 1_000_000);

public interface IListeningHistoryImporter
{
    string Format { get; }

    /// <summary>The service or app the file comes from, as shown to people.</summary>
    string SourceName { get; }

    string Revision { get; }

    Task<ListeningHistoryImportScan?> ScanAsync(
        Stream source,
        ListeningHistoryImportScanContext context,
        Func<ListeningHistoryImportRow, CancellationToken, ValueTask>? onRow = null,
        CancellationToken cancellationToken = default);
}

public sealed class ListeningHistoryImporterRegistry(IEnumerable<IListeningHistoryImporter> importers)
{
    private readonly IListeningHistoryImporter[] _importers = importers.ToArray();

    public async Task<ListeningHistoryImportScan> ScanAsync(
        Func<Stream> openSource,
        ListeningHistoryImportScanContext context,
        Func<ListeningHistoryImportRow, CancellationToken, ValueTask>? onRow = null,
        CancellationToken cancellationToken = default)
    {
        foreach (var importer in _importers)
        {
            await using var source = openSource();
            if (!source.CanRead) throw new ArgumentException("The history import source must be readable.", nameof(openSource));
            var scan = await importer.ScanAsync(source, context, onRow, cancellationToken);
            if (scan != null) return scan;
        }
        throw new ListeningHistoryImportException(
            "history_import_format_unsupported",
            "The file does not match a supported listening-history format.");
    }

    public string SourceNameFor(string format) =>
        _importers.FirstOrDefault(importer => importer.Format == format)?.SourceName ?? "Other service";

    public string RevisionFor(string format) =>
        _importers.FirstOrDefault(importer => importer.Format == format)?.Revision ??
        throw new ListeningHistoryImportException(
            "history_import_format_unsupported",
            "The previewed listening-history format is no longer supported.");
}

public static class ListeningHistoryDuplicateWindows
{
    /// <summary>
    /// How near in time an exported play may sit to one another source brought in and still be the same play. Spotify's basic
    /// export rounds to the minute and YouTube Music's Takeout keeps no lengths. The rest have exact times, but every app
    /// starts its clock a few seconds apart.
    /// </summary>
    public static TimeSpan For(string format) => format switch
    {
        SpotifyBasicListeningHistoryImporter.FormatName => TimeSpan.FromSeconds(90),
        YouTubeMusicListeningHistoryImporter.FormatName => TimeSpan.FromSeconds(240),
        _ => TimeSpan.FromSeconds(10)
    };
}

public sealed class ListeningHistoryImportException(string code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
}

public static class ListeningHistoryImportRegistration
{
    public static IServiceCollection AddListeningHistoryImport(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(ListeningHistoryImportOptions.SectionName)
                          .Get<ListeningHistoryImportOptions>() ?? new();
        options.Validate();
        services.AddSingleton(options);
        services.AddSingleton<IListeningHistoryImporter, SpotifyListeningHistoryImporter>();
        services.AddSingleton<IListeningHistoryImporter, AppleMusicListeningHistoryImporter>();
        services.AddSingleton<IListeningHistoryImporter, LastFmListeningHistoryImporter>();
        services.AddSingleton<IListeningHistoryImporter, ListenBrainzListeningHistoryImporter>();
        services.AddSingleton<IListeningHistoryImporter, KoitoListeningHistoryImporter>();
        services.AddSingleton<IListeningHistoryImporter, MalojaListeningHistoryImporter>();
        services.AddSingleton<IListeningHistoryImporter, SpotifyBasicListeningHistoryImporter>();
        services.AddSingleton<IListeningHistoryImporter, YouTubeMusicListeningHistoryImporter>();
        services.AddSingleton<ListeningHistoryImporterRegistry>();
        services.AddSingleton<ListeningHistoryImportArtifactStore>();
        services.AddSingleton<ListeningHistoryImportService>();
        services.AddSingleton<ListeningHistoryEdits>();
        services.AddSingleton<ListeningHistoryRetentionSweeper>();
        services.AddSingleton<IDurableJobHandler, ListeningHistoryImportJobHandler>();
        services.AddSingleton<ListeningHistoryResolution>();
        services.AddSingleton<IDurableJobHandler>(provider => provider.GetRequiredService<ListeningHistoryResolution>());
        services.AddHostedService<ListeningHistoryImportCleanupService>();
        return services;
    }
}
