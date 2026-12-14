using allstarr.Core.Favorites;
using allstarr.Core.Intelligence;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Local;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists.Smart;

/// <summary>
/// Reads every song a listener's rules may choose from, with the facts rules test, in a handful of SQLite queries over
/// Allstarr's own library index, play history and hearts. The media server is never asked about single songs.
/// Library songs come from the libraries the listener listens to; service songs are the ones they hearted or played.
/// </summary>
public sealed class SmartSongReader(IDbContextFactory<AllstarrDbContext> factory)
{
    // A bound on one evaluation's working set; households beyond it get the first songs by id and a shortfall note.
    public const int MaximumLibrarySongs = 200_000;

    private sealed record PlayFacts(int Count, DateTimeOffset? Last);

    public async Task<IReadOnlyList<SmartSong>> ReadAsync(ProtocolExecutionContext context, BackendLibraryAccess access,
        SmartCriteria criteria, DateTimeOffset now, CancellationToken token)
    {
        var owner = context.Actor?.EffectiveUserId ?? throw new UnauthorizedAccessException();
        var protocol = context.Protocol.ToString().ToLowerInvariant();
        var versions = SmartRules.Conditions(criteria).Any(condition => condition.Field == "version");
        await using var db = await factory.CreateDbContextAsync(token);
        var tracks = SmartRuleEvaluator.PushDown(LibraryTrackAccess.Query(db, context, access), criteria, now);
        var library = await (from track in tracks
                             join recording in db.CanonicalRecordings.AsNoTracking() on track.CanonicalRecordingId equals recording.Id into recordings
                             from recording in recordings.DefaultIfEmpty()
                             orderby track.Id
                             select new
                             {
                                 track.Id,
                                 track.BackendItemId,
                                 track.Title,
                                 track.Artist,
                                 track.Album,
                                 track.AlbumArtist,
                                 track.DurationMilliseconds,
                                 track.Genres,
                                 track.Year,
                                 track.AddedAt,
                                 track.CanonicalRecordingId,
                                 track.Isrc,
                                 Explicit = recording == null ? null : recording.IsExplicit
                             }).Take(MaximumLibrarySongs).ToArrayAsync(token);

        var plays = await ListeningStatsService.CountedPlays(db, new IntelligenceScope(owner, protocol, context.BackendInstanceId))
            .GroupBy(item => new { item.LibraryTrackId, item.CanonicalRecordingId, item.TrackReference })
            .Select(group => new
            {
                group.Key.LibraryTrackId,
                group.Key.CanonicalRecordingId,
                group.Key.TrackReference,
                Count = group.Count(),
                Last = group.Max(item => item.ListenedAt ?? item.StartedAt),
                Title = group.Max(item => item.Title),
                Artist = group.Max(item => item.Artist),
                Album = group.Max(item => item.Album),
                Duration = group.Max(item => item.DurationMilliseconds)
            }).ToArrayAsync(token);
        var byTrack = new Dictionary<Guid, PlayFacts>();
        var byRecording = new Dictionary<Guid, PlayFacts>();
        var byReference = new Dictionary<string, PlayFacts>(StringComparer.Ordinal);
        foreach (var play in plays)
        {
            // Each play counts once: under its library song when it has one, else its recording, else its id.
            if (play.LibraryTrackId is { } track) Add(byTrack, track, play.Count, play.Last);
            else if (play.CanonicalRecordingId is { } recording) Add(byRecording, recording, play.Count, play.Last);
            else Add(byReference, play.TrackReference, play.Count, play.Last);
        }

        var principal = context.VerifiedBackendPrincipalId;
        var localHearts = (await (from state in db.Set<FavoriteStateRecord>().AsNoTracking()
                                  join accepted in db.Set<FavoriteEventRecord>().AsNoTracking() on state.LastEventId equals accepted.Id
                                  where state.OwnerUserId == owner && state.Protocol == protocol && state.BackendInstanceId == context.BackendInstanceId &&
                                        state.IsFavorite && accepted.OwnerUserId == owner && accepted.ItemId == state.ItemId &&
                                        accepted.BackendPrincipalId == principal && accepted.Operation == FavoriteOperation.Favorite &&
                                        !state.ItemId.StartsWith("ext-")
                                  select new { state.ItemId, accepted.CreatedAt }).ToArrayAsync(token))
            .GroupBy(item => ItemKey(item.ItemId)).ToDictionary(group => group.Key, group => group.Max(item => item.CreatedAt), StringComparer.Ordinal);
        var serviceHearts = (await new FavoriteViewReader(factory).ReadAsync(context, token))
            .Where(item => item.Display.Kind == "song" && item.Resource.ResourceKind == Capabilities.ProviderResourceKind.Track).ToArray();

        var rows = new List<SmartSong>();
        var libraryRecordings = new HashSet<Guid>();
        foreach (var copies in library.GroupBy(track => track.BackendItemId, StringComparer.Ordinal))
        {
            var track = copies.First();
            var facts = Merge(copies.Select(copy => byTrack.GetValueOrDefault(copy.Id))
                .Append(track.CanonicalRecordingId is { } id ? byRecording.GetValueOrDefault(id) : null));
            if (track.CanonicalRecordingId is { } recording) libraryRecordings.Add(recording);
            var song = new Song
            {
                Id = track.BackendItemId,
                CanonicalRecordingId = track.CanonicalRecordingId,
                Title = track.Title,
                Artist = track.Artist,
                Album = track.Album ?? "",
                AlbumArtist = track.AlbumArtist,
                Duration = (int?)(track.DurationMilliseconds / 1000),
                Isrc = track.Isrc,
                Year = track.Year,
                IsLocal = true
            };
            var loved = localHearts.TryGetValue(ItemKey(track.BackendItemId), out var lovedAt);
            rows.Add(Row(song, "library", track.AlbumArtist, Split(track.Genres), track.Year, track.AddedAt, facts, loved ? lovedAt : null, track.Explicit, versions));
        }

        var policy = context.Policy;
        var services = new Dictionary<string, SmartSong>(StringComparer.Ordinal);
        foreach (var heart in serviceHearts)
        {
            var song = heart.Song();
            if (song.CanonicalRecordingId is { } recording && libraryRecordings.Contains(recording)) continue;
            var facts = Merge([byReference.GetValueOrDefault(heart.ItemId), song.CanonicalRecordingId is { } id ? byRecording.GetValueOrDefault(id) : null]);
            services[heart.ItemId] = Row(song, song.ExternalProvider ?? "service", heart.Display.AlbumArtists.FirstOrDefault(),
                heart.Display.Genres, heart.Display.Year, null, facts, heart.FavoritedAt, heart.Display.IsExplicit, versions);
        }
        foreach (var play in plays.Where(play => play.LibraryTrackId == null && play.TrackReference.StartsWith("ext-", StringComparison.Ordinal)))
        {
            if (services.ContainsKey(play.TrackReference) || play.CanonicalRecordingId is { } known && libraryRecordings.Contains(known)) continue;
            var parsed = LocalLibraryService.ParseExternalResource(play.TrackReference);
            if (!parsed.isExternal || parsed.type != "song" || string.IsNullOrWhiteSpace(play.Title)) continue;
            var song = new Song
            {
                Id = play.TrackReference,
                ExternalProvider = parsed.provider,
                ExternalId = parsed.externalId,
                CanonicalRecordingId = play.CanonicalRecordingId,
                Title = play.Title,
                Artist = play.Artist ?? "",
                Album = play.Album ?? "",
                Duration = (int?)(play.Duration / 1000),
                IsLocal = false
            };
            var facts = Merge([byReference.GetValueOrDefault(play.TrackReference), play.CanonicalRecordingId is { } id ? byRecording.GetValueOrDefault(id) : null]);
            services[play.TrackReference] = Row(song, parsed.provider!, null, [], null, null, facts, null, null, versions);
        }
        rows.AddRange(services.Values.Where(row => policy == null ||
            policy.IsEnabled(row.Song.ExternalProvider ?? "") && policy.Includes(row.Song)));
        return rows;

        static void Add<TKey>(Dictionary<TKey, PlayFacts> facts, TKey key, int count, DateTimeOffset? last) where TKey : notnull =>
            facts[key] = facts.TryGetValue(key, out var known) ? new(known.Count + count, Later(known.Last, last)) : new(count, last);
    }

    private static PlayFacts Merge(IEnumerable<PlayFacts?> facts) => facts.OfType<PlayFacts>()
        .Aggregate(new PlayFacts(0, null), (total, item) => new(total.Count + item.Count, Later(total.Last, item.Last)));

    private static DateTimeOffset? Later(DateTimeOffset? first, DateTimeOffset? second) =>
        first == null ? second : second == null ? first : first > second ? first : second;

    /// <summary>A service song read from a music service, with no listening facts.</summary>
    internal static SmartSong ServiceRow(Song song) => Row(song, song.ExternalProvider ?? "service", song.AlbumArtist,
        song.Genres.Count > 0 ? song.Genres : song.Genre is { } genre ? [genre] : [], song.Year, null, new(0, null), null, null);

    private static SmartSong Row(Song song, string source, string? albumArtist, IReadOnlyList<string> genres, int? year,
        DateTimeOffset? added, PlayFacts facts, DateTimeOffset? lovedAt, bool? isExplicit, bool readVersions = true)
    {
        // Reading version tags runs several patterns over the title and album, so it happens only when a rule asks.
        string[] versions = readVersions ? FuzzyMatcher.RecordingVersionTags(song.Title).Concat(FuzzyMatcher.RecordingVersionTags(song.Album))
            .Where(tag => !tag.StartsWith("mix:", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToArray() : [];
        return new(song, source, albumArtist, genres, year, added, facts.Count, facts.Last, lovedAt != null, lovedAt,
            isExplicit ?? (song.ExplicitContentLyrics is { } rating ? rating == 1 : null), versions)
        { Keys = PersonalMixRules.IdentityKeys(song).ToArray() };
    }

    private static string[] Split(string? genres) => string.IsNullOrWhiteSpace(genres) ? []
        : genres.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    // Jellyfin writes one id with or without dashes.
    internal static string ItemKey(string id) => Guid.TryParse(id, out var parsed) ? parsed.ToString("N") : id;
}
