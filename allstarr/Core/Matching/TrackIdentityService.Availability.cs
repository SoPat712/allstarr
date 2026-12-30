using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed partial class TrackIdentityService
{
    public async Task RememberPlaybackMetadataAsync(ProviderExecutionContext execution, ProviderExternalResourceId track,
        allstarr.Models.Domain.Song song, CancellationToken cancellationToken = default)
    {
        EnsureStorageReady();
        ThrowIfUnavailable(execution, cancellationToken);
        execution.RequireResourceOwner(track, ProviderResourceKind.Track);
        if (execution.Actor.EffectiveUserId is not { } user || execution.Actor.BackendPrincipal is not { } backend ||
            string.IsNullOrWhiteSpace(song.Title) || string.IsNullOrWhiteSpace(song.Artist)) return;
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var account = await ValidateExecutionContextAsync(db, execution, cancellationToken);
        var link = await ResolveCoreAsync(db, track, account?.Id, cancellationToken);
        if (link == null || link.Verification != ProviderIdentityVerification.Verified || link.VerificationMethod is "automatic-suggestion" or "manual-released" or "manual-replaced" or "superseded") return;
        var accountId = link.Scope == ProviderIdentityScope.Account ? account?.Id : null;
        var description = SongDescription.Of(song);
        var hash = CanonicalCatalogKeys.Hash(track.Value);
        var learned = false;
        foreach (var kind in new[] { "playback-metadata", "track" })
        {
            var stored = db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == user &&
                item.ProviderId == track.ProviderId && item.ProviderAccountId == accountId &&
                item.ResourceKind == kind && item.ExternalIdHash == hash);
            var previous = await stored.OrderByDescending(item => item.SnapshotVersion).FirstOrDefaultAsync(cancellationToken);
            if (kind == "track" && previous != null && TrackSnapshotMetadata.HasDisplayLabels(previous.PayloadJson))
            {
                learned |= await CompleteDescriptionAsync(db, previous, description, cancellationToken);
                continue;
            }
            // Two callers often know a song a little differently, one with its ISRC and one without. What is known
            // stays, and a description the song already had isn't stored again. Otherwise the two take turns, and one
            // song fills the database with thousands of versions that say the same.
            var known = SongDescription.Read(previous?.PayloadJson);
            var payload = JsonSerializer.Serialize(description.With(known));
            if (previous != null && previous.ProviderTrackIdentityId == link.LinkId)
            {
                var payloadHash = CanonicalCatalogKeys.Hash(payload);
                if (previous.PayloadSha256 == payloadHash) continue;
                if (known != null && JsonSerializer.Serialize(known.With(description)) == JsonSerializer.Serialize(known) &&
                    await stored.AnyAsync(item => item.PayloadSha256 == payloadHash && item.ProviderTrackIdentityId == link.LinkId, cancellationToken)) continue;
            }
            learned = true;
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = user,
                ProviderAccountId = accountId,
                ProviderTrackIdentityId = link.LinkId,
                BackendInstanceId = backend.BackendInstanceId,
                BackendPrincipalId = backend.PrincipalId,
                Protocol = backend.BackendType,
                ProviderId = track.ProviderId,
                ResourceKind = kind,
                ExternalIdHash = hash,
                SnapshotVersion = (previous?.SnapshotVersion ?? 0) + 1,
                ProviderRevision = "playback:" + (account?.Revision ?? 0),
                PayloadJson = payload,
                PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
                CorrelationId = execution.CorrelationId,
                RetrievedAt = _clock.UtcNow
            });
        }
        if (!learned) return;
        await db.SaveChangesAsync(cancellationToken);
        await LinkLibraryRecordingsAsync(execution.Actor, execution.CorrelationId, link.CanonicalRecordingId,
            cancellationToken: cancellationToken);
    }

    // A copy joined to a known song is first described by that song's title, artist and length alone, and lists show that
    // first description. What its own source says later fills it in where it is, so decisions made about it still stand.
    private static async Task<bool> CompleteDescriptionAsync(AllstarrDbContext db, ExternalMetadataSnapshotRecord first,
        SongDescription description, CancellationToken cancellationToken)
    {
        if (!first.ProviderRevision.StartsWith("playback:", StringComparison.Ordinal) || SongDescription.Read(first.PayloadJson) is not { } known) return false;
        var complete = JsonSerializer.Serialize(known.With(description));
        if (complete == JsonSerializer.Serialize(known)) return false;
        return await db.ExternalMetadataSnapshots.Where(item => item.Id == first.Id).ExecuteUpdateAsync(set => set
            .SetProperty(item => item.PayloadJson, complete)
            .SetProperty(item => item.PayloadSha256, CanonicalCatalogKeys.Hash(complete)), cancellationToken) > 0;
    }

    // What a source said about a song. The names and their order are what is stored.
    private sealed record SongDescription(string Title, string Artist, List<string>? Artists, List<string>? ArtistAliases,
        string? AlbumArtist, List<allstarr.Models.Domain.Artist>? AlbumArtists, string? Album, string? Genre, List<string>? Genres,
        string? ArtistId, List<string>? ArtistIds, string? Isrc, long? DurationMilliseconds, int? ExplicitContentLyrics)
    {
        public static SongDescription Of(allstarr.Models.Domain.Song song) => new(song.Title, song.Artist, song.Artists, song.ArtistAliases,
            song.AlbumArtist, song.AlbumArtists, song.Album, song.Genre, song.Genres, song.ArtistId, song.ArtistIds, song.Isrc,
            song.PreciseDuration is { } precise ? (long)precise.TotalMilliseconds : song.Duration is { } seconds ? seconds * 1000L : null,
            song.ExplicitContentLyrics);

        public static SongDescription? Read(string? payload)
        {
            if (payload == null) return null;
            try { return JsonSerializer.Deserialize<SongDescription>(payload); }
            catch (JsonException) { return null; }
        }

        // This description with its gaps filled from another one of the same song.
        public SongDescription With(SongDescription? other)
        {
            if (other == null || !Title.Equals(other.Title, StringComparison.Ordinal) || !Artist.Equals(other.Artist, StringComparison.Ordinal)) return this;
            var sameArtists = Artists is not { Count: > 0 } || other.Artists != null && Artists.SequenceEqual(other.Artists);
            return this with
            {
                Artists = Either(Artists, other.Artists),
                ArtistAliases = Either(ArtistAliases, other.ArtistAliases),
                AlbumArtist = Either(AlbumArtist, other.AlbumArtist),
                AlbumArtists = Either(AlbumArtists, other.AlbumArtists),
                Album = Either(Album, other.Album),
                Genre = Either(Genre, other.Genre),
                Genres = Either(Genres, other.Genres),
                ArtistId = sameArtists ? Either(ArtistId, other.ArtistId) : ArtistId,
                ArtistIds = sameArtists && ArtistIds?.Any(id => !string.IsNullOrEmpty(id)) != true ? Either(null, other.ArtistIds) ?? ArtistIds : ArtistIds,
                Isrc = Either(Isrc, other.Isrc),
                DurationMilliseconds = DurationMilliseconds ?? other.DurationMilliseconds,
                ExplicitContentLyrics = ExplicitContentLyrics ?? other.ExplicitContentLyrics
            };
        }

        private static string? Either(string? value, string? other) => !string.IsNullOrEmpty(value) || string.IsNullOrEmpty(other) ? value : other;
        private static List<T>? Either<T>(List<T>? value, List<T>? other) => value is { Count: > 0 } || other is not { Count: > 0 } ? value : other;
    }

    public async Task<ProviderRecordingAvailabilityRequest?> GetRecordingAvailabilityAsync(
        ProviderExecutionContext execution, string publicId, CancellationToken cancellationToken = default)
    {
        EnsureStorageReady();
        ThrowIfUnavailable(execution, cancellationToken);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var account = await ValidateExecutionContextAsync(db, execution, cancellationToken);
        var recording = await FindRecordingByPublicIdAsync(db, execution.Actor, publicId, cancellationToken);
        if (recording == null) return null;
        // What a recording is known by is read from every source the listener can use, not only the one asking: a song
        // first played from a source that needs an account is remembered under that account, and the search for it at
        // another source asks with that other source's account. Another listener's personal accounts stay out.
        var userId = execution.Actor.EffectiveUserId;
        var links = await db.ProviderTrackIdentities.AsNoTracking().Where(item =>
            item.CanonicalRecordingId == recording.Id && item.ResourceKind == ProviderResourceKind.Track &&
            (item.Scope == ProviderIdentityScope.Catalog || account != null && item.ProviderAccountId == account.Id ||
             userId != null && db.ProviderAccounts.Any(usable => usable.Id == item.ProviderAccountId && usable.Enabled &&
                 (usable.OwnerUserId == null || usable.OwnerUserId == userId))))
            .ToArrayAsync(cancellationToken);
        if (await HasAvailabilityAuthorityConflictAsync(db, links, execution.Actor.EffectiveUserId, cancellationToken)) return null;
        var linkIds = links.Select(item => item.Id).ToArray();
        // The copy asked for describes itself best: the same recording on another album has that album's facts.
        var askedIds = links.Where(item => publicId.EndsWith("-song-" + item.ExternalId, StringComparison.Ordinal))
            .Select(item => item.Id).ToHashSet();
        var linkAccounts = links.Where(item => item.ProviderAccountId != null).Select(item => item.ProviderAccountId!.Value).ToHashSet();
        var snapshots = (await db.ExternalMetadataSnapshots.AsNoTracking().Where(item =>
            item.ProviderTrackIdentityId != null && linkIds.Contains(item.ProviderTrackIdentityId.Value))
            .OrderByDescending(item => item.RetrievedAt).ToArrayAsync(cancellationToken))
            .Where(item => item.ProviderAccountId == null || linkAccounts.Contains(item.ProviderAccountId.Value))
            .OrderByDescending(item => askedIds.Contains(item.ProviderTrackIdentityId!.Value)).ToArray();
        var isrcs = recording.Identifiers.Where(item => item.Kind == RecordingIdentifierKinds.Isrc)
            .OrderBy(item => item.CreatedAt).Select(item => item.Value).ToArray();
        var verified = links.Where(item => item.Verification == ProviderIdentityVerification.Verified &&
            CatalogIdentityPolicy.IsPlaybackEligible(item)).ToArray();
        var verifiedIds = verified.Select(item => item.Id).ToHashSet();
        // The sources already linked for the asking account: another account's link doesn't route through this one.
        var providerIds = verified.Where(item => item.Scope == ProviderIdentityScope.Catalog ||
                account != null && item.ProviderAccountId == account.Id && execution.Policy.AllowsProvider(item.ProviderId))
            .GroupBy(item => item.ProviderId)
            .ToDictionary(group => group.Key, group => CatalogIdentityPolicy.OrderForPlayback(group).First().ExternalId);
        foreach (var snapshot in snapshots.Where(item => verifiedIds.Contains(item.ProviderTrackIdentityId!.Value)))
        {
            try
            {
                using var document = JsonDocument.Parse(snapshot.PayloadJson);
                var root = document.RootElement;
                JsonElement Property(string name, JsonElement element) => element.ValueKind == JsonValueKind.Object
                    ? element.EnumerateObject().FirstOrDefault(item => item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value : default;
                string? Text(string name) => Property(name, root) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
                long? Number(string name) => Property(name, root) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;
                var artists = new List<string>();
                if (Text("artist") is { Length: > 0 } artist) artists.Add(artist);
                if (Property("artists", root) is { ValueKind: JsonValueKind.Array } credits)
                    foreach (var credit in credits.EnumerateArray())
                    {
                        var name = credit.ValueKind == JsonValueKind.String ? credit.GetString() :
                            Property("name", credit) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(name)) artists.Add(name);
                    }
                var title = string.IsNullOrWhiteSpace(recording.Title) ? Text("title") : recording.Title;
                if (string.IsNullOrWhiteSpace(title) || artists.Count == 0) continue;
                var own = Text("isrc");
                string[] codes = isrcs.Length == 0 ? own == null ? [] : [own]
                    : [.. isrcs.OrderByDescending(value => value.Equals(own, StringComparison.OrdinalIgnoreCase))];
                return new(recording.Id.ToString("D"), title, artists.Distinct().ToArray(), codes.FirstOrDefault(),
                    recording.DurationMilliseconds ?? Number("durationMilliseconds") ?? Number("durationMs") ?? Number("duration") * 1000,
                    providerIds)
                {
                    ExplicitContentLyrics = recording.IsExplicit is { } isExplicit ? isExplicit ? 1 : 0 :
                        (int?)Number("explicitContentLyrics"),
                    Album = Text("album"),
                    Isrcs = codes
                };
            }
            catch (JsonException) { }
        }
        return null;
    }

    private static async Task<bool> HasAvailabilityAuthorityConflictAsync(AllstarrDbContext db,
        IReadOnlyList<ProviderTrackIdentityRecord> links, Guid? userId, CancellationToken cancellationToken)
    {
        if (links.Any(item => item.Verification == ProviderIdentityVerification.Pinned ||
                item.VerificationMethod is ManualTrackAuthorityPolicy.ReleasedProviderVerificationMethod or
                    ManualTrackAuthorityPolicy.ReplacedProviderVerificationMethod)) return true;
        var ids = links.Select(item => item.Id).ToArray();
        var hashes = links.Select(item => item.ExternalIdHash).ToArray();
        return await db.ManualTrackOverrides.AsNoTracking().AnyAsync(item => item.RevokedAt == null &&
            (item.OwnerUserId == null || item.OwnerUserId == userId) &&
            (hashes.Contains(item.SourceExternalIdHash) || db.ExternalMetadataSnapshots.Any(snapshot =>
                snapshot.Id == item.ExternalSnapshotId && snapshot.ProviderTrackIdentityId != null &&
                ids.Contains(snapshot.ProviderTrackIdentityId.Value))), cancellationToken);
    }
}
