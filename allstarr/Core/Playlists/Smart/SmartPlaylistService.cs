using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.ClientEvents;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists.Smart;

/// <summary>What a listener asks for when saving or previewing a smart playlist.</summary>
public sealed record SmartPlaylistRequest(string Name, JsonElement? Rules = null, string? Sort = null, string? Order = null,
    int? Limit = null, bool InApps = true, string? TimeZoneId = null, MixRecipeRequest? Recipe = null);

public sealed record SmartPlaylistItem(Song Song, string Source, string? Reason = null);

/// <summary>A listener's smart playlist or designed mix: its saved definition and the songs it held at its last refresh.</summary>
public sealed record SmartPlaylist
{
    public Guid Id { get; init; }
    /// <summary>"rules" for a smart playlist, "recipe" for a mix the listener designed.</summary>
    public string Kind { get; init; } = SmartPlaylistService.RulesKind;
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public JsonElement? Rules { get; init; }
    public string? Sort { get; init; }
    public string? Order { get; init; }
    public int? Limit { get; init; }
    public bool InApps { get; init; } = true;
    public string TimeZoneId { get; init; } = "UTC";
    /// <summary>For a designed mix: its size, sources and schedule.</summary>
    public MixRecipeRequest? Recipe { get; init; }
    public long Revision { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset DefinitionUpdatedAt { get; init; }
    public int Generation { get; init; }
    public DateTimeOffset? RefreshedAt { get; init; }
    public string? InputStamp { get; init; }
    /// <summary>How many songs met the rules before the size limit.</summary>
    public int Matched { get; init; }
    public string? Shortfall { get; init; }
    public IReadOnlyList<SmartPlaylistItem> Songs { get; init; } = [];
    public string PlaylistId => PlaylistVirtualizationService.CreateProtocolId(Id);
}

/// <summary>A save or refresh that met a change made at the same time, or came too soon after the last one.</summary>
public sealed class SmartPlaylistConflictException(string message) : InvalidOperationException(message);

public sealed record SmartPlaylistPreview(int Matched, IReadOnlyList<SmartPlaylistItem> Songs, string Description, string? Shortfall);

/// <summary>
/// Owns listeners' smart playlists and the mixes they design. Each one is a small versioned document in the same store
/// the built-in mixes use; refreshing replaces its songs atomically, and apps read the saved songs as a playlist.
/// </summary>
public sealed partial class SmartPlaylistService(IDbContextFactory<AllstarrDbContext> factory, IPlatformClock clock,
    SmartSongReader songs, IEffectiveProviderPolicyResolver policies,
    [FromKeyedServices(ListeningLibraries.Key)] IBackendLibraryAccessResolver libraryAccess, TasteService taste,
    PersonalMixService? mixes = null, DurableJobQueue? jobs = null, IClientEventPublisher? events = null,
    allstarr.Core.Releases.NewReleasesService? follows = null, IProtocolProviderGateway? providers = null,
    ILogger<SmartPlaylistService>? logger = null)
{
    public const string RulesKind = "rules", JobType = "smart-playlists.refresh";
    public const int MaximumPerListener = 50, PreviewSongs = 50;
    private const string ResourceKind = "smart-playlist";
    private static readonly TimeSpan RefreshSpacing = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions DocumentJson = new()
    { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private readonly KeyedAsyncLock writes = new();

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string Scope(UserRecord user) => Hash($"{user.Id}:{user.BackendType}:{user.BackendInstanceId}:{user.BackendPrincipalId}");
    // Ids are unique across listeners, so the key needs no listener scope; every read still filters by owner.
    private static string DocumentKey(Guid id) => Hash("smart-playlist:" + id.ToString("N"));

    private static async Task<UserRecord> UserAsync(AllstarrDbContext db, Guid owner, CancellationToken token) =>
        await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == owner && item.Enabled && !item.IsSynthetic, token)
            ?? throw new UnauthorizedAccessException();

    private async Task<ProtocolExecutionContext> ContextAsync(UserRecord user, CancellationToken token) => new(
        Enum.Parse<ProtocolKind>(user.BackendType, true), user.BackendInstanceId, user.BackendPrincipalId,
        new AllstarrPrincipal(user.Id, user.BackendType, user.BackendInstanceId, user.BackendPrincipalId, user.DisplayName, user.IsAdmin),
        "smart-playlists", clock.UtcNow.AddMinutes(5), token)
    { Policy = await policies.ResolveForUserAsync(user.Id, token), IsReadOnly = true };

    private static IQueryable<ExternalMetadataSnapshotRecord> Rows(AllstarrDbContext db, UserRecord user) =>
        db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == user.Id && item.Protocol == user.BackendType &&
            item.BackendInstanceId == user.BackendInstanceId && item.BackendPrincipalId == user.BackendPrincipalId &&
            item.ProviderId == "allstarr" && item.ProviderAccountId == null && item.ResourceKind == ResourceKind);

    private static async Task<IReadOnlyList<(SmartPlaylist Playlist, int Version)>> LoadAllAsync(AllstarrDbContext db, UserRecord user, CancellationToken token)
    {
        var rows = Rows(db, user);
        var latest = rows.GroupBy(item => item.ExternalIdHash).Select(group => new { Hash = group.Key, Version = group.Max(item => item.SnapshotVersion) });
        var current = await (from row in rows
                             join newest in latest on new { row.ExternalIdHash, row.SnapshotVersion } equals new { ExternalIdHash = newest.Hash, SnapshotVersion = newest.Version }
                             select new { row.PayloadJson, row.SnapshotVersion }).ToArrayAsync(token);
        return current.Select(row => (JsonSerializer.Deserialize<SmartPlaylist>(row.PayloadJson, DocumentJson)!, row.SnapshotVersion))
            .OrderBy(item => item.Item1.CreatedAt).ThenBy(item => item.Item1.Id).ToArray();
    }

    private static async Task<(SmartPlaylist Playlist, int Version)?> LoadAsync(AllstarrDbContext db, UserRecord user, Guid id, CancellationToken token)
    {
        var key = DocumentKey(id);
        var row = await Rows(db, user).Where(item => item.ExternalIdHash == key).OrderByDescending(item => item.SnapshotVersion)
            .Select(item => new { item.PayloadJson, item.SnapshotVersion }).FirstOrDefaultAsync(token);
        return row == null ? null : (JsonSerializer.Deserialize<SmartPlaylist>(row.PayloadJson, DocumentJson)!, row.SnapshotVersion);
    }

    // Saves a new version only when no one saved since it was read; the unique version index settles races between processes.
    private async Task<bool> SaveAsync(AllstarrDbContext db, UserRecord user, SmartPlaylist playlist, int readVersion, CancellationToken token)
    {
        var key = DocumentKey(playlist.Id);
        var current = await Rows(db, user).Where(item => item.ExternalIdHash == key).MaxAsync(item => (int?)item.SnapshotVersion, token) ?? 0;
        if (current != readVersion) return false;
        var json = JsonSerializer.Serialize(playlist, DocumentJson);
        db.ExternalMetadataSnapshots.Add(new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = user.Id,
            Protocol = user.BackendType,
            BackendInstanceId = user.BackendInstanceId,
            BackendPrincipalId = user.BackendPrincipalId,
            ProviderId = "allstarr",
            ResourceKind = ResourceKind,
            ExternalIdHash = key,
            SnapshotVersion = current + 1,
            ProviderRevision = playlist.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            PayloadJson = json,
            PayloadSha256 = Hash(json),
            CorrelationId = "smart-playlists",
            RetrievedAt = clock.UtcNow
        });
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException error) when (DbErrors.IsUniqueViolation(error)) { return false; }
        await PlaylistSnapshotRetention.PruneDocumentsAsync(db.ExternalMetadataSnapshots.Where(item => item.OwnerUserId == user.Id &&
            item.ProviderId == "allstarr" && item.ResourceKind == ResourceKind && item.ExternalIdHash == key && item.SnapshotVersion <= current), token);
        return true;
    }

    public async Task<IReadOnlyList<SmartPlaylist>> ListAsync(Guid owner, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await UserAsync(db, owner, token);
        return (await LoadAllAsync(db, user, token)).Select(item => item.Playlist).ToArray();
    }

    public async Task<SmartPlaylist> GetAsync(Guid owner, Guid id, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await UserAsync(db, owner, token);
        return (await LoadAsync(db, user, id, token))?.Playlist ?? throw new KeyNotFoundException();
    }

    public async Task<SmartPlaylist> CreateAsync(Guid owner, SmartPlaylistRequest request, CancellationToken token = default)
    {
        var write = await writes.AcquireAsync(owner.ToString(), token);
        SmartPlaylist created;
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await UserAsync(db, owner, token);
            var existing = await LoadAllAsync(db, user, token);
            if (existing.Count >= MaximumPerListener) throw new ArgumentException($"Keep at most {MaximumPerListener} smart playlists and designed mixes.");
            var id = Guid.CreateVersion7();
            created = Define(new SmartPlaylist { Id = id, CreatedAt = clock.UtcNow }, request, existing.Select(item => item.Playlist).Append(new() { Id = id }));
            if (!await SaveAsync(db, user, created, 0, token)) throw new SmartPlaylistConflictException("This smart playlist changed while saving. Save again.");
            await EnsureSchedulesAsync(db, user, token);
        }
        finally { await write.DisposeAsync(); }
        return await RefreshAsync(owner, created.Id, force: true, token: token) ?? created;
    }

    public async Task<SmartPlaylist> UpdateAsync(Guid owner, Guid id, SmartPlaylistRequest request, long? expectedRevision = null, CancellationToken token = default)
    {
        var write = await writes.AcquireAsync(owner.ToString(), token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await UserAsync(db, owner, token);
            var all = await LoadAllAsync(db, user, token);
            var (current, version) = all.SingleOrDefault(item => item.Playlist.Id == id) is { Playlist: not null } found ? found : throw new KeyNotFoundException();
            if (expectedRevision != null && expectedRevision != current.Revision)
                throw new SmartPlaylistConflictException("This smart playlist was changed elsewhere. Reload it and save again.");
            var updated = Define(current, request, all.Select(item => item.Playlist));
            if (!await SaveAsync(db, user, updated, version, token)) throw new SmartPlaylistConflictException("This smart playlist changed while saving. Save again.");
            await EnsureSchedulesAsync(db, user, token);
        }
        finally { await write.DisposeAsync(); }
        return await RefreshAsync(owner, id, force: true, token: token) ?? throw new KeyNotFoundException();
    }

    public async Task DeleteAsync(Guid owner, Guid id, CancellationToken token = default)
    {
        var write = await writes.AcquireAsync(owner.ToString(), token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await UserAsync(db, owner, token);
            var key = DocumentKey(id);
            if (await Rows(db, user).Where(item => item.ExternalIdHash == key).ExecuteDeleteAsync(token) == 0) throw new KeyNotFoundException();
            await EnsureSchedulesAsync(db, user, token);
        }
        finally { await write.DisposeAsync(); }
        events?.Publish(owner, ClientEvent.SmartPlaylist(id));
    }

    /// <summary>The songs a definition would hold now, without saving it: how many match and the first ones in order.</summary>
    public async Task<SmartPlaylistPreview> PreviewAsync(Guid owner, SmartPlaylistRequest request, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await UserAsync(db, owner, token);
        var all = (await LoadAllAsync(db, user, token)).Select(item => item.Playlist).ToArray();
        var draft = Define(new SmartPlaylist { Id = Guid.Empty, CreatedAt = clock.UtcNow }, request, all.Append(new() { Id = Guid.Empty }));
        var result = await EvaluateAsync(user, draft, all, token, preview: true);
        return new(result.Matched, result.Songs.Take(PreviewSongs).ToArray(), draft.Description, result.Shortfall);
    }

    // Checks a request and returns the definition it describes, keeping the stored results until the next refresh.
    private SmartPlaylist Define(SmartPlaylist current, SmartPlaylistRequest request, IEnumerable<SmartPlaylist> known)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsControl)) throw new ArgumentException("Supply a name of 1–200 characters.");
        var zone = string.IsNullOrWhiteSpace(request.TimeZoneId) ? current.TimeZoneId is { Length: > 0 } saved && current.Generation > 0 ? saved : "UTC" : request.TimeZoneId.Trim();
        try { DurableScheduleEngine.Validate("0 4 * * *", zone); }
        catch (Exception error) when (error is not OperationCanceledException) { throw new ArgumentException("Unknown time zone."); }
        var playlists = known.ToDictionary(item => item.Id);
        var kind = request.Recipe == null ? RulesKind : RecipeKind;
        SmartCriteria? criteria = null;
        if (request.Rules is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } rules) criteria = SmartRules.Parse(rules);
        else if (kind == RulesKind) throw new ArgumentException("Add at least one rule.");
        foreach (var reference in criteria == null ? [] : SmartRules.Playlists(criteria))
        {
            var target = ParsePlaylistId(reference) ?? throw new ArgumentException("A playlist rule names a playlist id.");
            if (target == current.Id) throw new ArgumentException("A smart playlist can't refer to itself.");
        }
        if (request.Limit is < 1 or > SmartRules.MaximumLimit) throw new ArgumentException($"Limit is 1–{SmartRules.MaximumLimit} songs.");
        _ = SmartRules.Sort(request.Sort, request.Order);
        var recipe = request.Recipe == null ? null : DesignedMixes.Validate(request.Recipe);
        var normalized = criteria == null ? (JsonElement?)null : JsonSerializer.SerializeToElement(SmartRules.ToJson(criteria));
        var changed = current.Revision == 0 || current.Name != name || current.Kind != kind || current.Sort != request.Sort?.Trim() ||
            current.Order != request.Order?.Trim().ToLowerInvariant() || current.Limit != request.Limit || current.TimeZoneId != zone ||
            !JsonEquals(current.Rules, normalized) || JsonSerializer.Serialize(current.Recipe) != JsonSerializer.Serialize(recipe);
        return current with
        {
            Name = name,
            Kind = kind,
            Rules = normalized,
            Sort = string.IsNullOrWhiteSpace(request.Sort) ? null : request.Sort.Trim(),
            Order = string.IsNullOrWhiteSpace(request.Order) ? null : request.Order.Trim().ToLowerInvariant(),
            Limit = request.Limit,
            InApps = request.InApps,
            TimeZoneId = zone,
            Recipe = recipe,
            Description = Describe(criteria, recipe, playlists),
            Revision = current.Revision + 1,
            DefinitionUpdatedAt = changed ? clock.UtcNow : current.DefinitionUpdatedAt,
            InputStamp = changed ? null : current.InputStamp
        };
    }

    private static bool JsonEquals(JsonElement? first, JsonElement? second) =>
        (first?.GetRawText() ?? "") == (second?.GetRawText() ?? "");

    private static string Describe(SmartCriteria? criteria, MixRecipeRequest? recipe, IReadOnlyDictionary<Guid, SmartPlaylist> playlists)
    {
        string? Name(string reference) => ParsePlaylistId(reference) is { } id && playlists.TryGetValue(id, out var known) ? known.Name : null;
        return recipe != null ? DesignedMixes.Describe(recipe, criteria == null ? null : SmartRules.Describe(criteria, Name))
            : SmartRules.Describe(criteria!, Name);
    }

    /// <summary>A playlist named by a rule: a protocol playlist id, a client API id, or a bare id.</summary>
    internal static Guid? ParsePlaylistId(string value)
    {
        if (PlaylistVirtualizationService.TryParseProtocolId(value, out var link)) return link;
        foreach (var prefix in new[] { "sp_", "mix_" })
            if (value.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(value[prefix.Length..], "N", out var id)) return id;
        return Guid.TryParse(value, out var plain) ? plain : null;
    }

    /// <summary>
    /// Evaluates a playlist again when its inputs changed since its last refresh, or always when forced. Returns null when
    /// it no longer exists. Refreshes of one playlist are spaced by a few minutes unless forced.
    /// </summary>
    public async Task<SmartPlaylist?> RefreshAsync(Guid owner, Guid id, bool force = false, bool allowProviderReads = true, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await UserAsync(db, owner, token);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var all = await LoadAllAsync(db, user, token);
            if (all.SingleOrDefault(item => item.Playlist.Id == id) is not { Playlist: not null } found) return null;
            var (playlist, version) = found;
            if (!force && playlist.RefreshedAt > clock.UtcNow - RefreshSpacing) return playlist;
            var stamp = await InputStampAsync(db, user, playlist, all.Select(item => item.Playlist).ToArray(), token);
            if (!force && stamp == playlist.InputStamp && playlist.Kind == RulesKind) return playlist;
            var result = await EvaluateAsync(user, playlist, all.Select(item => item.Playlist).ToArray(), token, allowProviderReads: allowProviderReads);
            var changed = !result.Songs.Select(item => item.Song.Id).SequenceEqual(playlist.Songs.Select(item => item.Song.Id), StringComparer.Ordinal);
            var refreshed = playlist with
            {
                Songs = result.Songs,
                Matched = result.Matched,
                Shortfall = result.Shortfall,
                RefreshedAt = clock.UtcNow,
                InputStamp = stamp,
                Generation = changed || playlist.Generation == 0 ? playlist.Generation + 1 : playlist.Generation
            };
            var write = await writes.AcquireAsync(owner.ToString(), token);
            try
            {
                if (!await SaveAsync(db, user, refreshed, version, token)) continue;
            }
            finally { await write.DisposeAsync(); }
            if (changed) events?.Publish(owner, ClientEvent.SmartPlaylist(id));
            return refreshed;
        }
        throw new SmartPlaylistConflictException("This smart playlist changed while refreshing. Try again.");
    }

    private sealed record Evaluated(int Matched, IReadOnlyList<SmartPlaylistItem> Songs, string? Shortfall);

    private async Task<Evaluated> EvaluateAsync(UserRecord user, SmartPlaylist playlist, IReadOnlyList<SmartPlaylist> all, CancellationToken token,
        bool preview = false, bool allowProviderReads = true)
    {
        var context = await ContextAsync(user, token);
        var access = await libraryAccess.ResolveAsync(context, token);
        var criteria = playlist.Rules is { } rules ? SmartRules.Parse(rules) : null;
        var now = clock.UtcNow;
        var evaluation = new SmartEvaluation(now, await MembersAsync(user, criteria, all, token), $"{playlist.Id:N}:{Today(playlist, now)}");
        if (playlist.Kind == RecipeKind)
            return await EvaluateRecipeAsync(user, context, access, playlist, criteria, evaluation, allowProviderReads, token);
        var rows = await songs.ReadAsync(context, access, criteria!, now, token);
        var matched = SmartRuleEvaluator.Order(rows.Where(row => SmartRuleEvaluator.Matches(criteria!, row, evaluation)),
            SmartRules.Sort(playlist.Sort, playlist.Order), evaluation.Seed).ToArray();
        var limit = playlist.Limit ?? SmartRules.MaximumLimit;
        // A song the listener marked Never stays out, as it does from every mix.
        var head = matched.Take(Math.Min(matched.Length, limit * 2 + 50)).ToArray();
        var blocked = await taste.BlockedSongsAsync(user.Id, head.Select(row => row.Song).ToArray(), token);
        var kept = head.Where(row => !blocked.Contains(row.Song)).Take(limit)
            .Select(row => new SmartPlaylistItem(Safe(row.Song), row.Source)).ToArray();
        var shortfall = rows.Count(row => row.Source == "library") >= SmartSongReader.MaximumLibrarySongs
            ? $"Only the first {SmartSongReader.MaximumLibrarySongs:N0} library songs were checked." : null;
        return new(matched.Length - blocked.Count, kept, shortfall);
    }

    private static string Today(SmartPlaylist playlist, DateTimeOffset now)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(playlist.TimeZoneId);
        return TimeZoneInfo.ConvertTime(now, zone).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }

    // The songs of each playlist the rules name, as identity keys; a playlist that is gone holds nothing.
    private async Task<IReadOnlyDictionary<string, IReadOnlySet<string>>> MembersAsync(UserRecord user, SmartCriteria? criteria,
        IReadOnlyList<SmartPlaylist> all, CancellationToken token)
    {
        var result = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var reference in criteria == null ? [] : SmartRules.Playlists(criteria).Distinct(StringComparer.Ordinal))
        {
            IEnumerable<Song> members = [];
            if (ParsePlaylistId(reference) is { } id)
            {
                if (all.SingleOrDefault(item => item.Id == id) is { } smart) members = smart.Songs.Select(item => item.Song);
                else if (mixes != null)
                {
                    try { members = (await mixes.GetAsync(user.Id, id, token)).Songs.Select(item => item.Song); }
                    catch (KeyNotFoundException) { }
                }
            }
            result[reference] = members.SelectMany(PersonalMixRules.IdentityKeys).ToHashSet(StringComparer.Ordinal);
        }
        return result;
    }

    /// <summary>
    /// A fingerprint of everything a playlist's songs depend on: its definition, the day, the listener's plays and hearts,
    /// the library and any playlist its rules name. The shared parts are a few indexed aggregate queries, read once for
    /// all of a listener's playlists.
    /// </summary>
    private async Task<string> InputStampAsync(AllstarrDbContext db, UserRecord user, SmartPlaylist playlist, IReadOnlyList<SmartPlaylist> all, CancellationToken token) =>
        InputStamp(playlist, all, await SharedInputsAsync(db, user, token));

    private string InputStamp(SmartPlaylist playlist, IReadOnlyList<SmartPlaylist> all, string shared)
    {
        var referenced = playlist.Rules is { } rules ? SmartRules.Playlists(SmartRules.Parse(rules)).Select(ParsePlaylistId).OfType<Guid>().ToHashSet() : [];
        var parts = new object?[]
        {
            playlist.Revision, Today(playlist, clock.UtcNow), shared,
            string.Join(',', all.Where(item => referenced.Contains(item.Id)).Select(item => $"{item.Id:N}.{item.Generation}"))
        };
        return Hash(JsonSerializer.Serialize(parts));
    }

    private static async Task<string> SharedInputsAsync(AllstarrDbContext db, UserRecord user, CancellationToken token)
    {
        var protocol = user.BackendType;
        var plays = db.ListeningEvents.AsNoTracking().Where(item => item.OwnerUserId == user.Id && item.Protocol == protocol &&
            item.BackendInstanceId == user.BackendInstanceId);
        var hearts = db.FavoriteEvents.AsNoTracking().Where(item => item.OwnerUserId == user.Id && item.Protocol == protocol &&
            item.BackendInstanceId == user.BackendInstanceId);
        var library = db.LibraryTracks.AsNoTracking().Where(item => item.Protocol == protocol && item.BackendInstanceId == user.BackendInstanceId);
        // A playlist rule may name one of the listener's mixes, whose songs change when the mixes are made again.
        var mixVersion = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == user.Id &&
            item.ProviderId == "allstarr" && item.ResourceKind == "personal-mixes").MaxAsync(item => (int?)item.SnapshotVersion, token) ?? 0;
        var parts = new object?[]
        {
            await plays.CountAsync(token), await plays.MaxAsync(item => (DateTimeOffset?)item.UpdatedAt, token),
            await hearts.CountAsync(token), await hearts.MaxAsync(item => (DateTimeOffset?)item.CreatedAt, token),
            await library.CountAsync(token), await library.MaxAsync(item => (DateTimeOffset?)item.UpdatedAt, token),
            mixVersion
        };
        return Hash(JsonSerializer.Serialize(parts));
    }

    internal static Song Safe(Song song) => new()
    {
        Id = song.Id,
        CanonicalRecordingId = song.CanonicalRecordingId,
        Title = song.Title,
        Artist = song.Artist,
        Artists = song.Artists,
        ArtistId = song.ArtistId,
        Album = song.Album,
        AlbumId = song.AlbumId,
        Duration = song.Duration,
        Year = song.Year,
        IsLocal = song.IsLocal,
        ExternalProvider = song.ExternalProvider,
        ExternalId = song.ExternalId,
        Isrc = song.Isrc,
        ExplicitContentLyrics = song.ExplicitContentLyrics
    };
}
