using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using allstarr.Providers.Contracts;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using allstarr.Core.Settings;
using allstarr.Core.Protocols;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public enum TrackIdentityLinkStatus
{
    Created,
    AlreadyLinked,
    Conflict
}

public enum TrackIdentityTranslationStatus
{
    Translated,
    SourceNotLinked,
    TargetNotLinked
}

public sealed record CanonicalRecordingIdentity(
    Guid Id,
    Guid CreatedByUserId,
    string? Isrc,
    string? MusicBrainzRecordingId,
    long Revision)
{
    public string PublicId { get; init; } = string.Empty;
    public long? DurationMilliseconds { get; init; }
}

public sealed record CanonicalRecordingCreationResult(
    CanonicalRecordingIdentity Recording,
    bool Created);

public sealed record TrackIdentityLinkRequest(
    Guid CanonicalRecordingId,
    ProviderExternalResourceId ExternalId,
    ProviderIdentityScope Scope,
    ProviderIdentityVerification Verification,
    string VerificationMethod,
    int DecisionVersion);

public sealed record TrackIdentityLinkResult(
    TrackIdentityLinkStatus Status,
    Guid CanonicalRecordingId,
    Guid? LinkId,
    Guid? ConflictingCanonicalRecordingId);

public sealed record TrackIdentityResolution(
    Guid CanonicalRecordingId,
    Guid LinkId,
    ProviderExternalResourceId ExternalId,
    ProviderIdentityScope Scope,
    Guid? ProviderAccountId,
    ProviderIdentityVerification Verification,
    string VerificationMethod,
    int DecisionVersion)
{
    public string? PublicId { get; init; }
}

public sealed record ProviderTrackIdentityTarget
{
    public ProviderTrackIdentityTarget(
        string providerId,
        ProviderResourceKind resourceKind = ProviderResourceKind.Track,
        string? catalog = null)
    {
        ProviderId = ProviderContractValidation.ProviderId(providerId, nameof(providerId));
        if (!Enum.IsDefined(resourceKind) || resourceKind == ProviderResourceKind.Unknown)
        {
            throw new ArgumentOutOfRangeException(nameof(resourceKind));
        }

        ResourceKind = resourceKind;
        Catalog = catalog == null
            ? null
            : ProviderContractValidation.Catalog(catalog, nameof(catalog));
    }

    public string ProviderId { get; }

    public ProviderResourceKind ResourceKind { get; }

    public string? Catalog { get; }
}

public sealed record TrackIdentityTranslationResult(
    TrackIdentityTranslationStatus Status,
    Guid? CanonicalRecordingId,
    TrackIdentityResolution? Source,
    TrackIdentityResolution? Target);

public sealed record TrackIdentityLookup(
    ProviderExecutionContext Context,
    ProviderExternalResourceId ExternalId);

public sealed record LibraryRecordingLinkResult(int Scanned, int Linked, int Conflicts);

public interface ITrackIdentityService
{
    Task<LibraryRecordingLinkResult> LinkLibraryRecordingsAsync(ProviderActorContext actor, string correlationId,
        Guid? recordingId = null, Guid? libraryTrackId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new LibraryRecordingLinkResult(0, 0, 0));

    /// <summary>Links these recordings to the library songs they are, all in one pass.</summary>
    Task<LibraryRecordingLinkResult> LinkLibraryRecordingsAsync(ProviderActorContext actor, string correlationId,
        IReadOnlyCollection<Guid> recordingIds, CancellationToken cancellationToken = default) =>
        Task.FromResult(new LibraryRecordingLinkResult(0, 0, 0));

    /// <summary>Links library songs that are new or have new tags to the recordings the services know them by.</summary>
    Task<LibraryRecordingLinkResult> LinkLibraryTracksAsync(ProviderActorContext actor, string correlationId,
        IReadOnlyCollection<Guid> libraryTrackIds, CancellationToken cancellationToken = default) =>
        Task.FromResult(new LibraryRecordingLinkResult(0, 0, 0));

    Task<IReadOnlyList<allstarr.Models.Domain.Song>> GetStoredSongsAsync(
        ProviderActorContext actor, string publicId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<allstarr.Models.Domain.Song>>([]);

    /// <summary>
    /// The stored songs carrying these ISRCs, each under its public ID, as every source the listener may use describes
    /// it. A code alone proves nothing (services mislabel some), so callers compare the songs themselves.
    /// </summary>
    Task<ILookup<string, allstarr.Models.Domain.Song>> GetStoredSongsByIsrcAsync(ProviderActorContext actor,
        IReadOnlyCollection<string> isrcs, CancellationToken cancellationToken = default) =>
        Task.FromResult(Array.Empty<allstarr.Models.Domain.Song>().ToLookup(song => song.Isrc!, StringComparer.Ordinal));

    Task<Uri?> GetStoredArtworkUriAsync(ProviderExternalResourceId resource,
        CancellationToken cancellationToken = default) => Task.FromResult<Uri?>(null);

    /// <summary>
    /// The recordings of those songs that remembering again would leave as they are: the source is linked, and the
    /// recording already has an ISRC when the song comes with one. Songs left out still have something to learn.
    /// </summary>
    Task<IReadOnlyDictionary<ProviderExternalResourceId, Guid>> GetRememberedSourcesAsync(ProviderExecutionContext execution,
        IReadOnlyCollection<(ProviderExternalResourceId Track, string? Isrc)> songs, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<ProviderExternalResourceId, Guid>>(new Dictionary<ProviderExternalResourceId, Guid>());

    Task<string?> GetStoredMetadataAsync(ProviderActorContext actor, ProviderExternalResourceId resource,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    Task<CanonicalRecordingCreationResult> CreateRecordingAsync(
        ProviderActorContext actor,
        string correlationId,
        string? isrc = null,
        string? musicBrainzRecordingId = null,
        CancellationToken cancellationToken = default);

    Task<CanonicalRecordingCreationResult> CreateRecordingAsync(
        ProviderActorContext actor, string correlationId, string? isrc, string? musicBrainzRecordingId,
        string publicId, CancellationToken cancellationToken = default);

    Task<CanonicalRecordingIdentity?> ResolveRecordingAsync(
        ProviderActorContext actor, string publicId, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, CanonicalRecordingIdentity?>> ResolveRecordingsAsync(
        ProviderActorContext actor, IReadOnlyCollection<string> publicIds,
        CancellationToken cancellationToken = default);

    Task<TrackIdentityResolution?> ResolveTargetAsync(
        ProviderExecutionContext executionContext, Guid recordingId, ProviderTrackIdentityTarget target,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The sources that hold any link, usable or not, for each of these recordings. A recording that is unknown or was
    /// merged into another is left out, since it says nothing about the one that took its place.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>> FindLinkedProvidersAsync(IReadOnlyCollection<Guid> recordings,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlySet<string>>>(new Dictionary<Guid, IReadOnlySet<string>>());

    Task<ProviderRecordingAvailabilityRequest?> GetRecordingAvailabilityAsync(
        ProviderExecutionContext context, string publicId, CancellationToken cancellationToken = default) =>
        Task.FromResult<ProviderRecordingAvailabilityRequest?>(null);

    Task<CanonicalRecordingIdentity> MergeRecordingsAsync(
        ProviderActorContext actor, Guid firstId, Guid secondId, string correlationId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Merges recordings that share one ISRC into the kept one in a single step and records the ISRC on it. With no
    /// recordings to merge it only records the ISRC, when no other recording carries it.
    /// </summary>
    Task<CanonicalRecordingIdentity> MergeRecordingsByIsrcAsync(ProviderActorContext actor, string isrc, Guid keepId,
        IReadOnlyCollection<Guid> mergedIds, string correlationId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Merging recordings by ISRC is not available.");

    Task<Guid> RememberSourceAsync(ProviderExecutionContext context, ProviderExternalResourceId externalId,
        string publicId, ProviderIdentityScope scope, string? isrc = null, CancellationToken cancellationToken = default);

    Task RememberPlaybackMetadataAsync(ProviderExecutionContext context, ProviderExternalResourceId track,
        allstarr.Models.Domain.Song song, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <summary>Remembers a source together with what it says about the song, for a caller that has it at hand.</summary>
    async Task<Guid> RememberSongAsync(ProviderExecutionContext context, ProviderExternalResourceId externalId, string publicId,
        ProviderIdentityScope scope, string? isrc, allstarr.Models.Domain.Song song, CancellationToken cancellationToken = default)
    {
        var recording = await RememberSourceAsync(context, externalId, publicId, scope, isrc, cancellationToken);
        await RememberPlaybackMetadataAsync(context, externalId, song, cancellationToken);
        return recording;
    }

    Task<CanonicalRecordingIdentity> EnrichRecordingAsync(ProviderActorContext actor, Guid recordingId,
        string expectedIsrc, string musicBrainzId, IReadOnlyCollection<string> isrcs, string correlationId,
        CancellationToken cancellationToken = default);

    Task<int> AddExactAliasesAsync(ProviderExecutionContext context, ProviderExternalResourceId source,
        IReadOnlyList<ProviderExternalResourceId> aliases, string verificationMethod = "odesli-link",
        CancellationToken cancellationToken = default);

    Task<TrackIdentityLinkResult> LinkAsync(
        ProviderExecutionContext executionContext,
        TrackIdentityLinkRequest request,
        CancellationToken cancellationToken = default);

    Task<TrackIdentityResolution?> ResolveAsync(
        ProviderExecutionContext executionContext,
        ProviderExternalResourceId externalId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TrackIdentityResolution?>> ResolveManyAsync(
        IReadOnlyList<TrackIdentityLookup> lookups,
        CancellationToken cancellationToken = default);

    Task<TrackIdentityTranslationResult> TranslateAsync(
        ProviderExecutionContext sourceContext,
        ProviderExternalResourceId sourceId,
        ProviderExecutionContext targetContext,
        ProviderTrackIdentityTarget target,
        CancellationToken cancellationToken = default);
}

public sealed partial class TrackIdentityService : ITrackIdentityService, ITrackMediaFactsStore, IChosenCopies
{
    private const string DefaultCatalog = "default";
    private static readonly Regex IsrcPattern = new(
        "^[A-Z]{2}[A-Z0-9]{3}[0-9]{7}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly IDbContextFactory<AllstarrDbContext> _contextFactory;
    private readonly DurableStorageState _storageState;
    private readonly IPlatformClock _clock;
    private readonly IProviderRegistry? _registry;
    private readonly IEffectiveProviderPolicyResolver? _providerPolicies;
    private readonly IBackendLibraryAccessResolver? _libraryAccess;
    private readonly allstarr.Core.ClientApiV2.V2EventStream? _nativeEvents;
    private readonly ILogger<TrackIdentityService>? _logger;

    public TrackIdentityService(
        IDbContextFactory<AllstarrDbContext> contextFactory,
        DurableStorageState storageState,
        IPlatformClock clock,
        IProviderRegistry? registry = null,
        IEffectiveProviderPolicyResolver? providerPolicies = null,
        IBackendLibraryAccessResolver? libraryAccess = null,
        allstarr.Core.ClientApiV2.V2EventStream? nativeEvents = null,
        ILogger<TrackIdentityService>? logger = null)
    {
        _contextFactory = contextFactory;
        _storageState = storageState;
        _clock = clock;
        _registry = registry;
        _providerPolicies = providerPolicies;
        _libraryAccess = libraryAccess;
        _nativeEvents = nativeEvents;
        _logger = logger;
    }

    // A recording created or given another identifier happens once per song: during a library index, for every song
    // with an ISRC or MusicBrainz id. It is no Activity event (the index writes one summary per scan); the debug log
    // keeps it. Merges and links, which change what a song plays as, stay in the audit.
    private void NoteRecordingBookkeeping(bool created, Guid recordingId, string correlationId) =>
        _logger?.LogDebug("Recording {RecordingId} {Change} ({CorrelationId})", recordingId,
            created ? "created" : "given another identifier", correlationId);

    private async Task<bool> CanAutomaticallyLinkAsync(ProviderActorContext actor, string providerId,
        CancellationToken cancellationToken)
    {
        if (_registry?.TryGet(providerId, out var descriptor) == true &&
            _providerPolicies == null && descriptor!.DefaultUseMode != ProviderUseMode.Automatic) return false;
        if (_providerPolicies == null) return true;
        var policy = actor.EffectiveUserId is { } userId
            ? await _providerPolicies.ResolveForUserAsync(userId, cancellationToken)
            : await _providerPolicies.ResolveAsync(cancellationToken);
        return policy.IsAutomatic(providerId);
    }

    public Task<CanonicalRecordingCreationResult> CreateRecordingAsync(
        ProviderActorContext actor,
        string correlationId,
        string? isrc = null,
        string? musicBrainzRecordingId = null,
        CancellationToken cancellationToken = default) =>
        CreateRecordingCoreAsync(actor, correlationId, isrc, musicBrainzRecordingId, null, cancellationToken);

    public Task<CanonicalRecordingCreationResult> CreateRecordingAsync(
        ProviderActorContext actor,
        string correlationId,
        string? isrc,
        string? musicBrainzRecordingId,
        string publicId,
        CancellationToken cancellationToken = default) =>
        CreateRecordingCoreAsync(actor, correlationId, isrc, musicBrainzRecordingId,
            ValidatePublicId(publicId), cancellationToken);

    private async Task<CanonicalRecordingCreationResult> CreateRecordingCoreAsync(
        ProviderActorContext actor, string correlationId, string? isrc, string? musicBrainzRecordingId,
        string? publicId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        EnsureStorageReady();
        cancellationToken.ThrowIfCancellationRequested();
        correlationId = ProviderContractValidation.RequiredText(
            correlationId,
            nameof(correlationId),
            100);
        var normalizedIsrc = NormalizeIsrc(isrc);
        var normalizedMusicBrainzId = NormalizeMusicBrainzRecordingId(musicBrainzRecordingId);
        var userId = actor.UserId ?? throw new UnauthorizedAccessException(
            "Creating a canonical recording requires a user actor.");

        for (var attempt = 0; ; attempt++)
        {
            await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
            await ValidateActorAsync(context, actor, cancellationToken);
            var record = await FindCanonicalByExactSignalsAsync(
                context,
                normalizedIsrc,
                normalizedMusicBrainzId,
                cancellationToken);
            if (publicId != null)
            {
                var previous = await FindRecordingByPublicIdAsync(context, actor, publicId, cancellationToken);
                if (record != null && previous != null && record.Id != previous.Id)
                    throw new InvalidOperationException("The requested ID and exact signals identify different recordings.");
                record ??= previous;
            }
            var created = record == null;
            var now = _clock.UtcNow;
            if (record == null)
            {
                record = new CanonicalRecordingRecord
                {
                    Id = Guid.CreateVersion7(),
                    CreatedByUserId = userId,
                    IsProvisional = normalizedMusicBrainzId == null,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                record.PublicId = publicId ?? CanonicalCatalogKeys.DefaultPublicId(record.Id);
                context.CanonicalRecordings.Add(record);
            }
            EnsureSignalsCompatible(record, normalizedIsrc, normalizedMusicBrainzId);
            var enriched = AttachIdentifier(context, record, RecordingIdentifierKinds.Isrc, normalizedIsrc, "create", now) |
                           AttachIdentifier(context, record, RecordingIdentifierKinds.MusicBrainz, normalizedMusicBrainzId, "create", now);
            if (enriched)
            {
                record.IsProvisional = Identifier(record, RecordingIdentifierKinds.MusicBrainz) == null;
                record.UpdatedAt = now;
                if (!created) record.Revision++;
            }
            if (created || enriched) NoteRecordingBookkeeping(created, record.Id, correlationId);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException error) when (attempt < 2 && IsConcurrentRecordingWrite(error))
            {
                continue;
            }
            return new CanonicalRecordingCreationResult(ToIdentity(record), created);
        }
    }

    private static bool IsConcurrentRecordingWrite(DbUpdateException error) =>
        error is DbUpdateConcurrencyException || DbErrors.IsUniqueViolation(error);

    public async Task<TrackIdentityLinkResult> LinkAsync(
        ProviderExecutionContext executionContext,
        TrackIdentityLinkRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executionContext);
        ArgumentNullException.ThrowIfNull(request);
        EnsureStorageReady();
        ValidateLinkRequest(executionContext, request);
        ThrowIfUnavailable(executionContext, cancellationToken);

        if (!await CanAutomaticallyLinkAsync(executionContext.Actor, request.ExternalId.ProviderId, cancellationToken))
            throw new InvalidOperationException("This source does not participate in canonical identity linking.");

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await using var availabilityTransaction = request.VerificationMethod == "availability"
            ? await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken) : null;
        var account = await ValidateExecutionContextAsync(
            context,
            executionContext,
            cancellationToken);
        var recording = await FindSurvivorAsync(context, request.CanonicalRecordingId, cancellationToken)
            ?? throw new KeyNotFoundException("The canonical recording does not exist.");
        request = request with { CanonicalRecordingId = recording.Id };

        var scopeAccountId = request.Scope == ProviderIdentityScope.Account
            ? account!.Id
            : (Guid?)null;
        var key = ExactKey(request.ExternalId);
        if (availabilityTransaction != null)
        {
            var links = await context.ProviderTrackIdentities.AsNoTracking().Where(item =>
                item.CanonicalRecordingId == recording.Id && item.ResourceKind == ProviderResourceKind.Track &&
                (item.Scope == ProviderIdentityScope.Catalog || account != null && item.ProviderAccountId == account.Id))
                .ToArrayAsync(cancellationToken);
            if (await HasAvailabilityAuthorityConflictAsync(context, links, executionContext.Actor.EffectiveUserId, cancellationToken) ||
                links.Any(item => item.ProviderId == request.ExternalId.ProviderId && item.CatalogNamespace == key.Catalog &&
                    item.ExternalId != request.ExternalId.Value))
                return new(TrackIdentityLinkStatus.Conflict, recording.Id, null, null);
        }
        var existing = await FindExactLinkAsync(
            context,
            key,
            request.Scope,
            scopeAccountId,
            tracking: true,
            cancellationToken);
        if (existing != null)
        {
            return await CompleteAsync(CompleteExistingLinkAsync(
                context,
                executionContext,
                request,
                existing,
                cancellationToken));
        }

        var now = _clock.UtcNow;
        var link = AddLink(context, executionContext, request, scopeAccountId, now);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return await CompleteAsync(Task.FromResult(new TrackIdentityLinkResult(
                TrackIdentityLinkStatus.Created,
                request.CanonicalRecordingId,
                link.Id,
                null)));
        }
        catch (DbUpdateException)
        {
            context.ChangeTracker.Clear();
            existing = await FindExactLinkAsync(
                context,
                key,
                request.Scope,
                scopeAccountId,
                tracking: true,
                cancellationToken);
            if (existing == null)
            {
                throw;
            }

            return await CompleteAsync(CompleteExistingLinkAsync(
                context,
                executionContext,
                request,
                existing,
                cancellationToken,
                concurrent: true));
        }

        async Task<TrackIdentityLinkResult> CompleteAsync(Task<TrackIdentityLinkResult> operation)
        {
            var result = await operation;
            if (availabilityTransaction != null) await availabilityTransaction.CommitAsync(cancellationToken);
            if (result.Status is TrackIdentityLinkStatus.Created or TrackIdentityLinkStatus.AlreadyLinked)
            {
                await LinkLibraryRecordingsAsync(executionContext.Actor, executionContext.CorrelationId,
                    result.CanonicalRecordingId, cancellationToken: cancellationToken);
                var linked = await ResolveRecordingAsync(executionContext.Actor, result.CanonicalRecordingId.ToString("D"), cancellationToken);
                if (linked != null) result = result with { CanonicalRecordingId = linked.Id };
            }
            return result;
        }
    }

    private static ProviderTrackIdentityRecord AddLink(AllstarrDbContext context,
        ProviderExecutionContext executionContext, TrackIdentityLinkRequest request, Guid? scopeAccountId, DateTimeOffset now)
    {
        var key = ExactKey(request.ExternalId);
        var link = new ProviderTrackIdentityRecord
        {
            Id = Guid.CreateVersion7(),
            CanonicalRecordingId = request.CanonicalRecordingId,
            ProviderAccountId = scopeAccountId,
            ProviderId = key.ProviderId,
            ResourceKind = key.ResourceKind,
            CatalogNamespace = key.Catalog,
            Scope = request.Scope,
            ExternalId = request.ExternalId.Value,
            ExternalIdHash = key.ExternalIdHash,
            Verification = request.Verification,
            VerificationMethod = request.VerificationMethod,
            DecisionVersion = request.DecisionVersion,
            VerifiedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        context.ProviderTrackIdentities.Add(link);
        AddLinkAudit(context, executionContext, request, "created", link.Id, null);

        return link;
    }

    public async Task<TrackIdentityResolution?> ResolveAsync(
        ProviderExecutionContext executionContext,
        ProviderExternalResourceId externalId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executionContext);
        ArgumentNullException.ThrowIfNull(externalId);
        EnsureStorageReady();
        RequireTrack(externalId);
        externalId.RequireOwner(executionContext.ProviderId, ProviderResourceKind.Track);
        ThrowIfUnavailable(executionContext, cancellationToken);

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var account = await ValidateExecutionContextAsync(
            context,
            executionContext,
            cancellationToken);
        return await ResolveCoreAsync(
            context,
            externalId,
            account?.Id,
            cancellationToken);
    }

    public async Task<IReadOnlyList<TrackIdentityResolution?>> ResolveManyAsync(
        IReadOnlyList<TrackIdentityLookup> lookups,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lookups);
        if (lookups.Count == 0) return [];
        EnsureStorageReady();
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(lookups[0].Context);
        var actor = lookups[0].Context.Actor;
        foreach (var lookup in lookups)
        {
            ArgumentNullException.ThrowIfNull(lookup.Context);
            ArgumentNullException.ThrowIfNull(lookup.ExternalId);
            RequireSameActor(actor, lookup.Context.Actor);
            RequireTrack(lookup.ExternalId);
            lookup.ExternalId.RequireOwner(lookup.Context.ProviderId, ProviderResourceKind.Track);
            ThrowIfUnavailable(lookup.Context, cancellationToken);
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var accountIds = new Dictionary<ProviderExecutionContext, Guid?>();
        foreach (var execution in lookups.Select(item => item.Context).Distinct())
        {
            accountIds[execution] = (await ValidateExecutionContextAsync(
                context, execution, cancellationToken))?.Id;
        }

        var keys = lookups.Select(item => ExactKey(item.ExternalId)).ToArray();
        var providers = keys.Select(item => item.ProviderId).Distinct().ToArray();
        var catalogs = keys.Select(item => item.Catalog).Distinct().ToArray();
        var hashes = keys.Select(item => item.ExternalIdHash).Distinct().ToArray();
        var candidates = await context.ProviderTrackIdentities.AsNoTracking()
            .Where(item => item.ResourceKind == ProviderResourceKind.Track &&
                           providers.Contains(item.ProviderId) &&
                           catalogs.Contains(item.CatalogNamespace) &&
                           hashes.Contains(item.ExternalIdHash))
            .ToListAsync(cancellationToken);

        var recordingIds = candidates.Select(item => item.CanonicalRecordingId).Distinct().ToArray();
        var recordings = await context.CanonicalRecordings.AsNoTracking()
            .Where(item => recordingIds.Contains(item.Id)).ToDictionaryAsync(item => item.Id, cancellationToken);
        var results = new TrackIdentityResolution?[lookups.Count];
        for (var index = 0; index < lookups.Count; index++)
        {
            var lookup = lookups[index];
            var key = keys[index];
            var accountId = accountIds[lookup.Context];
            var exact = candidates.Where(item =>
                item.ProviderId == key.ProviderId &&
                item.CatalogNamespace == key.Catalog &&
                item.ExternalIdHash == key.ExternalIdHash &&
                (item.Scope == ProviderIdentityScope.Catalog ||
                 item.Scope == ProviderIdentityScope.Account &&
                 item.ProviderAccountId == accountId)).ToArray();
            foreach (var candidate in exact)
            {
                EnsureExactExternalId(candidate, lookup.ExternalId.Value);
            }

            var preferred = PreferAccountScope(exact, accountId);
            if (preferred.Count > 1)
            {
                throw new InvalidOperationException(
                    "More than one accepted track identity exists in the same exact scope.");
            }

            if (preferred.Count == 1)
            {
                var identity = preferred[0];
                var recording = recordings.GetValueOrDefault(identity.CanonicalRecordingId);
                if (recording?.MergedIntoId != null)
                    recording = await FindSurvivorAsync(context, recording.Id, cancellationToken);
                results[index] = ToResolution(identity) with
                {
                    CanonicalRecordingId = recording?.Id ?? identity.CanonicalRecordingId,
                    PublicId = recording?.PublicId
                };
            }
        }

        return results;
    }

    public async Task<TrackIdentityTranslationResult> TranslateAsync(
        ProviderExecutionContext sourceContext,
        ProviderExternalResourceId sourceId,
        ProviderExecutionContext targetContext,
        ProviderTrackIdentityTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceContext);
        ArgumentNullException.ThrowIfNull(sourceId);
        ArgumentNullException.ThrowIfNull(targetContext);
        ArgumentNullException.ThrowIfNull(target);
        EnsureStorageReady();
        RequireSameActor(sourceContext.Actor, targetContext.Actor);
        RequireTrack(sourceId);
        if (target.ResourceKind != ProviderResourceKind.Track)
        {
            throw new ArgumentException("Canonical recording translation only accepts track targets.", nameof(target));
        }

        sourceId.RequireOwner(sourceContext.ProviderId, ProviderResourceKind.Track);
        if (!target.ProviderId.Equals(targetContext.ProviderId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The target belongs to another provider.", nameof(target));
        }

        ThrowIfUnavailable(sourceContext, cancellationToken);
        ThrowIfUnavailable(targetContext, cancellationToken);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var sourceAccount = await ValidateExecutionContextAsync(
            context,
            sourceContext,
            cancellationToken);
        var targetAccount = await ValidateExecutionContextAsync(
            context,
            targetContext,
            cancellationToken);
        var source = await ResolveCoreAsync(
            context,
            sourceId,
            sourceAccount?.Id,
            cancellationToken);
        if (source == null)
        {
            return new TrackIdentityTranslationResult(
                TrackIdentityTranslationStatus.SourceNotLinked,
                null,
                null,
                null);
        }

        var catalog = target.Catalog ?? DefaultCatalog;
        var candidates = await context.ProviderTrackIdentities.AsNoTracking()
            .Where(item =>
                item.CanonicalRecordingId == source.CanonicalRecordingId &&
                item.VerificationMethod != CatalogIdentityPolicy.SupersededVerificationMethod &&
                item.ProviderId == target.ProviderId &&
                item.ResourceKind == target.ResourceKind &&
                item.CatalogNamespace == catalog &&
                (item.Scope == ProviderIdentityScope.Catalog ||
                 (targetAccount != null &&
                  item.Scope == ProviderIdentityScope.Account &&
                  item.ProviderAccountId == targetAccount.Id)))
            .ToListAsync(cancellationToken);
        // A service often has one recording on two albums. Either copy is the song, so the one it plays by its own id
        // (ResolveTargetAsync) is taken here too.
        var preferred = CatalogIdentityPolicy.OrderForPlayback(PreferAccountScope(
            candidates.Where(CatalogIdentityPolicy.IsPlaybackEligible).ToArray(), targetAccount?.Id)).FirstOrDefault() ??
            PreferAccountScope(candidates, targetAccount?.Id).FirstOrDefault();
        if (preferred == null)
        {
            return new TrackIdentityTranslationResult(
                TrackIdentityTranslationStatus.TargetNotLinked,
                source.CanonicalRecordingId,
                source,
                null);
        }

        return new TrackIdentityTranslationResult(
            TrackIdentityTranslationStatus.Translated,
            source.CanonicalRecordingId,
            source,
            await WithRecordingAsync(context, preferred, cancellationToken));
    }

    private async Task<TrackIdentityLinkResult> CompleteExistingLinkAsync(
        AllstarrDbContext context,
        ProviderExecutionContext executionContext,
        TrackIdentityLinkRequest request,
        ProviderTrackIdentityRecord existing,
        CancellationToken cancellationToken,
        bool concurrent = false)
    {
        EnsureExactExternalId(existing, request.ExternalId.Value);
        var sameCanonical = existing.CanonicalRecordingId == request.CanonicalRecordingId;
        var outcome = sameCanonical
            ? concurrent ? "concurrent-existing" : "already-linked"
            : "conflict";
        AddLinkAudit(
            context,
            executionContext,
            request,
            outcome,
            existing.Id,
            sameCanonical ? null : existing.CanonicalRecordingId);
        await context.SaveChangesAsync(cancellationToken);
        return new TrackIdentityLinkResult(
            sameCanonical
                ? TrackIdentityLinkStatus.AlreadyLinked
                : TrackIdentityLinkStatus.Conflict,
            request.CanonicalRecordingId,
            existing.Id,
            sameCanonical ? null : existing.CanonicalRecordingId);
    }

    private async Task<TrackIdentityResolution?> ResolveCoreAsync(
        AllstarrDbContext context,
        ProviderExternalResourceId externalId,
        Guid? providerAccountId,
        CancellationToken cancellationToken)
    {
        var key = ExactKey(externalId);
        var candidates = await context.ProviderTrackIdentities.AsNoTracking()
            .Where(item =>
                item.ProviderId == key.ProviderId &&
                item.ResourceKind == key.ResourceKind &&
                item.CatalogNamespace == key.Catalog &&
                item.ExternalIdHash == key.ExternalIdHash &&
                (item.Scope == ProviderIdentityScope.Catalog ||
                 (providerAccountId != null &&
                  item.Scope == ProviderIdentityScope.Account &&
                  item.ProviderAccountId == providerAccountId)))
            .ToListAsync(cancellationToken);
        foreach (var candidate in candidates)
        {
            EnsureExactExternalId(candidate, externalId.Value);
        }

        var preferred = PreferAccountScope(candidates, providerAccountId);
        return preferred.Count switch
        {
            0 => null,
            1 => await WithRecordingAsync(context, preferred[0], cancellationToken),
            _ => throw new InvalidOperationException(
                "More than one accepted track identity exists in the same exact scope.")
        };
    }

    private static async Task<TrackIdentityResolution> WithRecordingAsync(
        AllstarrDbContext context, ProviderTrackIdentityRecord identity, CancellationToken cancellationToken)
    {
        var recording = await FindSurvivorAsync(context, identity.CanonicalRecordingId, cancellationToken);
        return ToResolution(identity) with
        {
            CanonicalRecordingId = recording?.Id ?? identity.CanonicalRecordingId,
            PublicId = recording?.PublicId
        };
    }

    private static async Task<ProviderTrackIdentityRecord?> FindExactLinkAsync(
        AllstarrDbContext context,
        ExactTrackIdentityKey key,
        ProviderIdentityScope scope,
        Guid? providerAccountId,
        bool tracking,
        CancellationToken cancellationToken)
    {
        var query = context.ProviderTrackIdentities.Where(item =>
            item.ProviderId == key.ProviderId &&
            item.ResourceKind == key.ResourceKind &&
            item.CatalogNamespace == key.Catalog &&
            item.Scope == scope &&
            item.ProviderAccountId == providerAccountId &&
            item.ExternalIdHash == key.ExternalIdHash);
        if (!tracking)
        {
            query = query.AsNoTracking();
        }

        return await query.SingleOrDefaultAsync(cancellationToken);
    }

    private async Task<ProviderAccountRecord?> ValidateExecutionContextAsync(
        AllstarrDbContext context,
        ProviderExecutionContext executionContext,
        CancellationToken cancellationToken)
    {
        await ValidateActorAsync(context, executionContext.Actor, cancellationToken);
        if (executionContext.Account == null)
        {
            return null;
        }

        var account = await context.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == executionContext.Account.AccountId,
            cancellationToken);
        if (account == null || !account.Enabled)
        {
            throw new UnauthorizedAccessException("The provider account is unavailable.");
        }

        var snapshotMatches = account.ProviderId.Equals(executionContext.ProviderId, StringComparison.Ordinal) &&
                              account.Scope == executionContext.Account.Scope &&
                              account.OwnerUserId == executionContext.Account.OwnerUserId &&
                              account.Revision == executionContext.Account.Revision;
        if (!snapshotMatches)
        {
            throw new UnauthorizedAccessException(
                "The provider account context is stale or outside the actor scope.");
        }

        if (account.Scope == ProviderAccountScope.Personal &&
            account.OwnerUserId != executionContext.Actor.EffectiveUserId)
        {
            throw new UnauthorizedAccessException("The provider account belongs to another user.");
        }

        return account;
    }

    private static async Task ValidateActorAsync(
        AllstarrDbContext context,
        ProviderActorContext actor,
        CancellationToken cancellationToken)
    {
        var effectiveUserId = actor.EffectiveUserId;
        if (effectiveUserId == null)
        {
            return;
        }

        var valid = await context.Users.AsNoTracking().AnyAsync(
            item => item.Id == effectiveUserId && item.Enabled &&
                    (actor.UserId == null ||
                     item.BackendType == actor.BackendPrincipal!.BackendType &&
                     item.BackendInstanceId == actor.BackendPrincipal.BackendInstanceId &&
                     item.BackendPrincipalId == actor.BackendPrincipal.PrincipalId),
            cancellationToken);
        if (!valid)
        {
            throw new UnauthorizedAccessException("The provider actor is not active.");
        }
    }

    private static async Task<CanonicalRecordingRecord?> FindCanonicalByExactSignalsAsync(
        AllstarrDbContext context,
        string? isrc,
        string? musicBrainzRecordingId,
        CancellationToken cancellationToken)
    {
        if (isrc == null && musicBrainzRecordingId == null)
        {
            return null;
        }

        // From the code to its recording: asked the other way round, SQLite reads every recording.
        var recordingIds = context.RecordingIdentifiers.Where(identifier =>
                isrc != null && identifier.Kind == RecordingIdentifierKinds.Isrc && identifier.Value == isrc ||
                musicBrainzRecordingId != null && identifier.Kind == RecordingIdentifierKinds.MusicBrainz &&
                identifier.Value == musicBrainzRecordingId)
            .Select(identifier => identifier.RecordingId);
        var candidates = await context.CanonicalRecordings
            .Include(item => item.Identifiers)
            .Where(item => item.MergedIntoId == null && recordingIds.Contains(item.Id))
            .ToListAsync(cancellationToken);
        return candidates.Count switch
        {
            0 => null,
            1 => candidates[0],
            _ => throw new InvalidOperationException(
                "The supplied exact recording signals resolve to different canonical recordings.")
        };
    }

    private static void EnsureSignalsCompatible(
        CanonicalRecordingRecord existing,
        string? isrc,
        string? musicBrainzRecordingId)
    {
        var existingIsrc = Identifier(existing, RecordingIdentifierKinds.Isrc);
        if (isrc != null && existingIsrc != null &&
            !existing.Identifiers.Any(item => item.Kind == RecordingIdentifierKinds.Isrc && item.Value == isrc))
        {
            throw new InvalidOperationException("The ISRC conflicts with the existing canonical recording.");
        }

        var existingMbid = Identifier(existing, RecordingIdentifierKinds.MusicBrainz);
        if (musicBrainzRecordingId != null && existingMbid != null &&
            !existingMbid.Equals(musicBrainzRecordingId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The MusicBrainz recording ID conflicts with the existing canonical recording.");
        }
    }

    private static bool AttachIdentifier(
        AllstarrDbContext context,
        CanonicalRecordingRecord recording,
        string kind,
        string? value,
        string source,
        DateTimeOffset now)
    {
        if (value == null) return false;
        if (recording.Identifiers.Any(item => item.Kind == kind && item.Value == value)) return false;
        var row = new RecordingIdentifierRecord
        {
            Id = Guid.CreateVersion7(),
            RecordingId = recording.Id,
            Kind = kind,
            Value = value,
            Source = source,
            CreatedAt = now
        };
        recording.Identifiers.Add(row);
        context.RecordingIdentifiers.Add(row);
        return true;
    }

    private static string? Identifier(CanonicalRecordingRecord recording, string kind) =>
        recording.Identifiers.FirstOrDefault(item => item.Kind == kind)?.Value;

    private static IReadOnlyList<ProviderTrackIdentityRecord> PreferAccountScope(
        IReadOnlyList<ProviderTrackIdentityRecord> candidates,
        Guid? providerAccountId)
    {
        if (providerAccountId != null)
        {
            var account = candidates.Where(item =>
                item.Scope == ProviderIdentityScope.Account &&
                item.ProviderAccountId == providerAccountId).ToArray();
            if (account.Length > 0)
            {
                return account;
            }
        }

        return candidates.Where(item => item.Scope == ProviderIdentityScope.Catalog).ToArray();
    }

    private static void ValidateLinkRequest(
        ProviderExecutionContext executionContext,
        TrackIdentityLinkRequest request)
    {
        if (request.CanonicalRecordingId == Guid.Empty)
        {
            throw new ArgumentException("A canonical recording ID is required.", nameof(request));
        }

        ArgumentNullException.ThrowIfNull(request.ExternalId);
        RequireTrack(request.ExternalId);
        request.ExternalId.RequireOwner(executionContext.ProviderId, ProviderResourceKind.Track);
        if (request.Scope is not ProviderIdentityScope.Catalog and not ProviderIdentityScope.Account)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The identity scope is invalid.");
        }

        if (request.Scope == ProviderIdentityScope.Account && executionContext.Account == null)
        {
            throw new ArgumentException(
                "An account-scoped identity requires an authorized provider account.",
                nameof(request));
        }

        if (request.Verification is not ProviderIdentityVerification.Verified and
            not ProviderIdentityVerification.Pinned)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The verification state is invalid.");
        }

        ProviderContractValidation.RequiredText(
            request.VerificationMethod,
            nameof(request.VerificationMethod),
            50);
        if (request.DecisionVersion <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Decision versions start at one.");
        }

        if (request.Verification == ProviderIdentityVerification.Pinned &&
            executionContext.Actor.Kind == ProviderActorKind.SystemJob)
        {
            throw new UnauthorizedAccessException("Automated jobs cannot create pinned identity links.");
        }
    }

    private void ThrowIfUnavailable(
        ProviderExecutionContext executionContext,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        executionContext.CancellationToken.ThrowIfCancellationRequested();
        if (executionContext.IsExpired(_clock.UtcNow))
        {
            throw new TimeoutException("The provider execution deadline has expired.");
        }
    }

    private void EnsureStorageReady()
    {
        if (_storageState.GetSnapshot().Readiness != DurableStorageReadiness.Ready)
        {
            throw new InvalidOperationException("Durable storage is not ready.");
        }
    }

    private static void RequireTrack(ProviderExternalResourceId externalId)
    {
        if (externalId.ResourceKind != ProviderResourceKind.Track)
        {
            throw new ArgumentException("Track identity operations require a track resource ID.", nameof(externalId));
        }
    }

    private static void RequireSameActor(ProviderActorContext source, ProviderActorContext target)
    {
        if (source.Kind != target.Kind ||
            source.UserId != target.UserId ||
            source.DurableJobId != target.DurableJobId ||
            source.ActingForUserId != target.ActingForUserId ||
            source.BackendPrincipal != target.BackendPrincipal)
        {
            throw new UnauthorizedAccessException(
                "Source and target provider contexts must belong to the same actor.");
        }
    }

    private static ExactTrackIdentityKey ExactKey(ProviderExternalResourceId externalId) => new(
        externalId.ProviderId,
        externalId.ResourceKind,
        externalId.Catalog ?? DefaultCatalog,
        CanonicalCatalogKeys.Hash(externalId.Value));

    private static void EnsureExactExternalId(
        ProviderTrackIdentityRecord record,
        string externalId)
    {
        if (!record.ExternalId.Equals(externalId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "An external identity hash collision was detected; no match was accepted.");
        }
    }

    private static string? NormalizeIsrc(string? value)
    {
        if (value == null)
        {
            return null;
        }

        var candidate = CleanIsrc(value);
        if (!IsrcPattern.IsMatch(candidate))
        {
            throw new ArgumentException("ISRC must contain a valid 12-character recording code.", nameof(value));
        }

        return candidate;
    }

    private static string CleanIsrc(string value) => value.Trim().Replace("-", string.Empty, StringComparison.Ordinal)
        .Replace(" ", string.Empty, StringComparison.Ordinal)
        .ToUpperInvariant();

    private static string? NormalizeMusicBrainzRecordingId(string? value)
    {
        if (value == null)
        {
            return null;
        }

        if (!Guid.TryParse(value.Trim(), out var id) || id == Guid.Empty)
        {
            throw new ArgumentException(
                "MusicBrainz recording ID must be a non-empty UUID.",
                nameof(value));
        }

        return id.ToString("D");
    }

    private static CanonicalRecordingIdentity ToIdentity(CanonicalRecordingRecord record) => new(
        record.Id,
        record.CreatedByUserId,
        Identifier(record, RecordingIdentifierKinds.Isrc),
        Identifier(record, RecordingIdentifierKinds.MusicBrainz),
        record.Revision)
    { PublicId = record.PublicId, DurationMilliseconds = record.DurationMilliseconds };

    private static TrackIdentityResolution ToResolution(ProviderTrackIdentityRecord record) => new(
        record.CanonicalRecordingId,
        record.Id,
        new ProviderExternalResourceId(
            record.ProviderId,
            record.ResourceKind,
            record.ExternalId,
            record.CatalogNamespace == DefaultCatalog ? null : record.CatalogNamespace),
        record.Scope,
        record.ProviderAccountId,
        record.Verification,
        record.VerificationMethod,
        record.DecisionVersion);

    private static void AddLinkAudit(
        AllstarrDbContext context,
        ProviderExecutionContext executionContext,
        TrackIdentityLinkRequest request,
        string outcome,
        Guid linkId,
        Guid? conflictingCanonicalRecordingId)
    {
        AddAudit(
            context,
            executionContext.Actor,
            executionContext.CorrelationId,
            "track-identity.link",
            outcome,
            new
            {
                linkId,
                request.CanonicalRecordingId,
                conflictingCanonicalRecordingId,
                request.ExternalId.ProviderId,
                resourceKind = request.ExternalId.ResourceKind.ToString(),
                catalog = request.ExternalId.Catalog ?? DefaultCatalog,
                scope = request.Scope.ToString(),
                providerAccountId = request.Scope == ProviderIdentityScope.Account
                    ? executionContext.Account?.AccountId
                    : null,
                verification = request.Verification.ToString(),
                request.VerificationMethod,
                request.DecisionVersion
            });
    }

    private static void AddAudit(
        AllstarrDbContext context,
        ProviderActorContext actor,
        string correlationId,
        string action,
        string outcome,
        object details)
    {
        context.AuditEvents.Add(new AuditEventRecord
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = actor.UserId,
            Category = "track-identity",
            Action = action,
            Outcome = outcome,
            CorrelationId = correlationId,
            DetailsJson = JsonSerializer.Serialize(details),
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    private sealed record ExactTrackIdentityKey(
        string ProviderId,
        ProviderResourceKind ResourceKind,
        string Catalog,
        string ExternalIdHash);
}
