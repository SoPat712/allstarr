using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Jellyfin;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

public sealed record PromotionNamingPreviewRequest(string? Script = null, Guid[]? LibraryTrackIds = null, Guid[]? RecordingIds = null);
public sealed record PromotionNamingExample(Guid? LibraryTrackId, Guid? RecordingId, string Title, string Kind,
    string? RelativePath, IReadOnlyList<PromotionNamingError> Errors);
public sealed record PromotionNamingPreview(string Script, bool ScriptOnly, IReadOnlyList<PromotionNamingToken> Tokens,
    IReadOnlyList<PromotionNamingExample> Examples, IReadOnlyList<PromotionNamingError> Errors);

public sealed class PromotionNamingPreviewService(IDbContextFactory<AllstarrDbContext> factory, PromotionProfiles profiles,
    IBackendLibraryAccessResolver libraryAccess, JellyfinProxyService? jellyfin = null)
{
    private sealed record Example(Guid? LibraryTrackId, Guid? RecordingId, Song Song);
    private static readonly TimeSpan ExamplesFreshFor = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<Guid, (DateTimeOffset At, string Key, List<Example> Examples)> _examples = new();

    public async Task<PromotionNamingPreview> PreviewAsync(ProtocolExecutionContext context, PromotionNamingPreviewRequest request,
        CancellationToken token = default, IHeaderDictionary? headers = null)
    {
        var profile = await profiles.GetMineAsync(context, token);
        var script = request.Script ?? profile.Values.NamingScript;
        var errors = PromotionNaming.Validate(script);
        var builder = PromotionNamingTokens.TryParse(script, out var tokens);
        if (errors.Count > 0) return new(script, !builder, tokens, [], errors);
        var libraryIds = request.LibraryTrackIds?.Distinct().ToArray() ?? [];
        var recordingIds = request.RecordingIds?.Distinct().ToArray() ?? [];
        if (libraryIds.Length + recordingIds.Length > 32 || libraryIds.Contains(Guid.Empty) || recordingIds.Contains(Guid.Empty))
            throw new ArgumentException("Choose at most thirty-two real songs.");
        var explicitSelection = libraryIds.Length + recordingIds.Length > 0;
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await PromotionProfiles.RequireUserAsync(db, context, token);
        var access = await libraryAccess.ResolveAsync(context, token);
        var tracksQuery = LibraryTrackAccess.Query(db, context, access);
        if (explicitSelection) tracksQuery = tracksQuery.Where(item => libraryIds.Contains(item.Id) ||
            item.CanonicalRecordingId.HasValue && recordingIds.Contains(item.CanonicalRecordingId.Value));
        var keptQuery = from route in db.Set<RecordingKeptRouteEntity>().AsNoTracking()
                        join file in db.ManagedFiles.AsNoTracking() on route.ManagedFileId equals file.Id
                        where route.PublishedByUserId == user.Id && file.RemovedAt == null
                        select new { Route = route, file.CanonicalPath };
        if (explicitSelection) keptQuery = keptQuery.Where(item => recordingIds.Contains(item.Route.CanonicalRecordingId));
        // The examples only change when the library does, so typing a naming script reuses them for a short while.
        var cacheKey = explicitSelection ? null : $"{string.Join(',', access.LibraryIds.Order(StringComparer.Ordinal))}|{await tracksQuery.CountAsync(token)}|{await keptQuery.CountAsync(token)}";
        List<Example> selected;
        if (cacheKey != null && _examples.TryGetValue(user.Id, out var cached) && cached.Key == cacheKey &&
            DateTimeOffset.UtcNow - cached.At < ExamplesFreshFor)
            selected = cached.Examples;
        else
        {
            selected = await LoadExamplesAsync();
            if (cacheKey != null) _examples[user.Id] = (DateTimeOffset.UtcNow, cacheKey, selected);
        }

        async Task<List<Example>> LoadExamplesAsync()
        {
            var tracks = await tracksQuery.OrderBy(item => item.BackendItemId).ThenBy(item => item.Id).ToArrayAsync(token);
            var kept = await keptQuery.OrderBy(item => item.Route.CanonicalRecordingId).ToArrayAsync(token);
            var candidates = tracks.GroupBy(item => (item.BackendInstanceId, item.BackendItemId)).Select(group => group.First())
                .Select(item => new Example(item.Id, item.CanonicalRecordingId, new Song
                {
                    Id = item.BackendItemId,
                    Title = item.Title,
                    Artist = item.Artist,
                    Album = item.Album ?? "",
                    AlbumArtist = item.AlbumArtist,
                    Container = Extension(item.FilePath),
                    CanonicalRecordingId = item.CanonicalRecordingId,
                    ProviderIds = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["musicbrainz_recordingid"] = item.MusicBrainzRecordingId ?? "",
                        ["musicbrainz_albumid"] = item.MusicBrainzReleaseId ?? "",
                        ["musicbrainz_artistid"] = item.MusicBrainzArtistId ?? ""
                    }
                })).ToList();
            foreach (var item in kept)
            {
                if (candidates.Any(candidate => candidate.RecordingId == item.Route.CanonicalRecordingId)) continue;
                try
                {
                    var metadata = JsonSerializer.Deserialize<KeptRecordingMetadata>(item.Route.DisplayMetadataJson ?? "null");
                    if (metadata == null) continue;
                    candidates.Add(new(null, item.Route.CanonicalRecordingId, new Song
                    {
                        Title = metadata.Title,
                        Artist = metadata.Artists.FirstOrDefault() ?? "Unknown",
                        Album = metadata.Album ?? "",
                        AlbumArtist = metadata.AlbumArtist,
                        Track = metadata.Track,
                        Container = Extension(item.CanonicalPath),
                        CanonicalRecordingId = item.Route.CanonicalRecordingId
                    }));
                }
                catch (JsonException) { }
            }
            await AddStoredDetailsAsync(db, user.Id, candidates, token);
            if (explicitSelection && (libraryIds.Except(candidates.Where(item => item.LibraryTrackId.HasValue).Select(item => item.LibraryTrackId!.Value)).Any() ||
                recordingIds.Except(candidates.Where(item => item.RecordingId.HasValue).Select(item => item.RecordingId!.Value)).Any()))
                throw new UnauthorizedAccessException("These examples are unavailable to this listener.");
            if (explicitSelection)
            {
                await AddLibraryNumbersAsync(context, candidates, headers, token);
                return candidates;
            }
            // Badly tagged songs make poor examples, so a few of each kind are read and fully tagged ones are shown first.
            var pool = SelectExamples(candidates, 5);
            await AddLibraryNumbersAsync(context, pool, headers, token);
            var tagged = pool.Where(item => item.Song.Year != null && item.Song.Track != null).ToList();
            var chosen = SelectExamples(tagged.Count > 0 ? tagged : pool, 1);
            chosen.AddRange(pool.Where(item => !chosen.Contains(item)).Take(4 - chosen.Count).ToArray());
            return chosen;
        }

        var paths = new List<string>();
        var rendered = new List<PromotionNamingExample>();
        var started = Stopwatch.GetTimestamp();
        foreach (var candidate in selected)
        {
            token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(2))
                return new(script, !builder, tokens, rendered, [new(0, script.Length, "This pattern takes too long.")]);
            PromotionNamingResult result;
            try { result = PromotionNaming.RenderForPromotion(script, PromotionSongFields.FromSong(candidate.Song)); }
            catch (PromotionException error) when (error.Failure == PromotionFailure.NamingMetadataMissing)
            { result = new(null, [new(0, 0, "This example is missing a year or track number used by the pattern. Its destination cannot be verified.")]); }
            if (result.RelativePath != null) result = PromotionNaming.RenderFile(script, PromotionSongFields.FromSong(candidate.Song), paths);
            if (result.RelativePath != null) paths.Add(result.RelativePath);
            rendered.Add(new(candidate.LibraryTrackId, candidate.RecordingId, candidate.Song.Title, Kind(candidate.Song), result.RelativePath, result.Errors));
        }
        return new(script, !builder, tokens, rendered, []);
    }

    // Shows each song as its source describes it, where a service's answer for it is stored.
    private static async Task AddStoredDetailsAsync(AllstarrDbContext db, Guid userId, List<Example> candidates, CancellationToken token)
    {
        var available = candidates.Where(item => item.RecordingId.HasValue).Select(item => item.RecordingId!.Value).Distinct().ToArray();
        var snapshots = await (from snapshot in db.ExternalMetadataSnapshots.AsNoTracking()
                               join identity in db.ProviderTrackIdentities.AsNoTracking() on snapshot.ProviderTrackIdentityId equals identity.Id
                               where snapshot.OwnerUserId == userId && available.Contains(identity.CanonicalRecordingId) &&
                                   snapshot.ResourceKind == "track" && identity.Verification == ProviderIdentityVerification.Verified &&
                                   snapshot.ProviderId == identity.ProviderId && snapshot.ExternalIdHash == identity.ExternalIdHash &&
                                   (snapshot.ProviderAccountId == null || db.ProviderAccounts.Any(account => account.Id == snapshot.ProviderAccountId &&
                                       account.Enabled && (account.OwnerUserId == null || account.OwnerUserId == userId)))
                               orderby snapshot.RetrievedAt descending, snapshot.SnapshotVersion descending, snapshot.Id
                               select new { identity.CanonicalRecordingId, identity.ProviderId, identity.ExternalId, snapshot.PayloadJson })
            .ToArrayAsync(token);
        var snapshotsByRecording = snapshots.ToLookup(item => item.CanonicalRecordingId);
        for (var index = 0; index < candidates.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var candidate = candidates[index];
            if (!candidate.RecordingId.HasValue) continue;
            foreach (var snapshot in snapshotsByRecording[candidate.RecordingId.Value])
            {
                try
                {
                    var stored = TrackIdentityService.ReadDisplaySong(snapshot.PayloadJson, snapshot.ProviderId, snapshot.ExternalId);
                    if (stored == null) continue;
                    stored.Container = candidate.Song.Container;
                    foreach (var pair in candidate.Song.ProviderIds.Where(pair => pair.Value.Length > 0)) stored.ProviderIds.TryAdd(pair.Key, pair.Value);
                    candidates[index] = candidate with { Song = stored };
                    break;
                }
                catch (JsonException) { }
            }
        }
    }

    // The library index has no year, track or disc numbers, so the few library examples read them from Jellyfin. In
    // front of another server there is no Jellyfin to ask.
    private async Task AddLibraryNumbersAsync(ProtocolExecutionContext context, List<Example> chosen, IHeaderDictionary? headers, CancellationToken token)
    {
        var ids = chosen.Where(item => item.LibraryTrackId.HasValue && !string.IsNullOrEmpty(item.Song.Id) &&
            (item.Song.Year == null || item.Song.Track == null)).Select(item => item.Song.Id).Distinct().ToArray();
        if (context.Protocol != ProtocolKind.Jellyfin || jellyfin == null || headers == null || ids.Length == 0) return;
        try
        {
            var (body, status) = await jellyfin.GetJsonAsync("Items", new()
            {
                ["Ids"] = string.Join(',', ids),
                ["UserId"] = context.VerifiedBackendPrincipalId,
                ["Limit"] = ids.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }, headers, token);
            using (body)
            {
                if (status is < 200 or >= 300 || body?.RootElement.ValueKind != JsonValueKind.Object ||
                    !body.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array) return;
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("Id", out var id) || id.ValueKind != JsonValueKind.String) continue;
                    foreach (var example in chosen.Where(example => example.LibraryTrackId.HasValue &&
                        string.Equals(example.Song.Id, id.GetString(), StringComparison.OrdinalIgnoreCase)))
                    {
                        example.Song.Track ??= Number(item, "IndexNumber");
                        example.Song.DiscNumber ??= Number(item, "ParentIndexNumber");
                        example.Song.Year ??= Number(item, "ProductionYear");
                    }
                }
            }
        }
        catch (Exception error) when (error is HttpRequestException or JsonException ||
            error is OperationCanceledException && !token.IsCancellationRequested)
        { }
    }

    private static List<Example> SelectExamples(List<Example> candidates, int perKind)
    {
        var selected = new List<Example>();
        foreach (var kind in new[] { "album", "multi-disc", "compilation", "single" })
            selected.AddRange(candidates.Where(item => !selected.Contains(item) && Kind(item.Song) == kind).Take(perKind).ToArray());
        selected.AddRange(candidates.Where(item => !selected.Contains(item)).Take(4 * perKind - selected.Count).ToArray());
        return selected;
    }

    private static string Kind(Song song) => song.AlbumArtist?.Equals("Various Artists", StringComparison.OrdinalIgnoreCase) == true ? "compilation" :
        song.TotalDiscs > 1 || song.DiscNumber > 1 ? "multi-disc" :
        string.IsNullOrWhiteSpace(song.Album) || song.TotalTracks == 1 ? "single" : "album";

    private static int? Number(JsonElement item, string name) => item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number > 0 ? number : null;

    private static string Extension(string path) => string.IsNullOrWhiteSpace(Path.GetExtension(path)) ? "flac" : Path.GetExtension(path).TrimStart('.');
}
