using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Providers.Apple;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <summary>A person's own answer for one service album: the same album as the library one, or not. Household fixes come from administrators.</summary>
public sealed record LibraryAlbumFix(string ProviderId, string AlbumId, bool Same, bool Household)
{
    /// <summary>An answer about a release covers it on each of its service's sources.</summary>
    internal bool Covers(string providerId, string albumId) => ServiceCatalog.Same(ProviderId, AlbumId, providerId, albumId);
}

/// <summary>
/// People's "Same album" and "Not the same" answers, kept per library album. An administrator's answer applies to the
/// whole household, anyone else's only to them, and a person's own answer wins over the household's. Each is kept under
/// the album's MusicBrainz release as well: an album whose folder is renamed comes back with a new id.
/// </summary>
public sealed class LibraryAlbumLinks(IDbContextFactory<AllstarrDbContext> factory, IBackendLibraryAccessResolver libraryAccess,
    IPlatformClock clock, IProviderRegistry? registry = null)
{
    private const string FixKind = "library-album-fix";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private sealed record Saved(string ProviderId, string AlbumId, bool Same);

    /// <summary>
    /// The answers this listener goes by for several library albums in one read, keyed by the album id as given; albums
    /// nobody answered for are absent. Callers have already found that the listener may read the albums.
    /// </summary>
    /// <param name="releaseOf">An album's MusicBrainz release, whose answers count where the album's own id has none.</param>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<LibraryAlbumFix>>> ReadAsync(ProtocolExecutionContext context,
        IReadOnlyCollection<string> libraryAlbumIds, CancellationToken token = default, Func<string, string?>? releaseOf = null)
    {
        var result = new Dictionary<string, IReadOnlyList<LibraryAlbumFix>>(StringComparer.Ordinal);
        if (context.Actor?.EffectiveUserId is not { } owner || owner == Guid.Empty || libraryAlbumIds.Count == 0) return result;
        var albums = libraryAlbumIds.Distinct(StringComparer.Ordinal).Select(id => (Id: id, Places: Places(id, releaseOf?.Invoke(id))
            .Select(place => (Mine: Key(context, place, false), House: Key(context, place, true))).ToArray())).ToArray();
        await using var db = await factory.CreateDbContextAsync(token);
        var saved = await AllstarrSnapshots.LatestPayloadsAsync(db, owner, FixKind, [.. albums.SelectMany(album => album.Places, (_, place) => place.Mine)],
            [.. albums.SelectMany(album => album.Places, (_, place) => place.House)], token);
        foreach (var album in albums)
        {
            var fixes = new List<LibraryAlbumFix>();
            foreach (var fix in album.Places.SelectMany(place => Parse(saved.GetValueOrDefault(place.Mine), false))
                         .Concat(album.Places.SelectMany(place => Parse(saved.GetValueOrDefault(place.House), true))))
                if (!fixes.Any(given => given.Covers(fix.ProviderId, fix.AlbumId))) fixes.Add(fix);
            if (fixes.Count > 0) result[album.Id] = fixes;
        }
        return result;
    }

    /// <summary>
    /// Saves a person's "same album" (true) or "not the same" (false) answer; null takes it back. An administrator's
    /// counts for the household unless <paramref name="household"/> says it is only for them; nobody else's ever does.
    /// </summary>
    public async Task<bool> SetAsync(Guid owner, string libraryAlbumId, string providerId, string albumId, bool? same, CancellationToken token = default,
        bool household = true, string? release = null)
    {
        if (string.IsNullOrWhiteSpace(libraryAlbumId) || string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(albumId) || albumId.Length > 300)
            return false;
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return false;
        var shared = household && access.Context.Principal?.IsAdministrator == true;
        var provider = AppleMusicClient.NormalizeProviderId(providerId);
        provider = registry?.ResolveProviderId(provider) ?? provider;
        await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            foreach (var place in Places(libraryAlbumId, release))
            {
                var key = Key(access.Context, place, shared);
                // Versions count per person, so a household row continues this administrator's own numbering.
                var numbered = await AllstarrSnapshots.LatestAsync(db, owner, FixKind, key, token);
                var previous = shared ? await AllstarrSnapshots.LatestHouseholdAsync(db, FixKind, key, token) : numbered;
                var fixes = Parse(previous?.PayloadJson, shared).Where(fix => !fix.Covers(provider, albumId))
                    .Select(fix => new Saved(fix.ProviderId, fix.AlbumId, fix.Same)).ToList();
                if (same is { } value) fixes.Add(new(provider, albumId, value));
                await AllstarrSnapshots.SaveAsync(db, access.Context, FixKind, key, fixes, "fix", numbered, clock.UtcNow, token);
            }
            return true;
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Keeps answers given before they were saved by release under it too. A release that has had answers of its own, also
    /// ones taken back since, is left as it is.
    /// </summary>
    internal async Task KeepByReleaseAsync(ProtocolExecutionContext context, string libraryAlbumId, string release, CancellationToken token)
    {
        if (Places(libraryAlbumId, release) is not [var album, var byRelease]) return;
        var owner = context.RequireActor().EffectiveUserId!.Value;
        await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            foreach (var household in new[] { false, true })
            {
                Task<ExternalMetadataSnapshotRecord?> LatestAsync(string place) => household
                    ? AllstarrSnapshots.LatestHouseholdAsync(db, FixKind, Key(context, place, true), token)
                    : AllstarrSnapshots.LatestAsync(db, owner, FixKind, Key(context, place, false), token);
                if (await LatestAsync(album) is not { } given || Parse(given.PayloadJson, household) is not { Length: > 0 } fixes ||
                    await LatestAsync(byRelease) != null) continue;
                await AllstarrSnapshots.SaveAsync(db, context, FixKind, Key(context, byRelease, household),
                    fixes.Select(fix => new Saved(fix.ProviderId, fix.AlbumId, fix.Same)), "fix", null, clock.UtcNow, token);
            }
        }
        finally { Gate.Release(); }
    }

    /// <summary>One spelling for a media server album id, with or without dashes.</summary>
    internal static string IdKey(string id) => Guid.TryParse(id, out var parsed) ? parsed.ToString("N") : id;

    // What an album's answers are kept under: its id, and its MusicBrainz release when the library knows it.
    private static string[] Places(string libraryAlbumId, string? release) =>
        Guid.TryParse(release, out var id) ? [libraryAlbumId, $"release:{id:N}"] : [libraryAlbumId];

    // A person's own rows are told apart by their owner.
    private static string Key(ProtocolExecutionContext context, string libraryAlbumId, bool household) => CanonicalCatalogKeys.Hash(JsonSerializer.Serialize(new
    {
        context.Protocol,
        context.BackendInstanceId,
        Household = household,
        Album = IdKey(libraryAlbumId)
    }));

    private static LibraryAlbumFix[] Parse(string? payload, bool household)
    {
        if (payload == null) return [];
        try { return [.. (JsonSerializer.Deserialize<Saved[]>(payload) ?? []).Select(fix => new LibraryAlbumFix(fix.ProviderId, fix.AlbumId, fix.Same, household))]; }
        catch (JsonException) { return []; }
    }
}
