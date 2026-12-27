using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Providers.AppleMusicKit;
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
/// whole household, anyone else's only to them, and a person's own answer wins over the household's.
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
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<LibraryAlbumFix>>> ReadAsync(ProtocolExecutionContext context,
        IReadOnlyCollection<string> libraryAlbumIds, CancellationToken token = default)
    {
        var result = new Dictionary<string, IReadOnlyList<LibraryAlbumFix>>(StringComparer.Ordinal);
        if (context.Actor?.EffectiveUserId is not { } owner || owner == Guid.Empty || libraryAlbumIds.Count == 0) return result;
        var albums = libraryAlbumIds.Distinct(StringComparer.Ordinal)
            .Select(id => (Id: id, Mine: Key(context, id, false), House: Key(context, id, true))).ToArray();
        await using var db = await factory.CreateDbContextAsync(token);
        var saved = await AllstarrSnapshots.LatestPayloadsAsync(db, owner, FixKind, [.. albums.Select(album => album.Mine)],
            [.. albums.Select(album => album.House)], token);
        foreach (var album in albums)
        {
            var mine = Parse(saved.GetValueOrDefault(album.Mine), false);
            LibraryAlbumFix[] fixes = [.. mine, .. Parse(saved.GetValueOrDefault(album.House), true)
                .Where(fix => !mine.Any(own => own.Covers(fix.ProviderId, fix.AlbumId)))];
            if (fixes.Length > 0) result[album.Id] = fixes;
        }
        return result;
    }

    /// <summary>
    /// Saves a person's "same album" (true) or "not the same" (false) answer; null takes it back. An administrator's
    /// counts for the household unless <paramref name="household"/> says it is only for them; nobody else's ever does.
    /// </summary>
    public async Task<bool> SetAsync(Guid owner, string libraryAlbumId, string providerId, string albumId, bool? same, CancellationToken token = default,
        bool household = true)
    {
        if (string.IsNullOrWhiteSpace(libraryAlbumId) || string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(albumId) || albumId.Length > 300)
            return false;
        var access = await libraryAccess.ResolveUserAsync(owner, token);
        if (access.Context == null || !access.Access.Succeeded) return false;
        var shared = household && access.Context.Principal?.IsAdministrator == true;
        var provider = AppleMusicClient.NormalizeProviderId(providerId);
        provider = registry?.ResolveProviderId(provider) ?? provider;
        var key = Key(access.Context, libraryAlbumId, shared);
        await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            // Versions count per person, so a household row continues this administrator's own numbering.
            var numbered = await AllstarrSnapshots.LatestAsync(db, owner, FixKind, key, token);
            var previous = shared ? await AllstarrSnapshots.LatestHouseholdAsync(db, FixKind, key, token) : numbered;
            var fixes = Parse(previous?.PayloadJson, shared).Where(fix => !fix.Covers(provider, albumId))
                .Select(fix => new Saved(fix.ProviderId, fix.AlbumId, fix.Same)).ToList();
            if (same is { } value) fixes.Add(new(provider, albumId, value));
            await AllstarrSnapshots.SaveAsync(db, access.Context, FixKind, key, fixes, "fix", numbered, clock.UtcNow, token);
            return true;
        }
        finally { Gate.Release(); }
    }

    /// <summary>One spelling for a media server album id, with or without dashes.</summary>
    internal static string IdKey(string id) => Guid.TryParse(id, out var parsed) ? parsed.ToString("N") : id;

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
