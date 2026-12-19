using System.Text.Json;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Local;
using static allstarr.Core.ClientApiV2.V2TrackReader;

namespace allstarr.Core.ClientApiV2;

/// <summary>
/// Says which library album a service album is. Albums join on their songs only: songs of the service album that are
/// the listener's own songs on a library album of that title, by recording, or every song of the shorter of the two
/// found on the other by title, version and length. Album titles and song counts alone prove nothing (an artist can
/// have two albums of one name), so a library album that only shares the artist and title is offered as one it could be.
/// The other way round, a library album names the service album that holds every one of its songs (<see cref="TwinAsync"/>).
/// </summary>
public sealed class V2LibraryAlbums(ListeningLibraries? libraries = null, MusicCatalogMerge? catalog = null,
    V2LibraryArtists? libraryArtists = null)
{
    private const int Candidates = 20;
    private const int Offered = 5;
    // Copies of one song differ by seconds between pressings and services, as the matcher allows for library copies.
    private const int SameSongSeconds = 12;

    internal sealed record LibrarySong(string Title, string Artist, long? Milliseconds, string? Id = null);

    private sealed record Candidate(Album Album, string? Tag)
    {
        /// <summary>Songs of the service album that are the listener's own songs on this album, by recording.</summary>
        public int Owned { get; set; }

        /// <summary>This album's songs found on the service album by title and length, and how many it has.</summary>
        public int Matched { get; set; }

        public int? Songs { get; set; }

        /// <summary>Whether its songs were read, so they could be compared.</summary>
        public bool Compared { get; set; }

        public bool Proven { get; set; }

        /// <summary>Each shared song: the row's id in the service album's track list, and the listener's own song.</summary>
        public Dictionary<string, string> Pairs { get; } = new(StringComparer.Ordinal);
    }

    internal async Task<(V2AlbumTwinRef? Library, IReadOnlyList<V2AlbumTwinRef>? CouldBe)> IdentifyAsync(HttpContext http,
        ProtocolExecutionContext execution, V2AlbumEndpoints albums, Album album, Func<Task<(Album Album, IReadOnlyList<V2Track> Tracks)>> songs)
    {
        // A service's "Hi, It's Me - EP" is the library's "Hi, It's Me".
        var plain = FuzzyMatcher.WithoutAlbumFormat(album.Title);
        var title = FuzzyMatcher.StripDecorators(plain);
        var artistKey = FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.SplitCredits(album.Artist).FirstOrDefault() ??
            album.Artists.FirstOrDefault()?.Name ?? "");
        if (string.IsNullOrWhiteSpace(title) || artistKey.Length == 0) return (null, null);
        var owned = new List<Candidate>();
        try
        {
            // Only the libraries the listener chose to listen from, as search reads them.
            var narrowed = libraries == null ? null : await libraries.NarrowedAsync(execution, execution.CancellationToken);
            IReadOnlyList<string?> chosen = narrowed is { Count: > 0 } ? [.. narrowed] : [null];
            foreach (var library in chosen)
            {
                var query = new Dictionary<string, string>
                {
                    ["includeItemTypes"] = "MusicAlbum",
                    ["recursive"] = "true",
                    ["searchTerm"] = title,
                    ["fields"] = "ChildCount",
                    ["limit"] = Candidates.ToString(System.Globalization.CultureInfo.InvariantCulture)
                };
                if (library != null) query["parentId"] = library;
                using var document = await albums.LibraryAsync(http, execution, query);
                foreach (var item in V2AlbumEndpoints.Items(document))
                {
                    if (String(item, "Type") != "MusicAlbum" || String(item, "Id") is not { } id || !V2Ids.IsValidSource(id, V2IdKind.Album) ||
                        owned.Any(known => known.Album.Id == id) ||
                        String(item, "Name") is not { Length: > 0 } name || !MusicCatalogMerge.IsSameAlbum(plain, FuzzyMatcher.WithoutAlbumFormat(name))) continue;
                    var artist = String(item, "AlbumArtist") ?? Refs(item, "AlbumArtists").FirstOrDefault()?.Name ?? "";
                    if (!MusicCatalogMerge.LeadArtistMatches(artist, artistKey)) continue;
                    owned.Add(new(new Album
                    {
                        Id = id,
                        Title = name,
                        Artist = artist,
                        IsLocal = true,
                        Year = Int(item, "ProductionYear"),
                        SongCount = Int(item, "ChildCount") is > 0 and var count ? count : null
                    }, item.TryGetProperty("ImageTags", out var tags) && tags.ValueKind == JsonValueKind.Object ? String(tags, "Primary") : null));
                }
            }
            if (owned.Count == 0) return (null, null);

            // The album as the service gives it, with its songs. The listener's own songs among them, by recording or
            // ISRC, name their library album outright.
            var (full, tracks) = await songs();
            foreach (var group in tracks.Where(track => track.LibraryItemId != null && track.Album?.LibraryId != null)
                         .GroupBy(track => Key(track.Album!.LibraryId!), StringComparer.Ordinal))
                if (owned.FirstOrDefault(item => Key(item.Album.Id) == group.Key) is { } mine)
                {
                    mine.Owned = group.Count();
                    foreach (var track in group) mine.Pairs[track.Id] = track.LibraryItemId!;
                }
            // A row's id as the track list gives it, for a song the service names by its own id.
            string Row(Song song) => tracks.FirstOrDefault(track => track.Id == song.Id || track.Aliases.Contains(song.Id, StringComparer.Ordinal))?.Id ??
                V2Ids.TrackSource(song.Id);
            // Otherwise the songs themselves are compared: every song of the shorter album must be on the other.
            foreach (var item in owned.Take(Offered))
            {
                var own = await LibrarySongsAsync(http, execution, albums, item.Album.Id);
                item.Songs = own.Count > 0 ? own.Count : item.Album.SongCount;
                item.Compared = own.Count > 0;
                var left = full.Songs.ToList();
                foreach (var song in own)
                    if (left.FindIndex(candidate => SameSong(song, item.Album.Title, candidate, full.Title)) is >= 0 and var found)
                    {
                        if (song.Id != null) item.Pairs.TryAdd(Row(left[found]), song.Id);
                        left.RemoveAt(found);
                        item.Matched++;
                    }
                item.Proven = item.Owned > 0 || item.Matched > 0 && item.Matched == Math.Min(own.Count, full.Songs.Count);
            }
            // The songs an album shares are said whether or not they settle it, so their rows can be shown as the listener's.
            V2AlbumTwinRef Shape(Candidate item) => new(V2Ids.Album(item.Album.Id), item.Album.Title, V2ArtworkUrls.For(item.Album.Id, item.Tag))
            {
                Year = item.Album.Year,
                SongCount = item.Songs ?? item.Album.SongCount,
                OwnedSongs = item.Pairs.Count > 0 ? item.Pairs.Count : null,
                OwnedTracks = item.Pairs.Count > 0 ? item.Pairs.Select(pair => new V2OwnedTrack(pair.Key, pair.Value)).ToArray() : null
            };
            var proven = owned.Where(item => item.Proven).ToArray();
            if (proven.Length == 1)
                return (Shape(proven[0]) with { By = proven[0].Owned > 0 ? "songs" : "titles" }, null);
            // Several library albums fit, or only the name does: a person can tell them apart, so they are offered, the closest first.
            var here = full.SongCount is > 0 ? full.SongCount : full.Songs.Count > 0 ? full.Songs.Count : null;
            return (null, owned.OrderByDescending(item => item.Proven).ThenByDescending(item => Math.Max(item.Owned, item.Matched)).Take(Offered)
                .Select(item => Shape(item) with { Reason = Reason(item, here, proven.Length > 1, full.Songs.Count > 0) }).ToArray());
        }
        // The library not answering leaves the album without a pointer; it never fails the album read.
        catch (Exception error) when (error is HttpRequestException or JsonException) { return (null, null); }
    }

    /// <summary>
    /// For a library album: the service album proven to be it, with the songs the library lacks, or the service albums
    /// it could be. The same proof as for a service album, from the library's side: every one of the library album's
    /// songs is on the service album, by recording or by title, version and length. Services are asked in the
    /// listener's order and only for as long as the protocols wait for an album's missing songs; nothing in time, or
    /// a service failing, leaves the album as the library has it.
    /// </summary>
    internal async Task<(V2AlbumTwinRef? Service, IReadOnlyList<V2AlbumTwinRef>? CouldBe, IReadOnlyList<V2Track>? MissingSongs)> TwinAsync(
        HttpContext http, ProtocolExecutionContext execution, V2AlbumEndpoints albums, V2TrackReader tracks, string albumId, V2AlbumSummary album)
    {
        var lead = album.Artists.FirstOrDefault(artist => !string.IsNullOrWhiteSpace(artist.Name))?.Name;
        var artist = FuzzyMatcher.SplitCredits(lead ?? "").FirstOrDefault() ?? lead;
        if (catalog == null || string.IsNullOrWhiteSpace(album.Title) || string.IsNullOrWhiteSpace(artist)) return (null, null, null);
        try
        {
            // The library's songs are read only when a service has an album of this name.
            var found = (await catalog.AlbumTwinCandidatesAsync(execution, album.Title, artist, Offered))
                .Where(item => V2Ids.IsValidSource(item.Id, V2IdKind.Album) && LocalLibraryService.ParseExternalResource(item.Id).isExternal).ToArray();
            if (found.Length == 0) return (null, null, null);
            var own = await LibrarySongsAsync(http, execution, albums, albumId);
            if (own.Count == 0) return (null, null, null);

            // The service albums' songs as the album read gives them: one of the listener's own reads as that song.
            var read = await tracks.ReadAsync(http, execution,
                found.SelectMany(item => V2AlbumEndpoints.SongIds(execution, item)).Distinct(StringComparer.Ordinal).ToArray(), false);
            var rows = new Dictionary<string, V2Track>(StringComparer.Ordinal);
            foreach (var track in read.Tracks)
                foreach (var id in track.Aliases.Prepend(track.Id)) rows.TryAdd(id, track);
            var candidates = found.Select(item =>
            {
                var left = item.Songs.Select((song, index) => (Song: song, Position: index + 1)).ToList();
                int matched = 0, recorded = 0;
                foreach (var song in own)
                {
                    // The listener's own song by recording first, then by title, version and length.
                    var at = song.Id is not { } ownId ? -1
                        : left.FindIndex(other => rows.GetValueOrDefault(other.Song.Id)?.LibraryItemId is { } owned && Key(owned) == Key(ownId));
                    if (at >= 0) recorded++;
                    else at = left.FindIndex(other => SameSong(song, album.Title, other.Song, item.Title));
                    if (at < 0) continue;
                    left.RemoveAt(at);
                    matched++;
                }
                return new Twin(item, LocalLibraryService.ParseExternalResource(item.Id).provider!, matched, recorded, matched == own.Count, left);
            }).ToArray();

            V2AlbumTwinRef Shape(Twin twin)
            {
                var summary = V2AlbumEndpoints.Summary(twin.Album.Id, twin.Album);
                return new(summary.Id, summary.Title, summary.Artwork)
                {
                    Provider = libraryArtists?.ServiceProvider(summary.Id, V2IdKind.Album),
                    Year = summary.Year,
                    SongCount = summary.SongCount
                };
            }
            // The same album on several services is still one album: the first service in the listener's order that
            // has exactly one holding every song gives it. Two on one service (an explicit and a clean edition, say)
            // are for a person to tell apart.
            if (candidates.Where(item => item.Proven).GroupBy(item => item.Provider, StringComparer.Ordinal)
                    .FirstOrDefault(group => group.Count() == 1)?.Single() is { } chosen)
            {
                var missing = chosen.Left.Select(item => rows.GetValueOrDefault(item.Song.Id) is { } track ? track with
                {
                    Disc = item.Song.DiscNumber is > 0 ? item.Song.DiscNumber : track.Disc ?? 1,
                    Track = item.Song.Track is > 0 ? item.Song.Track : item.Position
                } : null).OfType<V2Track>().ToArray();
                return (Shape(chosen) with { By = chosen.Recorded > 0 ? "songs" : "titles" }, null, missing);
            }
            var several = candidates.Where(item => item.Proven).GroupBy(item => item.Provider, StringComparer.Ordinal)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            return (null, candidates.OrderByDescending(item => item.Proven).ThenByDescending(item => item.Matched).Take(Offered)
                .Select(item =>
                {
                    var shaped = Shape(item);
                    return shaped with { Reason = TwinReason(item, own.Count, several.Contains(item.Provider), shaped.Provider?.Name) };
                }).ToArray(), null);
        }
        // The library not answering leaves the album as it is; it never fails the album read.
        catch (Exception error) when (error is HttpRequestException or JsonException) { return (null, null, null); }
    }

    private sealed record Twin(Album Album, string Provider, int Matched, int Recorded, bool Proven, IReadOnlyList<(Song Song, int Position)> Left);

    private static string TwinReason(Twin item, int here, bool several, string? service)
    {
        if (item.Proven && several) return $"Same album. {service ?? "The service"} has it more than once.";
        if (item.Matched > 0) return $"Same title and artist. Has {item.Matched} of the {Songs(here)} here.";
        var there = item.Album.SongCount is > 0 ? item.Album.SongCount.Value : item.Album.Songs.Count;
        return there != here
            ? $"Same title and artist. {Songs(here)} here, {there} there."
            : "Same title and artist. None of its songs match by title and length.";
    }

    private static async Task<IReadOnlyList<LibrarySong>> LibrarySongsAsync(HttpContext http, ProtocolExecutionContext execution,
        V2AlbumEndpoints albums, string albumId)
    {
        using var document = await albums.LibraryAsync(http, execution, new()
        {
            ["parentId"] = albumId,
            ["includeItemTypes"] = "Audio",
            ["recursive"] = "true",
            ["enableUserData"] = "false",
            ["limit"] = "300"
        });
        return V2AlbumEndpoints.Items(document).Where(item => String(item, "Type") == "Audio" && String(item, "Name") is { Length: > 0 })
            .Select(item => new LibrarySong(String(item, "Name")!,
                string.Join(", ", Refs(item, "ArtistItems").Select(artist => artist.Name)) is { Length: > 0 } artists ? artists : String(item, "AlbumArtist") ?? "",
                item.TryGetProperty("RunTimeTicks", out var ticks) && ticks.TryGetInt64(out var value) && value > 0 ? value / TimeSpan.TicksPerMillisecond : null,
                String(item, "Id")))
            .ToArray();
    }

    // The same title and the same version of it, on albums already of one name and artist: a live take, a remix or a
    // re-recording is another song. Lengths must be close where both are stated; where one is not, as in some
    // services' album lists, the song's own artists must agree instead.
    internal static bool SameSong(LibrarySong own, string? ownAlbum, Song song, string? album) =>
        FuzzyMatcher.RecordingVersionsMatch(own.Title, ownAlbum, song.Title, album) &&
        FuzzyMatcher.TitleAnnotationsMatch(own.Title, own.Artist, song.Title, song.Artist) &&
        FuzzyMatcher.NormalizeTitleForMatching(own.Title, own.Artist, song.Artist) ==
        FuzzyMatcher.NormalizeTitleForMatching(song.Title, song.Artist, own.Artist) &&
        (own.Milliseconds is > 0 && song.Duration is > 0
            ? Math.Abs(own.Milliseconds.Value - song.Duration.Value * 1000L) <= SameSongSeconds * 1000L
            : FuzzyMatcher.SplitCredits(own.Artist).Select(FuzzyMatcher.NormalizeForMatching)
                .Intersect(FuzzyMatcher.SplitCredits(song.Artist).Select(FuzzyMatcher.NormalizeForMatching), StringComparer.Ordinal).Any());

    private static string Key(string id) => Guid.TryParse(id, out var parsed) ? parsed.ToString("N") : id;

    // One line under a name on a phone.
    private static string Reason(Candidate item, int? here, bool several, bool listed)
    {
        if (item.Proven && several) return "Same album. Your library has it more than once.";
        if (item.Songs is > 0 && item.Matched > 0) return $"Same title and artist. Shares {item.Matched} of its {Songs(item.Songs.Value)}.";
        // Only where the songs could be compared is finding none of them worth saying.
        if (item.Compared && listed) return "Same title and artist. None of its songs match by title and length.";
        return item.Songs is > 0 && here is > 0 && item.Songs != here
            ? $"Same title and artist. {Songs(item.Songs.Value)} there, {here} here."
            : "Same title and artist.";
    }

    private static string Songs(int count) => count == 1 ? "1 song" : $"{count} songs";
}
