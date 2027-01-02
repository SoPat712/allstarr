using allstarr.Core.Caching;
using System.Text.Json;
using allstarr.Core.ClientApi;
using allstarr.Providers.Contracts;
using allstarr.Core.Operations;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed record LibraryTrackIndexInput(
    string BackendLibraryId,
    string BackendItemId,
    string FilePath,
    string Title,
    string Artist,
    string? Album,
    string? AlbumArtist,
    long? DurationMilliseconds,
    string? DurationProvenance,
    DateTimeOffset? DurationRetrievedAt,
    string? Isrc,
    string? MusicBrainzRecordingId,
    string? MusicBrainzReleaseId,
    string? MusicBrainzArtistId,
    IReadOnlyDictionary<string, string>? ProviderTrackIds,
    Guid? CanonicalRecordingId,
    int? AcceptedDecisionVersion,
    string? CoverArtReference,
    DateTimeOffset SourceModifiedAt,
    IReadOnlyList<string>? Genres = null,
    int? Year = null,
    DateTimeOffset? AddedAt = null,
    bool? HasLyrics = null);

public sealed record IndexedLibraryTrack(
    Guid Id,
    string BackendItemId,
    string FilePath,
    string Title,
    string Artist,
    string? Album,
    string? AlbumArtist,
    long? DurationMilliseconds,
    string? DurationProvenance,
    DateTimeOffset? DurationRetrievedAt,
    string? Isrc,
    string? MusicBrainzRecordingId,
    Guid? CanonicalRecordingId,
    IReadOnlyDictionary<string, string> ProviderTrackIds,
    DateTimeOffset IndexedAt,
    DateTimeOffset SourceModifiedAt,
    long Revision);

public interface ILibraryIndexService
{
    Task<IndexedLibraryTrack?> FindByBackendItemAsync(ProtocolExecutionContext context, string backendItemId,
        CancellationToken cancellationToken = default);

    Task<IndexedLibraryTrack> UpsertAsync(
        ProtocolExecutionContext executionContext,
        LibraryTrackIndexInput input,
        CancellationToken cancellationToken = default);

    /// <summary>Indexes one of many songs. A new or changed one is added to <paramref name="unlinked"/> for <see cref="LinkAsync"/>.</summary>
    Task<IndexedLibraryTrack> UpsertAsync(ProtocolExecutionContext executionContext, LibraryTrackIndexInput input,
        ICollection<Guid> unlinked, CancellationToken cancellationToken = default) => UpsertAsync(executionContext, input, cancellationToken);

    /// <summary>Links these songs to what the services know them by, together: one at a time, a retagged library takes many minutes.</summary>
    Task LinkAsync(ProtocolExecutionContext executionContext, IReadOnlyCollection<Guid> libraryTrackIds,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>The songs of this library that a listing begun at <paramref name="listedAt"/> held count as seen again now.</summary>
    Task KeepListedAsync(ProtocolExecutionContext executionContext, string backendLibraryId, DateTimeOffset listedAt,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IndexedLibraryTrack>> ListAsync(
        ProtocolExecutionContext executionContext,
        string backendLibraryId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, string>> FindKnownRecordingTracksAsync(
        ProtocolExecutionContext context, IReadOnlyList<LibraryRecordingLookup> recordings,
        CancellationToken cancellationToken = default);

    Task<string?> ResolveKnownTrackAsync(ProtocolExecutionContext context, string publicId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The library copy each of these service songs reads as, keyed by <see cref="LibraryRecordingLookup.PublicId"/>: the
    /// one its recording names, else the one its ISRC names. A lookup's own recording is ignored; the song's id names it.
    /// </summary>
    async Task<IReadOnlyDictionary<string, string>> ResolveKnownTracksAsync(ProtocolExecutionContext context,
        IReadOnlyList<LibraryRecordingLookup> songs, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var song in songs.DistinctBy(item => item.PublicId))
            if (await ResolveKnownTrackAsync(context, song.PublicId, cancellationToken) is { } native) result[song.PublicId] = native;
        return result;
    }

    /// <summary>
    /// The recording of each of these library songs that the listener also has in another file, such as a single and its
    /// album. Such a song's id is its recording's, so a read names one copy, whichever file it was asked by.
    /// </summary>
    Task<IReadOnlyDictionary<string, Guid>> FindSharedRecordingsAsync(ProtocolExecutionContext context,
        IReadOnlyCollection<string> backendItemIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, Guid>>(new Dictionary<string, Guid>());

    Task WarmOwnershipAsync(ProtocolExecutionContext context, CancellationToken cancellationToken = default);

    /// <summary>Library songs whose title and artist hold every word of a search, best first.</summary>
    Task<LibraryWordMatch[]> FindByWordsAsync(ProtocolExecutionContext context, string query, int limit,
        CancellationToken cancellationToken = default) => Task.FromResult(Array.Empty<LibraryWordMatch>());

    /// <summary>The library albums and artist a search names together, as "evermore taylor swift" does.</summary>
    Task<LibraryNameMatch> FindNamesAsync(ProtocolExecutionContext context, string query, int limit,
        CancellationToken cancellationToken = default) => Task.FromResult(LibraryNameMatch.None);
}

public sealed partial class LibraryIndexService : ILibraryIndexService
{
    public async Task<IndexedLibraryTrack?> FindByBackendItemAsync(ProtocolExecutionContext context, string backendItemId,
        CancellationToken cancellationToken = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, cancellationToken);
        var token = cancellation.Token;
        token.ThrowIfCancellationRequested();
        if (context.Principal == null || string.IsNullOrWhiteSpace(backendItemId)) return null;
        EnsureStorageReady();
        await using var db = await _contextFactory.CreateDbContextAsync(token);
        await RequireUserAsync(db, context.Principal, token);
        var access = await _libraryAccess.ResolveAsync(context, token);
        var tracks = await LibraryTrackAccess.Query(db, context, access)
            .Where(track => track.BackendItemId == backendItemId)
            .OrderByDescending(track => track.OwnerUserId == context.Principal.UserId)
            .ThenBy(track => track.BackendLibraryId).ThenBy(track => track.Id).ToArrayAsync(token);
        if (tracks.Length == 0) return null;
        var candidates = tracks.Select(Map).ToArray();
        var first = candidates[0];
        if (candidates.Any(track => track.CanonicalRecordingId != first.CanonicalRecordingId ||
                track.ProviderTrackIds.Count != first.ProviderTrackIds.Count ||
                track.ProviderTrackIds.Any(pair => first.ProviderTrackIds.GetValueOrDefault(pair.Key) != pair.Value)))
            return null;
        return first;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IDbContextFactory<AllstarrDbContext> _contextFactory;
    private readonly DurableStorageState _storageState;
    private readonly IPlatformClock _clock;
    private readonly ITrackIdentityService _identities;
    private readonly IBackendLibraryAccessResolver _libraryAccess;
    private readonly IProviderRegistry? _registry;
    private readonly ILogger<LibraryIndexService>? _logger;
    private readonly IEffectiveProviderPolicyResolver? _effectivePolicies;
    private readonly LyricsSearchChanges? _lyricsChanges;
    private readonly IApplicationCache? _recordingCache;

    public LibraryIndexService(
        IDbContextFactory<AllstarrDbContext> contextFactory,
        DurableStorageState storageState,
        IPlatformClock clock,
        ITrackIdentityService identities,
        IBackendLibraryAccessResolver libraryAccess,
        IProviderRegistry? registry = null,
        ILogger<LibraryIndexService>? logger = null,
        IEffectiveProviderPolicyResolver? effectivePolicies = null, LyricsSearchChanges? lyricsChanges = null,
        IApplicationCache? recordingCache = null)
    {
        _contextFactory = contextFactory;
        _storageState = storageState;
        _clock = clock;
        _identities = identities;
        _libraryAccess = libraryAccess;
        _registry = registry;
        _logger = logger;
        _effectivePolicies = effectivePolicies;
        _lyricsChanges = lyricsChanges;
        _recordingCache = recordingCache;
    }

    public async Task<IndexedLibraryTrack> UpsertAsync(
        ProtocolExecutionContext executionContext,
        LibraryTrackIndexInput input,
        CancellationToken cancellationToken = default)
    {
        var unlinked = new List<Guid>();
        var track = await UpsertAsync(executionContext, input, unlinked, cancellationToken);
        if (unlinked.Count == 0) return track;
        await LinkAsync(executionContext, unlinked, cancellationToken);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return Map(await db.LibraryTracks.AsNoTracking().SingleAsync(item => item.Id == track.Id, cancellationToken));
    }

    public async Task LinkAsync(ProtocolExecutionContext executionContext, IReadOnlyCollection<Guid> libraryTrackIds,
        CancellationToken cancellationToken = default)
    {
        if (libraryTrackIds.Count == 0) return;
        await _identities.LinkLibraryTracksAsync(executionContext.RequireActor(), executionContext.CorrelationId, libraryTrackIds, cancellationToken);
        foreach (var id in libraryTrackIds) _lyricsChanges?.LibraryChanged(id);
    }

    public async Task<IndexedLibraryTrack> UpsertAsync(ProtocolExecutionContext executionContext, LibraryTrackIndexInput input,
        ICollection<Guid> unlinked, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await UpsertCoreAsync(executionContext, input, unlinked, cancellationToken);
            }
            catch (DbUpdateException exception) when (attempt < 2 &&
                (DbErrors.IsUniqueViolation(exception) || DbErrors.IsTransientConflict(exception)))
            {
                // Another scanner may have won the identity race; re-read and apply the observation.
            }
        }
    }

    public async Task KeepListedAsync(ProtocolExecutionContext executionContext, string backendLibraryId, DateTimeOffset listedAt,
        CancellationToken cancellationToken = default)
    {
        var principal = RequireScope(executionContext, backendLibraryId);
        EnsureStorageReady();
        var access = await _libraryAccess.ResolveAsync(executionContext, cancellationToken);
        if (!access.Allows(backendLibraryId)) throw new BackendLibraryAccessException(access);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        _ = await RequireUserAsync(db, principal, cancellationToken);
        var now = _clock.UtcNow;
        await LibraryTrackAccess.Query(db, executionContext, access)
            .Where(track => track.BackendLibraryId == backendLibraryId && track.IndexedAt >= listedAt &&
                (track.Protocol == "jellyfin" || track.OwnerUserId == principal.UserId))
            .ExecuteUpdateAsync(update => update.SetProperty(track => track.IndexedAt, now), cancellationToken);
    }

    private async Task<IndexedLibraryTrack> UpsertCoreAsync(
        ProtocolExecutionContext executionContext,
        LibraryTrackIndexInput input,
        ICollection<Guid> unlinked,
        CancellationToken cancellationToken)
    {
        var principal = RequireScope(executionContext, input.BackendLibraryId);
        ValidateInput(input);
        EnsureStorageReady();
        cancellationToken.ThrowIfCancellationRequested();
        var providerIds = NormalizeProviderIds(input.ProviderTrackIds);

        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        _ = await RequireUserAsync(db, principal, cancellationToken);
        var access = await _libraryAccess.ResolveAsync(executionContext, cancellationToken);
        if (!access.Allows(input.BackendLibraryId))
            throw new BackendLibraryAccessException(access);
        if (input.CanonicalRecordingId.HasValue &&
            !await db.CanonicalRecordings.AsNoTracking().AnyAsync(recording =>
                recording.Id == input.CanonicalRecordingId,
                cancellationToken))
        {
            throw new KeyNotFoundException("The canonical recording does not exist.");
        }

        var prepared = false;
        if (string.Equals(principal.BackendType, "jellyfin", StringComparison.OrdinalIgnoreCase))
        {
            prepared = await PrepareJellyfinUpsertAsync(principal.BackendInstanceId, input.BackendItemId,
                input.BackendLibraryId, input.CanonicalRecordingId, executionContext.CorrelationId, cancellationToken);
        }

        var record = await FindIndexedAsync(db, principal, input, cancellationToken);
        var now = _clock.UtcNow;
        var created = record == null;
        var previous = created ? null : TrackFingerprint(record!);
        record ??= new LibraryTrackRecord
        {
            Id = string.Equals(principal.BackendType, "jellyfin", StringComparison.OrdinalIgnoreCase)
                ? DeterministicJellyfinTrackId(principal.BackendInstanceId, input.BackendItemId)
                : Guid.CreateVersion7(),
            OwnerUserId = principal.UserId,
            BackendLibraryId = input.BackendLibraryId,
            Protocol = principal.BackendType,
            BackendInstanceId = principal.BackendInstanceId,
            BackendItemId = input.BackendItemId,
            IndexedAt = now
        };
        Fill(record, input, providerIds);
        record.FileIsrc = await LibraryFileCodes.KnownAsync(db, principal.BackendType, principal.BackendInstanceId, input.BackendItemId, cancellationToken);
        record.IndexedAt = now;
        if (created)
        {
            db.LibraryTracks.Add(record);
        }

        var enrichment = await NameRecordingAsync(db, executionContext, record, cancellationToken);
        var changed = created || previous != TrackFingerprint(record) || enrichment != "unchanged";
        if (changed)
        {
            // Other work treats this as "the song changed", and every index pass visits every song.
            record.UpdatedAt = now;
            // One song is not news: the scan's own summary event says how many were indexed. A first index of a large
            // library once wrote an Activity event per song and buried everything else.
            _logger?.LogDebug("Library index {Change} song {LibraryTrackId} (recording: {CanonicalEnrichment})",
                created ? "added" : "updated", record.Id, enrichment);
        }
        await db.SaveChangesAsync(cancellationToken);
        if (changed || prepared) unlinked.Add(record.Id);
        return Map(record);
    }

    // Jellyfin has one row per song for everybody; a Subsonic server's songs belong to the listener who indexed them.
    private static async Task<LibraryTrackRecord?> FindIndexedAsync(AllstarrDbContext db, AllstarrPrincipal principal,
        LibraryTrackIndexInput input, CancellationToken cancellationToken)
    {
        var recordQuery = db.LibraryTracks.Where(track =>
            track.BackendInstanceId == principal.BackendInstanceId &&
            track.BackendItemId == input.BackendItemId &&
            track.Protocol == principal.BackendType);
        return string.Equals(principal.BackendType, "jellyfin", StringComparison.OrdinalIgnoreCase)
            ? await recordQuery
                .OrderByDescending(track => track.BackendLibraryId == input.BackendLibraryId)
                .ThenByDescending(track => track.OwnerUserId == principal.UserId)
                .ThenBy(track => track.Id)
                .FirstOrDefaultAsync(cancellationToken)
            : await recordQuery.SingleOrDefaultAsync(track =>
                track.OwnerUserId == principal.UserId &&
                track.BackendLibraryId == input.BackendLibraryId,
                cancellationToken);
    }

    private static void Fill(LibraryTrackRecord record, LibraryTrackIndexInput input, IReadOnlyDictionary<string, string> providerIds)
    {
        record.FilePath = input.FilePath;
        record.Title = input.Title;
        record.Artist = input.Artist;
        record.Album = Clean(input.Album);
        record.AlbumArtist = Clean(input.AlbumArtist);
        record.DurationMilliseconds = input.DurationMilliseconds;
        record.DurationProvenance = input.DurationMilliseconds.HasValue ? Clean(input.DurationProvenance) : null;
        record.DurationRetrievedAt = input.DurationMilliseconds.HasValue ? input.DurationRetrievedAt : null;
        record.Isrc = Clean(input.Isrc)?.Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        record.MusicBrainzRecordingId = NormalizeGuid(input.MusicBrainzRecordingId);
        record.MusicBrainzReleaseId = NormalizeGuid(input.MusicBrainzReleaseId);
        record.MusicBrainzArtistId = NormalizeGuid(input.MusicBrainzArtistId);
        record.ProviderIdsJson = JsonSerializer.Serialize(providerIds, JsonOptions);
        record.CanonicalRecordingId = input.CanonicalRecordingId ?? record.CanonicalRecordingId;
        record.AcceptedDecisionVersion = input.AcceptedDecisionVersion ?? record.AcceptedDecisionVersion;
        record.CoverArtReference = ValidateReference(input.CoverArtReference);
        record.SourceModifiedAt = input.SourceModifiedAt;
        // Rule facts change what smart playlists hold, not which song this is, so they stay out of the fingerprint, as
        // whether it has lyrics does: filling them in on the first scan after an upgrade must not mark every song as
        // changed.
        record.Genres = input.Genres == null ? record.Genres : Genres(input.Genres);
        record.Year = input.Year is > 0 and < 10000 ? input.Year : record.Year;
        record.AddedAt = input.AddedAt ?? record.AddedAt ?? input.SourceModifiedAt;
        record.HasLyrics = input.HasLyrics ?? record.HasLyrics;
    }

    /// <summary>Gives a song tagged with a MusicBrainz recording that recording, and says what came of it.</summary>
    private async Task<string> NameRecordingAsync(AllstarrDbContext db, ProtocolExecutionContext executionContext,
        LibraryTrackRecord record, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(record.MusicBrainzRecordingId, out var mbid) || mbid == Guid.Empty ||
            record.CanonicalRecordingId.HasValue && !await db.RecordingIdentifiers.AsNoTracking().AnyAsync(
                item => item.RecordingId == record.CanonicalRecordingId &&
                    item.Kind == RecordingIdentifierKinds.MusicBrainz &&
                    item.Value == mbid.ToString("D"), cancellationToken))
            return "unchanged";
        try
        {
            var identity = await _identities.CreateRecordingAsync(
                executionContext.RequireActor(), executionContext.CorrelationId,
                record.Isrc, mbid.ToString("D"), cancellationToken);
            if (record.CanonicalRecordingId == identity.Recording.Id) return "unchanged";
            record.CanonicalRecordingId ??= identity.Recording.Id;
            return "linked";
        }
        catch (ArgumentException) { return "invalid-signals"; }
        catch (InvalidOperationException) { return "deferred"; }
    }

    internal static string TrackFingerprint(LibraryTrackRecord record) =>
        string.Join('\n',
            record.FilePath, record.Title, record.Artist, record.Album, record.AlbumArtist,
            record.DurationMilliseconds, record.Isrc ?? record.FileIsrc, record.MusicBrainzRecordingId,
            record.CanonicalRecordingId, record.ProviderIdsJson, record.SourceModifiedAt.UtcTicks,
            record.MusicBrainzReleaseId, record.MusicBrainzArtistId, record.CoverArtReference);

    public async Task<IReadOnlyList<IndexedLibraryTrack>> ListAsync(
        ProtocolExecutionContext executionContext,
        string backendLibraryId,
        CancellationToken cancellationToken = default)
    {
        _ = RequireScope(executionContext, backendLibraryId);
        EnsureStorageReady();
        var access = await _libraryAccess.ResolveAsync(executionContext, cancellationToken);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return (await LibraryTrackAccess.Query(db, executionContext, access).Where(track => track.BackendLibraryId == backendLibraryId)
                .OrderBy(track => track.Artist)
                .ThenBy(track => track.Album)
                .ThenBy(track => track.Title)
                .ToListAsync(cancellationToken))
            .Select(Map)
            .ToList();
    }

    private static Core.Identity.AllstarrPrincipal RequireScope(
        ProtocolExecutionContext executionContext,
        string backendLibraryId)
    {
        ArgumentNullException.ThrowIfNull(executionContext);
        if (executionContext.Principal == null || executionContext.Actor?.UserId == null)
        {
            throw new UnauthorizedAccessException("A linked user is required to access the library index.");
        }

        if (string.IsNullOrWhiteSpace(backendLibraryId))
        {
            throw new UnauthorizedAccessException("A backend library is required.");
        }

        return executionContext.Principal;
    }

    private static async Task<UserRecord> RequireUserAsync(
        AllstarrDbContext db,
        Core.Identity.AllstarrPrincipal principal,
        CancellationToken cancellationToken) =>
        await db.Users.SingleOrDefaultAsync(user =>
            user.Id == principal.UserId && user.Enabled &&
            user.BackendType == principal.BackendType &&
            user.BackendInstanceId == principal.BackendInstanceId &&
            user.BackendPrincipalId == principal.BackendPrincipalId,
            cancellationToken)
        ?? throw new UnauthorizedAccessException("The linked user is no longer available.");

    private static void ValidateInput(LibraryTrackIndexInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (string.IsNullOrWhiteSpace(input.BackendItemId) ||
            string.IsNullOrWhiteSpace(input.FilePath) ||
            string.IsNullOrWhiteSpace(input.Title) ||
            // An empty artist is a song with no artist tag; matching reads it as unknown.
            input.Artist is null ||
            input.DurationMilliseconds is <= 0 ||
            input.DurationMilliseconds.HasValue &&
                (string.IsNullOrWhiteSpace(input.DurationProvenance) ||
                 input.DurationRetrievedAt is null ||
                 input.DurationRetrievedAt == default) ||
            !input.DurationMilliseconds.HasValue &&
                (input.DurationProvenance != null || input.DurationRetrievedAt.HasValue) ||
            input.SourceModifiedAt == default ||
            input.AcceptedDecisionVersion is <= 0)
        {
            throw new ArgumentException("The library track input is incomplete or invalid.", nameof(input));
        }
    }

    private static IReadOnlyDictionary<string, string> NormalizeProviderIds(
        IReadOnlyDictionary<string, string>? values)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (provider, value) in values ?? new Dictionary<string, string>())
        {
            if (string.IsNullOrWhiteSpace(provider) ||
                string.IsNullOrWhiteSpace(value) ||
                provider.Length > 100 ||
                value.Length > 500 ||
                value.Contains("://", StringComparison.Ordinal) ||
                value.Contains("token=", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Provider IDs must be opaque, bounded, and secret-free.", nameof(values));
            }

            result.Add(provider.Trim().ToLowerInvariant(), value.Trim());
        }

        return result;
    }

    private static IReadOnlyDictionary<string, string> ParseProviderIds(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions)
        ?? new Dictionary<string, string>();

    private static IndexedLibraryTrack Map(LibraryTrackRecord record) => new(
        record.Id,
        record.BackendItemId,
        record.FilePath,
        record.Title,
        record.Artist,
        record.Album,
        record.AlbumArtist,
        record.DurationMilliseconds,
        record.DurationProvenance,
        record.DurationRetrievedAt,
        record.Isrc,
        record.MusicBrainzRecordingId,
        record.CanonicalRecordingId,
        ParseProviderIds(record.ProviderIdsJson),
        record.IndexedAt,
        record.SourceModifiedAt,
        record.Revision);

    private static string? Genres(IReadOnlyList<string>? values)
    {
        var names = (values ?? []).Select(Clean).OfType<string>().Select(name => name.Replace(";", ",", StringComparison.Ordinal))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var joined = string.Join("; ", names);
        if (joined.Length <= 1000) return joined.Length == 0 ? null : joined;
        var cut = joined.LastIndexOf("; ", 999, StringComparison.Ordinal);
        return cut > 0 ? joined[..cut] : joined[..1000];
    }

    private static string? NormalizeGuid(string? value) =>
        Guid.TryParse(value, out var parsed) ? parsed.ToString("D") : Clean(value);

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ValidateReference(string? value)
    {
        value = Clean(value);
        if (value != null &&
            (value.Contains("?", StringComparison.Ordinal) ||
             value.Contains("://", StringComparison.Ordinal) ||
             value.Contains("token", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("Cover art must use a stable backend or provider reference.", nameof(value));
        }

        return value;
    }

    private void EnsureStorageReady()
    {
        if (_storageState.GetSnapshot().Readiness != DurableStorageReadiness.Ready)
        {
            throw new InvalidOperationException("Durable storage is not ready.");
        }
    }
}
