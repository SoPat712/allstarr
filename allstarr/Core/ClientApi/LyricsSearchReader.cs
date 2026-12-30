using System.Text.Json;
using System.Diagnostics;
using allstarr.Core.Capabilities;
using allstarr.Services.Jellyfin;
using allstarr.Core.Matching;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Routing;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace allstarr.Core.ClientApi;

public sealed class LyricsSearchReader(LyricsSearchIndex index, IDbContextFactory<AllstarrDbContext> factory,
    IBackendLibraryAccessResolver libraries, IEffectiveProviderPolicyResolver policies, IProtocolProviderGateway providers, IProviderRouter router, JellyfinProxyService jellyfin, RecordingKeptFiles kept, ILogger<LyricsSearchReader> logger,
    LyricsSearchChanges changes, IRuntimeSettingsChangeSignal settings, LyricsSearchOrder order)
{
    // A title search on the listener's services orders equal hits; the first search for a line may not wait for it.
    private static readonly TimeSpan OrderWait = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// Fills <paramref name="libraryItems"/>, by id, with the library songs among the hits as the media server gives them with
    /// <paramref name="fields"/>.
    /// </summary>
    internal Task<LyricsSearchResponse> ReadAsync(HttpContext http, ProtocolExecutionContext execution, string query, int limit,
        string fields, IDictionary<string, JsonElement> libraryItems)
        => ReadAsync(http, execution, query, limit, false, (fields, libraryItems));

    internal Task WarmAsync(ProtocolExecutionContext execution) => ReadAsync(new DefaultHttpContext(), execution, "", 1, true, null);

    private async Task<LyricsSearchResponse> ReadAsync(HttpContext http, ProtocolExecutionContext execution, string query, int limit, bool warmOnly,
        (string Fields, IDictionary<string, JsonElement> Items)? library)
    {
        using var matching = RequestTiming.Current?.Stage("match");
        var total = Stopwatch.StartNew();
        var stage = Stopwatch.StartNew();
        void Timed(string name)
        {
            logger.LogDebug("Lyrics search stage {Stage}: {ElapsedMs:F2} ms", name, stage.Elapsed.TotalMilliseconds);
            stage.Restart();
        }
        var token = execution.CancellationToken;
        var owner = execution.RequireActor().EffectiveUserId!.Value;
        var policy = execution.Policy ?? await policies.ResolveForUserAsync(owner, token);
        Timed("policy");
        var documents = await index.SnapshotAsync(execution);
        Timed("snapshot");
        if (documents.Count == 0) return new([], false);
        var access = documents.Any(document => document.Song.IsLocal)
            ? await libraries.ResolveAsync(execution, token) : BackendLibraryAccess.Unavailable;
        Timed("library-permissions");
        var cacheKey = (typeof(LyricsSearchReader), execution.Protocol, execution.BackendInstanceId,
            execution.VerifiedBackendPrincipalId, owner, execution.Principal!.IsAdministrator,
            JsonSerializer.Serialize(policy, ClientApiContract.JsonOptions),
            JsonSerializer.Serialize(access, ClientApiContract.JsonOptions), documents, changes.Version, settings.Version);
        var cached = index.ListenerCache.Get<Visibility>(cacheKey);
        RequestTiming.Current?.NoteCache(cached != null);
        await using var db = await factory.CreateDbContextAsync(token);
        if (cached == null)
        {
            cached = await ReadVisibilityAsync(db, execution, owner, policy, access, documents, Timed);
            index.ListenerCache.Set(cacheKey, cached, new MemoryCacheEntryOptions
            {
                Size = Math.Max(1, cached.Documents.Count + cached.PlayableRecordings.Count),
                AbsoluteExpirationRelativeToNow = LyricsSearchIndex.ListenerViewLifetime
            });
        }
        else Timed("visibility-cache");
        if (warmOnly) return new([], false);
        var rows = await db.RecordingLyricsChoices.AsNoTracking().Where(choice => choice.RevokedAt == null &&
            (choice.OwnerUserId == owner || choice.OwnerUserId == null)).ToArrayAsync(token);
        var choices = rows.GroupBy(choice => choice.CanonicalRecordingId).ToDictionary(group => group.Key,
            group => group.OrderByDescending(choice => choice.OwnerUserId == owner).First().SourceId);
        var automatic = await db.RecordingLyricsRefreshes.AsNoTracking().Where(item => item.OwnerUserId == owner && item.SourceId != "")
            .Select(item => new { item.CanonicalRecordingId, item.SourceId }).ToArrayAsync(token);
        foreach (var choice in automatic)
            if (policy.IsAutomatic(LyricsVersions.ProviderId(choice.SourceId))) choices.TryAdd(choice.CanonicalRecordingId, choice.SourceId);
        Timed("choices");
        var take = Math.Max(limit + 1, 32);
        while (true)
        {
            var result = await index.SearchAsync(execution, query, take, cached.Documents, policy, choices);
            Timed("index");
            var items = await ReadLibraryItemsAsync(http, execution, result.Results.Where(hit => !hit.IsExternal).ToArray(), library?.Fields);
            if (library is { } read)
                foreach (var item in items)
                    if (item.TryGetProperty("Id", out var id) && id.GetString() is { } itemId) read.Items[itemId] = item;
            Timed("backend-items");
            var keptRecordings = await FindKeptAsync(execution, cacheKey, result.Results.Where(hit => hit.IsExternal)
                .Select(hit => cached.ByItem[hit.ItemId]).Where(document => document.Song.ExternalProvider == "allstarr" &&
                    document.RecordingId.HasValue && !cached.PlayableRecordings.Contains(document.RecordingId.Value))
                .Select(document => document.RecordingId!.Value).Distinct());
            Timed("kept-batch");
            var accessible = new List<LyricsSearchResult>();
            foreach (var hit in result.Results)
            {
                if (hit.IsExternal)
                {
                    var document = cached.ByItem[hit.ItemId];
                    if (document.Song.ExternalProvider != "allstarr" || document.RecordingId is { } recording &&
                        (cached.PlayableRecordings.Contains(recording) || keptRecordings.Contains(recording)))
                        accessible.Add(hit);
                    continue;
                }
                var item = items.FirstOrDefault(item => item.TryGetProperty("Id", out var id) && ItemLyricsReader.SameNativeItem(id.GetString(), hit.ItemId));
                if (item.ValueKind != JsonValueKind.Object) continue;
                accessible.Add(hit with { AlbumId = item.TryGetProperty("AlbumId", out var album) && album.ValueKind == JsonValueKind.String ? album.GetString() : null });
            }
            Timed("access-filter");
            accessible = OneHitPerRecording(accessible, cached.ByItem);
            if (accessible.Count > limit || !result.Truncated)
            {
                // Hits matching the line about equally well (a song and its covers) are ordered by which one is the listener's or best known.
                var best = accessible.FirstOrDefault()?.Score ?? 0;
                var ordered = await order.OrderAsync(execution, accessible, hit => best >= 0.8 && hit.Score >= best - 0.05,
                    hit => new(hit.Title, hit.Artist, !hit.IsExternal), OrderWait);
                Timed("order");
                logger.LogDebug("Lyrics search total: {ElapsedMs:F2} ms; returned {Count}", total.Elapsed.TotalMilliseconds, Math.Min(limit, accessible.Count));
                return new(ordered.Take(limit).ToArray(), accessible.Count > limit);
            }
            take = Math.Min(cached.Documents.Count, take * 2);
        }
    }

    // The songs whose lyrics this listener may find, and the recordings one of their services can play.
    private async Task<Visibility> ReadVisibilityAsync(AllstarrDbContext db, ProtocolExecutionContext execution, Guid owner,
        EffectiveProviderPolicySnapshot policy, BackendLibraryAccess access, IReadOnlyList<IndexedLyricsDocument> documents, Action<string> timed)
    {
        var token = execution.CancellationToken;
        var native = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (documents.Any(document => document.Song.IsLocal))
        {
            native = (await LibraryTrackAccess.Query(db, execution, access).Select(track => track.BackendItemId)
                .Distinct().ToArrayAsync(token)).Select(LibraryItemAccess.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        timed("native-access");
        var playable = documents.Any(document => !document.Song.IsLocal)
            ? (await providers.GetPlayableProviderOrderAsync(execution.RequireActor(), token)).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        timed("playable-providers");
        var canonicalIds = documents.Where(document => document.Song.ExternalProvider == "allstarr" && document.RecordingId.HasValue)
            .Select(document => document.RecordingId!.Value).Distinct().ToArray();
        var playableRecordings = (await db.ProviderTrackIdentities.AsNoTracking().Where(link => canonicalIds.Contains(link.CanonicalRecordingId) &&
            link.ResourceKind == ProviderResourceKind.Track && link.Verification == ProviderIdentityVerification.Verified &&
            link.VerificationMethod != "automatic-suggestion" && link.VerificationMethod != "source-snapshot-hash" &&
            link.VerificationMethod != CatalogIdentityPolicy.SupersededVerificationMethod &&
            link.VerificationMethod != ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod &&
            link.VerificationMethod != ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod && playable.Contains(link.ProviderId) &&
            (link.Scope == ProviderIdentityScope.Catalog || db.ProviderAccounts.Any(account => account.Id == link.ProviderAccountId && account.Enabled &&
                (account.OwnerUserId == null || account.OwnerUserId == owner)))).Select(link => link.CanonicalRecordingId).Distinct().ToArrayAsync(token)).ToHashSet();
        timed("playable-recordings");
        var availableSources = new Dictionary<string, string>(StringComparer.Ordinal) { ["backend"] = "public", ["kept"] = "public" };
        foreach (var source in documents.Select(document => LyricsVersions.ProviderId(document.Source)).Distinct(StringComparer.Ordinal)
                     .Where(source => source is not ("backend" or "kept") && policy.IsEnabled(source)))
        {
            var plan = await router.PlanAsync<IProviderLyricsCapability>(LyricsSearchIndex.SourceRequest(execution, source));
            if (plan.Candidates.FirstOrDefault() is { } candidate)
                availableSources[source] = LyricsSearchIndex.AccountProvenance(candidate.Context.Account);
        }
        timed("source-plans");
        var visible = documents.Where(document => availableSources.TryGetValue(LyricsVersions.ProviderId(document.Source), out var provenance) && provenance == document.Provenance && policy.Includes(document.Song) &&
            (document.Song.IsLocal ? native.Contains(LibraryItemAccess.Key(document.ItemId)) :
                (document.Owner == owner || document.PublicCatalog && document.SharedSource) && document.Song.ExternalProvider is { } provider && (provider == "allstarr" && document.RecordingId.HasValue || policy.IsEnabled(provider) && playable.Contains(provider)))).ToArray();
        timed("visible-documents");
        return new(visible, playableRecordings, visible.GroupBy(document => document.ItemId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal));
    }

    // The media server's own answer for the hits, which leaves out what the listener can't see.
    private async Task<List<JsonElement>> ReadLibraryItemsAsync(HttpContext http, ProtocolExecutionContext execution,
        IReadOnlyList<LyricsSearchResult> hits, string? fields)
    {
        var items = new List<JsonElement>();
        foreach (var batch in hits.Chunk(100))
        {
            var parameters = new Dictionary<string, string>
            {
                ["ids"] = string.Join(',', batch.Select(hit => hit.ItemId)),
                ["UserId"] = execution.VerifiedBackendPrincipalId,
                ["Fields"] = "Album,AlbumId,AlbumArtist,Artists",
                ["IncludeItemTypes"] = "Audio"
            };
            if (fields != null)
            {
                parameters["Fields"] += "," + fields;
                parameters["enableUserData"] = "true";
            }
            var (body, status) = await jellyfin.GetJsonAsync("Items", parameters, http.Request.Headers, execution.CancellationToken);
            using (body)
            {
                if (status is 400 or 401 or 403 or 404) continue;
                if (status != 200 || body == null) throw new HttpRequestException("Library visibility is unavailable.");
                if (body.RootElement.TryGetProperty("Items", out var values) && values.ValueKind == JsonValueKind.Array)
                    items.AddRange(values.EnumerateArray().Where(item => item.TryGetProperty("Type", out var type) && type.GetString() == "Audio").Select(item => item.Clone()));
            }
        }
        return items;
    }

    // Of these recordings, the ones whose file is kept, remembered for as long as the listener's view.
    private async Task<HashSet<Guid>> FindKeptAsync(ProtocolExecutionContext execution, object view, IEnumerable<Guid> recordings)
    {
        var found = new HashSet<Guid>();
        var unread = new List<Guid>();
        foreach (var recording in recordings)
        {
            if (!index.ListenerCache.TryGetValue((view, recording), out bool available)) unread.Add(recording);
            else if (available) found.Add(recording);
        }
        if (unread.Count == 0) return found;
        var stored = await kept.FindAvailableAsync(execution.RequireActor(), unread, execution.CancellationToken);
        foreach (var recording in unread)
        {
            index.ListenerCache.Set((view, recording), stored.Contains(recording), new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = LyricsSearchIndex.ListenerViewLifetime
            });
            if (stored.Contains(recording)) found.Add(recording);
        }
        return found;
    }

    // One recording on two services is one hit, by the same proof search uses; the listener's own copy stays when it is one.
    private static List<LyricsSearchResult> OneHitPerRecording(List<LyricsSearchResult> hits,
        IReadOnlyDictionary<string, IndexedLyricsDocument> documents)
    {
        var kept = new List<LyricsSearchResult>();
        foreach (var hit in hits)
        {
            var song = documents.GetValueOrDefault(hit.ItemId)?.Song;
            var twin = song == null ? -1 : kept.FindIndex(other =>
                documents.GetValueOrDefault(other.ItemId)?.Song is { } known && MusicSearchService.SameSearchRecording(known, song));
            if (twin < 0) kept.Add(hit);
            else if (!hit.IsExternal && kept[twin].IsExternal) kept[twin] = hit;
        }
        return kept;
    }

    private sealed record Visibility(IReadOnlyList<IndexedLyricsDocument> Documents, IReadOnlySet<Guid> PlayableRecordings,
        IReadOnlyDictionary<string, IndexedLyricsDocument> ByItem);
}
