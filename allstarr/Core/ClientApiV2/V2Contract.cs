using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApi;
using allstarr.Core.Matching;

namespace allstarr.Core.ClientApiV2;

public static class V2Contract
{
    public const string GroupName = "allstarr-client-v2";
    public const int MaximumIdsPerRequest = 100;
    public const int MaximumBatchRequests = 20;
}

/// <summary>One track shape for every list, queue, history entry and detail in the native client API.</summary>
public sealed record V2Track(
    [property: JsonPropertyName("id"), Description("Stable id. `trk_` plus the recording when the song has one, so it survives keeping, adding to the library and rematching.")] string Id,
    [property: JsonPropertyName("aliases"), Description("Other ids this track answers to, including the ones in the request.")] IReadOnlyList<string> Aliases,
    [property: JsonPropertyName("isExternal")] bool IsExternal,
    [property: JsonPropertyName("libraryItemId"), Description("The media server item when the song is in the library.")] string? LibraryItemId,
    [property: JsonPropertyName("provider")] V2Provider? Provider,
    [property: JsonPropertyName("externalIds"), Description("Known identifiers such as `isrc`, `musicbrainzRecording` and the service's own id under its name.")] IReadOnlyDictionary<string, string> ExternalIds,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artists"), Description("Everyone credited. When a library file names only the main artist, the guests its linked services name follow.")] IReadOnlyList<V2Ref> Artists,
    [property: JsonPropertyName("albumArtists")] IReadOnlyList<V2Ref> AlbumArtists,
    [property: JsonPropertyName("featuring"), Description("Track artists after the first who are not album artists.")] IReadOnlyList<V2Ref> Featuring,
    [property: JsonPropertyName("album")] V2AlbumRef? Album,
    [property: JsonPropertyName("disc")] int? Disc,
    [property: JsonPropertyName("track")] int? Track,
    [property: JsonPropertyName("durationMs")] long? DurationMs,
    [property: JsonPropertyName("year")] int? Year,
    [property: JsonPropertyName("explicit")] bool? Explicit,
    [property: JsonPropertyName("artwork")] V2Artwork? Artwork,
    [property: JsonPropertyName("format"), Description("The stored or measured file, not what a stream will deliver.")] V2Format? Format,
    [property: JsonPropertyName("trackGainDb"), Description("ReplayGain track gain in dB.")] double? TrackGainDb,
    [property: JsonPropertyName("albumGainDb")] double? AlbumGainDb,
    [property: JsonPropertyName("saved")] bool Saved,
    [property: JsonPropertyName("playCount")] long? PlayCount,
    [property: JsonPropertyName("lastPlayedAt")] DateTimeOffset? LastPlayedAt,
    [property: JsonPropertyName("keep")] V2Keep Keep,
    [property: JsonPropertyName("match")] V2Match? Match,
    [property: JsonPropertyName("lyrics")] V2LyricsAvailability Lyrics)
{
    [JsonPropertyName("canonicalRecordingId"), Description("The recording identity, when known, shared by library and service copies.")]
    public string? CanonicalRecordingId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("onlyAtProvider"), Description(OnlyAtProviderMeaning)]
    public bool? OnlyAtProvider { get; init; }

    internal const string OnlyAtProviderMeaning = "True when no other service is known to have this recording and the library has no copy, so `provider` is where it plays from; absent otherwise.";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("transitions"),
     Description("Where the song fades in and out and how loud its first and last seconds are, once Allstarr has measured a complete copy; absent until then.")]
    public V2TrackTransitions? Transitions { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("fileDamage"), Description(V2FileDamage.Meaning)]
    public V2FileDamage? FileDamage { get; init; }

    internal string? SourceVersion { get; init; }
}

/// <summary>
/// Measured fade points for blending one song into the next. Times are milliseconds from the start of the file. The
/// loudness lists are momentary loudness in whole LUFS (quietest −70), one value every <c>stepMs</c>: the first list
/// starts one step into the song, the last list ends at the file's end.
/// </summary>
public sealed record V2TrackTransitions(
    [property: JsonPropertyName("audioStartMs"), Description("Where the audio rises out of near-silence (30 LU under the song's own loudness).")] long AudioStartMs,
    [property: JsonPropertyName("fadeInEndMs"), Description("Where the song first holds its full level (within 10 LU of its own loudness) for a second.")] long FadeInEndMs,
    [property: JsonPropertyName("fadeOutStartMs"), Description("Where the song last holds its full level; after this it falls away.")] long FadeOutStartMs,
    [property: JsonPropertyName("audioEndMs"), Description("Where the audio falls into near-silence for the rest of the file.")] long AudioEndMs,
    [property: JsonPropertyName("durationMs"), Description("The measured file's length.")] long DurationMs,
    [property: JsonPropertyName("stepMs")] int StepMs,
    [property: JsonPropertyName("startLoudness")] IReadOnlyList<int> StartLoudness,
    [property: JsonPropertyName("endLoudness")] IReadOnlyList<int> EndLoudness)
{
    internal static V2TrackTransitions? From(allstarr.Core.Music.TrackTransitions? value) => value == null ? null :
        new(value.SoundStartMs, value.FadeInEndMs, value.FadeOutStartMs, value.SoundEndMs, value.DurationMs, value.StepMs,
            value.StartLoudness, value.EndLoudness);
}

/// <summary>The parts of a library song's file that can't be read, in order. Times are milliseconds from the start of the file.</summary>
public sealed record V2FileDamage(
    [property: JsonPropertyName("checkedAt")] DateTimeOffset CheckedAt,
    [property: JsonPropertyName("ranges")] IReadOnlyList<V2FileDamageRange> Ranges)
{
    internal const string Meaning = "The parts of the library file that can't be read, once Allstarr has found some; absent otherwise. A player that stops at one can go on after it.";

    internal static V2FileDamage? From(allstarr.Core.Music.LibraryFileDamageMark? mark) => mark == null ? null :
        new(mark.CheckedAt, mark.Ranges.Select(range => new V2FileDamageRange(range.StartMs, range.EndMs)).ToArray());
}

public sealed record V2FileDamageRange(
    [property: JsonPropertyName("startMs")] long StartMs,
    [property: JsonPropertyName("endMs")] long EndMs);

/// <summary>A named reference; <c>id</c> is null when the source names something it can't identify.</summary>
public sealed record V2Ref(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("name")] string Name)
{
    [JsonPropertyName("libraryId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The media server artist when it is in the library.")]
    public string? LibraryId => V2Ids.LibrarySource(Id, V2IdKind.Artist);

    [JsonPropertyName("aliases"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The older service id of an artist that is not in the library, which the media-server routes accept.")]
    public IReadOnlyList<string>? Aliases => V2Ids.ServiceSource(Id, V2IdKind.Artist) is { } source ? [source] : null;

    [JsonPropertyName("provider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The service of an artist that is not in the library.")]
    public V2Provider? Provider { get; init; }
}

public sealed record V2AlbumRef(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("name")] string Name)
{
    [JsonPropertyName("title")] public string Title => Name;

    [JsonPropertyName("libraryId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The media server album when it is in the library.")]
    public string? LibraryId => V2Ids.LibrarySource(Id, V2IdKind.Album);

    [JsonPropertyName("aliases"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The older service id of an album that is not in the library, which the media-server routes accept.")]
    public IReadOnlyList<string>? Aliases => V2Ids.ServiceSource(Id, V2IdKind.Album) is { } source ? [source] : null;

    [JsonPropertyName("provider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The service of an album that is not in the library.")]
    public V2Provider? Provider { get; init; }
}

public sealed record V2Provider(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("iconUrl")] string? IconUrl,
    [property: JsonPropertyName("glyphUrl")] string? GlyphUrl);

/// <summary>
/// Artwork that the server resizes; append <c>?w=</c> with the pixel width you draw at. The url changes when the picture does.
/// It works without a token, like the media server's own image urls, so lock screens, cast receivers and widgets can load it.
/// </summary>
public sealed record V2Artwork([property: JsonPropertyName("url")] string Url);

/// <summary>
/// The library file for library songs, or the service's file as last measured for other songs; null until it has been
/// measured. It never describes a stream after conversion.
/// </summary>
public sealed record V2Format(
    [property: JsonPropertyName("container")] string? Container,
    [property: JsonPropertyName("codec")] string? Codec,
    [property: JsonPropertyName("bitrate"), Description("Bits per second.")] int? Bitrate,
    [property: JsonPropertyName("sampleRate"), Description("Hz.")] int? SampleRate,
    [property: JsonPropertyName("bitDepth"), Description("Bits per sample; null for lossy codecs.")] int? BitDepth,
    [property: JsonPropertyName("channels")] int? Channels,
    [property: JsonPropertyName("isLossless")] bool? IsLossless);

public sealed record V2Keep(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("progress")] double? Progress)
{
    [JsonPropertyName("waitingUntil"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("For an inProgress keep whose download is waiting its turn on a paced account or for a paused service: when it starts again.")]
    public DateTimeOffset? WaitingUntil { get; init; }
}

public sealed record V2Match(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("confidence")] double? Confidence,
    [property: JsonPropertyName("authority")] string Authority);

public sealed record V2LyricsAvailability(
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("format")] string? Format,
    [property: JsonPropertyName("source")] string? Source);

public sealed record V2LyricsTranslationResponse(
    [property: JsonPropertyName("trackId")] string TrackId,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("provider"), AllowedValues("google", "mymemory", "libretranslate", null)] string? Provider,
    [property: JsonPropertyName("lines"), Description("One entry per lyrics view line, in the same order, including blank and untranslated lines.")] IReadOnlyList<V2LyricsTranslationLine> Lines);

public sealed record V2LyricsTranslationLine(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("text"), Description("Null when no translation is needed or the result was dropped.")] string? Text,
    [property: JsonPropertyName("from")] string? From);

/// <summary>An album summary returned alongside tracks with <c>include=album</c>.</summary>
public sealed record V2AlbumSummary(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artists")] IReadOnlyList<V2Ref> Artists,
    [property: JsonPropertyName("year")] int? Year,
    [property: JsonPropertyName("isExternal")] bool IsExternal,
    [property: JsonPropertyName("artwork")] V2Artwork? Artwork)
{
    [JsonPropertyName("libraryId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The media server album when it is in the library.")]
    public string? LibraryId => V2Ids.LibrarySource(Id, V2IdKind.Album);

    [JsonPropertyName("aliases"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The older service id of an album that is not in the library, which the media-server routes use.")]
    public IReadOnlyList<string>? Aliases => V2Ids.ServiceSource(Id, V2IdKind.Album) is { } source ? [source] : null;

    [JsonPropertyName("explicit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("True for a service's explicit edition, false for its clean one; absent when unknown.")]
    public bool? Explicit { get; init; }

    [JsonPropertyName("songCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("How many songs the album has: for a library album, how many of its songs the library holds. Absent when unknown.")]
    public int? SongCount { get; init; }

    [JsonPropertyName("type"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), AllowedValues("album", "ep", "single", null),
     Description("On an artist page: what kind of release it is, as a service says or, when none does, by its number of songs.")]
    public string? Type { get; init; }

    [JsonPropertyName("provider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On an artist page: the service of an album that is not in the library.")]
    public V2Provider? Provider { get; init; }

    // For Allstarr itself; answers don't carry it.
    internal AlbumMusicBrainzIds? MusicBrainz { get; init; }
}

/// <summary>A song of a service album that is the listener's own song on the library album.</summary>
public sealed record V2OwnedTrack(
    [property: JsonPropertyName("id"), Description("The song's id in this album's `tracks`.")] string Id,
    [property: JsonPropertyName("libraryItemId"), Description("The listener's own song on the library album.")] string LibraryItemId);

/// <summary>A song one of two compared albums has and the other doesn't.</summary>
public sealed record V2AlbumDifference(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("durationMs")] long? DurationMs);

/// <summary>
/// The album on the other side that an album is, or could be: a library album for a service album, a service album
/// (with its <c>provider</c>) for a library album.
/// </summary>
public sealed record V2AlbumTwinRef(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artwork")] V2Artwork? Artwork)
{
    [JsonPropertyName("libraryId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("The media server album, which library album pages open by. Absent for a service album.")]
    public string? LibraryId => V2Ids.LibrarySource(Id, V2IdKind.Album);

    [JsonPropertyName("aliases"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("The older service id of a service album, which the media-server routes accept. Absent for a library album.")]
    public IReadOnlyList<string>? Aliases => V2Ids.ServiceSource(Id, V2IdKind.Album) is { } source ? [source] : null;

    [JsonPropertyName("provider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("The service of a service album. On versions the library album carries its media server here; elsewhere it is absent for a library album. Where an extension has the same name as another source in this answer, its name here says so, as in `Deezer (extension)`; tell sources apart by `id`.")]
    public V2Provider? Provider { get; init; }

    [JsonPropertyName("artist"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("The name the album is credited to. Absent when it isn't known.")]
    public string? Artist { get; init; }

    [JsonPropertyName("year"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Year { get; init; }

    [JsonPropertyName("songCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SongCount { get; init; }

    [JsonPropertyName("by"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("How the two albums were found to be the same. On libraryAlbum: `songs` (songs of this album are the listener's own songs on it, by recording) or `titles` (most songs of that library album, or every song of the shorter of the two, are on the other, by title, version and length). " +
        "On serviceAlbum and on the service releases in versions: `songs` when any of the library album's songs is on it by recording, otherwise `titles`; either way it holds most songs of the library album, or has the barcode of its MusicBrainz release. On all of them `fix` when a person said they are the same, whatever their songs say. Absent on couldBe, on the library album in versions, and there on a service album being read that the library album has songs beyond.")]
    public string? By { get; init; }

    [JsonPropertyName("ownedSongs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("How many songs the two albums share: the length of ownedTracks. Always set on libraryAlbum; on couldBe only when they share any. Absent on serviceAlbum and its couldBe.")]
    public int? OwnedSongs { get; init; }

    [JsonPropertyName("ownedTracks"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("The shared songs: each row of this album's `tracks` that is one of the listener's own songs on that library album, with that song. " +
        "A row found by title carries no `libraryItemId` of its own, so this is where it is said.")]
    public IReadOnlyList<V2OwnedTrack>? OwnedTracks { get; init; }

    [JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On couldBe, what agrees and what differs, as a short sentence to show.")]
    public string? Reason { get; init; }

    [JsonPropertyName("onlyHere"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On a service album a library album could be: up to three of the library album's songs that aren't on it, for a person to compare. A song there under the same title with another length or version counts as another song.")]
    public IReadOnlyList<V2AlbumDifference>? OnlyHere { get; init; }

    [JsonPropertyName("onlyThere"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On a service album a library album could be: up to three of its songs that the library album doesn't have, for a person to compare.")]
    public IReadOnlyList<V2AlbumDifference>? OnlyThere { get; init; }

    [JsonPropertyName("scope"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("In the album links response, for a fix: `household` when an administrator set it for everyone, `you` when it is this listener's own. Absent elsewhere.")]
    public string? Scope { get; init; }

    [JsonPropertyName("current"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On versions: whether this is the album read. Absent elsewhere.")]
    public bool? Current { get; init; }

    [JsonPropertyName("available"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On versions: false while its service is cooling down after failures, so its page may not open now. Absent elsewhere.")]
    public bool? Available { get; init; }
}

public sealed record V2AlbumResponse([property: JsonPropertyName("album")] V2AlbumSummary Album)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("libraryAlbum"),
     Description("For a service album proven to be an album in this listener's library, by its songs or by a person's answer: that library album.")]
    public V2AlbumTwinRef? LibraryAlbum { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("serviceAlbum"),
     Description("For a library album: the service album proven to hold it (all of its songs, or two thirds of them and at least two), or that a person said it is, from the first available service in the listener's order that has one, now or on an earlier read. Absent when there is none.")]
    public V2AlbumTwinRef? ServiceAlbum { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("couldBe"),
     Description("For a service album: up to five library albums with the same artist and title whose songs do not prove them the same, or several that do. " +
        "For a library album that no service album is proven to be: up to five that share its artist and title. A person settles them with the album link routes.")]
    public IReadOnlyList<V2AlbumTwinRef>? CouldBe { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("missingSongs"),
     Description("The album's songs the library album lacks, in album order, each with its `disc` and `track` on the service album it comes from so it can be placed between the library's songs. Only ever sent with serviceAlbum, whose songs they are unless those couldn't be read this time; then they are the next available version's, and missingSongsFrom names the service. Absent when no version could be read.")]
    public IReadOnlyList<V2Track>? MissingSongs { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("missingSongsFrom"),
     Description("The service missingSongs come from: always sent with missingSongs and never without it. Usually serviceAlbum's `provider`, but another when that one's list differs from what the other services agree on, or couldn't be read this time.")]
    public V2Provider? MissingSongsFrom { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("versions"),
     Description("Every source's release of this album, to switch between, each shaped like serviceAlbum with `current` and `available`: the library album first (with `libraryId` and the media server as `provider`), then one release per service proven to be it (it holds the library album, or a person said so), in the listener's search order. Of a service's several editions it is the one closest to the library album, or the one being read. " +
        "A proof is remembered, so a service that misses the wait or is cooling down stays listed. Set for a library album and for a service album proven to be one. " +
        "A service album the library doesn't have lists every service's release of it, itself included and none with a `libraryId`, once another service is known to have it.")]
    public IReadOnlyList<V2AlbumTwinRef>? Versions { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("versionsPending"),
     Description("True while the services are searched for a service album's other releases for the first time, so reading the album again in a few seconds may give `versions`. Absent once that is done, whatever it found.")]
    public bool? VersionsPending { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("tracks")]
    public IReadOnlyList<V2Track>? Tracks { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("missing")]
    public IReadOnlyList<string>? Missing { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("views")]
    public V2AlbumViews? Views { get; init; }
}

public sealed record V2AlbumViews([property: JsonPropertyName("moreByArtist")] IReadOnlyList<V2AlbumSummary> MoreByArtist);

/// <summary>A library or service artist.</summary>
public sealed record V2ArtistSummary(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("isExternal"), Description("True for a service artist that is not in the media server library.")] bool IsExternal,
    [property: JsonPropertyName("artwork")] V2Artwork? Artwork,
    [property: JsonPropertyName("genres")] IReadOnlyList<string> Genres,
    [property: JsonPropertyName("following"), Description("Whether this listener follows the artist for new releases.")] bool Following)
{
    [JsonPropertyName("libraryId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The media server artist when it is in the library.")]
    public string? LibraryId => V2Ids.LibrarySource(Id, V2IdKind.Artist);

    [JsonPropertyName("aliases"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The older service id of an artist that is not in the library, which the media-server routes use.")]
    public IReadOnlyList<string>? Aliases => V2Ids.ServiceSource(Id, V2IdKind.Artist) is { } source ? [source] : null;

    [JsonPropertyName("provider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The service of an artist that is not in the library.")]
    public V2Provider? Provider { get; init; }
}

/// <summary>A library artist a service artist is, or could be.</summary>
public sealed record V2LibraryArtistRef(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("artwork")] V2Artwork? Artwork)
{
    [JsonPropertyName("libraryId"), Description("The media server artist, which library artist pages open by.")]
    public string? LibraryId => V2Ids.LibrarySource(Id, V2IdKind.Artist);

    [JsonPropertyName("by"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On libraryArtist, why they are the same: `songs` (songs with the same ISRC in the library and on the service, or an album with the same songs on both), `musicbrainz` (both carry the same MusicBrainz artist id) or `fix` (a person said so).")]
    public string? By { get; init; }

    [JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On couldBe, what agrees and what is missing, as a short sentence to show.")]
    public string? Reason { get; init; }

    [JsonPropertyName("albumCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On couldBe, how many albums the library artist has, as its own page lists them.")]
    public int? AlbumCount { get; init; }

    [JsonPropertyName("songCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On couldBe, how many of the library's songs credit the artist.")]
    public int? SongCount { get; init; }

    [JsonPropertyName("genres"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On couldBe, the library artist's genres.")]
    public IReadOnlyList<string>? Genres { get; init; }

    [JsonPropertyName("albums"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On couldBe, up to four of the library artist's albums, newest first and those without a year last.")]
    public IReadOnlyList<V2AlbumPreview>? Albums { get; init; }

    [JsonPropertyName("inCommon"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("On couldBe, what the library artist and this service artist share; absent when nothing could be compared.")]
    public V2ArtistInCommon? InCommon { get; init; }
}

/// <summary>An album shown beside another artist's, so a person can tell whether the two artists are one act.</summary>
public sealed record V2AlbumPreview([property: JsonPropertyName("title")] string Title)
{
    [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), Description("The `alb_` album id; absent when the album can't be opened.")]
    public string? Id { get; init; }

    [JsonPropertyName("year"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Year { get; init; }

    [JsonPropertyName("artwork"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public V2Artwork? Artwork { get; init; }
}

/// <summary>What two same-named artists share: hints for a person deciding, which never link the artists by themselves.</summary>
public sealed record V2ArtistInCommon
{
    [JsonPropertyName("albums"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("Up to five titles of albums both artists have, as the library names them, leaving out titles many acts use " +
        "(such as Greatest Hits) and the artist's own name. Empty when they share none; absent when the service's albums were not read.")]
    public IReadOnlyList<string>? Albums { get; init; }

    [JsonPropertyName("songs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("How many library songs carry the same ISRC as one of this service artist's songs; 0 when none do. " +
        "Absent when the songs could not be compared.")]
    public int? Songs { get; init; }

    [JsonPropertyName("linked"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("What it shares with a service artist already linked to this library artist, which says more when the library has only a few songs. " +
        "Absent when no artist is linked or either side's releases were not read.")]
    public V2LinkedInCommon? Linked { get; init; }
}

/// <summary>The releases a service artist has in common with one that is already linked to the library artist.</summary>
public sealed record V2LinkedInCommon(
    [property: JsonPropertyName("source"), Description("The linked artist's service.")] string Source,
    [property: JsonPropertyName("sourceName")] string SourceName,
    [property: JsonPropertyName("albumCount"), Description("How many releases both have by title, singles included; 0 when none. Titles many acts use don't count.")] int AlbumCount,
    [property: JsonPropertyName("albums"), Description("Up to five of their titles.")] IReadOnlyList<string> Albums);

public sealed record V2ArtistResponse([property: JsonPropertyName("artist")] V2ArtistSummary Artist)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("libraryArtist"),
     Description("For a service artist proven to be an artist in this listener's library: that library artist, whose page shows both.")]
    public V2LibraryArtistRef? LibraryArtist { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("couldBe"),
     Description("For a service artist: library artists of the same name that nothing ties it to and no one has ruled out. " +
        "Names alone never join artists; a person decides with PUT /artists/{libraryArtistId}/links/{serviceArtistId}.")]
    public IReadOnlyList<V2LibraryArtistRef>? CouldBe { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("albums"), Description("Up to 50 albums, newest first for library artists.")]
    public IReadOnlyList<V2AlbumSummary>? Albums { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("tracks"), Description("Up to 20 top songs.")]
    public IReadOnlyList<V2Track>? Tracks { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("missing")]
    public IReadOnlyList<string>? Missing { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("page"),
     Description("With include=page: the artist as one page across the library and the listener's services, the same whichever of its ids was asked for.")]
    public V2ArtistPage? Page { get; init; }
}

/// <summary>
/// One artist across the media server library and the listener's services. A library artist and a service artist are
/// one page only on proof: the same MusicBrainz artist id, songs with the same ISRC, or a person's answer.
/// </summary>
public sealed record V2ArtistPage(
    [property: JsonPropertyName("artist"), Description("The library artist when the artist is in the library, otherwise the service artist. Its artwork is the library's photo, or a service's photo of the artist when the library has none.")] V2ArtistSummary Artist,
    [property: JsonPropertyName("ids"), Description("Every artist id that opens this same page: the artist's own and each service's.")] IReadOnlyList<string> Ids,
    [property: JsonPropertyName("services"), Description("The listener's services that have this artist, and why each counts as the same artist.")] IReadOnlyList<V2ArtistService> Services,
    [property: JsonPropertyName("topSongs"), Description("Up to 20 songs: the library's most played first, then a service's top songs the library does not have. A service song the listener owns reads as the library copy.")] IReadOnlyList<V2Track> TopSongs,
    [property: JsonPropertyName("albums"), Description("Albums the artist leads, newest first, one row per release: the library's copy when there is one, otherwise one service's.")] IReadOnlyList<V2AlbumSummary> Albums,
    [property: JsonPropertyName("eps")] IReadOnlyList<V2AlbumSummary> Eps,
    [property: JsonPropertyName("singles")] IReadOnlyList<V2AlbumSummary> Singles,
    [property: JsonPropertyName("appearsOn"), Description("Releases led by someone else that the artist is on, such as features and compilations.")] IReadOnlyList<V2AlbumSummary> AppearsOn,
    [property: JsonPropertyName("similar"), Description("Up to 12 similar artists, from the first service that names any.")] IReadOnlyList<V2ArtistCard> Similar,
    [property: JsonPropertyName("complete"), Description("False while the services have not answered yet: the page then holds what the library has, and reading it again shortly fills in the rest.")] bool Complete)
{
    [JsonPropertyName("bio"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("The artist's biography as the library or, failing that, a service gives it; absent when none has one.")]
    public string? Bio { get; init; }
}

/// <summary>A service's artist on an artist page.</summary>
public sealed record V2ArtistService(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("provider")] V2Provider? Provider,
    [property: JsonPropertyName("by"), AllowedValues("id", "musicbrainz", "songs", "fix", "albums"),
     Description("Why it is this artist: `id` (it is the artist asked for), `musicbrainz` (the same MusicBrainz artist id as the library artist), " +
        "`songs` (songs with the same ISRC in the library and on the service, or an album with the same songs on both), `fix` (a person said so) or, between two services, `albums` (the same name and a shared album).")]
    string By)
{
    [JsonPropertyName("aliases"), Description("The older service id, which the media-server routes and the artist link routes accept.")]
    public IReadOnlyList<string> Aliases => V2Ids.ServiceSource(Id, V2IdKind.Artist) is { } source ? [source] : [];
}

/// <summary>An artist shown as a card, such as a similar artist.</summary>
public sealed record V2ArtistCard(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("isExternal")] bool IsExternal,
    [property: JsonPropertyName("artwork")] V2Artwork? Artwork)
{
    [JsonPropertyName("libraryId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LibraryId => V2Ids.LibrarySource(Id, V2IdKind.Artist);

    [JsonPropertyName("aliases"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Aliases => V2Ids.ServiceSource(Id, V2IdKind.Artist) is { } source ? [source] : null;

    [JsonPropertyName("provider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public V2Provider? Provider { get; init; }
}

/// <summary>One track's listener facts without its title, artists, album or artwork, for apps that already show those.</summary>
public sealed record V2TrackFacts(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("aliases"), Description("Other ids this track answers to, including the ones in the request.")] IReadOnlyList<string> Aliases,
    [property: JsonPropertyName("isExternal")] bool IsExternal,
    [property: JsonPropertyName("libraryItemId")] string? LibraryItemId,
    [property: JsonPropertyName("canonicalRecordingId")] string? CanonicalRecordingId,
    [property: JsonPropertyName("provider")] V2Provider? Provider,
    [property: JsonPropertyName("externalIds")] IReadOnlyDictionary<string, string> ExternalIds,
    [property: JsonPropertyName("format"), Description("The stored or measured file, not what a stream will deliver.")] V2Format? Format,
    [property: JsonPropertyName("explicit")] bool? Explicit,
    [property: JsonPropertyName("saved")] bool Saved,
    [property: JsonPropertyName("playCount")] long? PlayCount,
    [property: JsonPropertyName("lastPlayedAt")] DateTimeOffset? LastPlayedAt,
    [property: JsonPropertyName("keep")] V2Keep Keep,
    [property: JsonPropertyName("match")] V2Match? Match,
    [property: JsonPropertyName("lyrics")] V2LyricsAvailability Lyrics,
    [property: JsonPropertyName("trackGainDb"), Description("A service song's measured gain at the −18 LUFS reference, or null; library songs carry their media server's own.")] double? TrackGainDb = null,
    [property: JsonPropertyName("albumGainDb")] double? AlbumGainDb = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("onlyAtProvider"), Description(V2Track.OnlyAtProviderMeaning)]
    public bool? OnlyAtProvider { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("fileDamage"), Description(V2FileDamage.Meaning)]
    public V2FileDamage? FileDamage { get; init; }
}

public sealed record V2TrackFactsResponse(
    [property: JsonPropertyName("tracks")] IReadOnlyList<V2TrackFacts> Tracks,
    [property: JsonPropertyName("missing")] IReadOnlyList<string> Missing);

public sealed record V2TracksResponse(
    [property: JsonPropertyName("tracks")] IReadOnlyList<V2Track> Tracks,
    [property: JsonPropertyName("missing")] IReadOnlyList<string> Missing)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("albums")]
    public IReadOnlyDictionary<string, V2AlbumSummary>? Albums { get; init; }

    /// <summary>A read asked to leave out match summaries left some out; a full read may show other matches.</summary>
    internal bool MatchesLeftOut { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("views")]
    [Description("Requested views keyed by returned track id.")]
    public IReadOnlyDictionary<string, V2TrackViews>? Views { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonPropertyName("viewStatus")]
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? ViewStatus { get; init; }
}

public sealed record V2TrackResponse([property: JsonPropertyName("track")] V2Track Track)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("albums")]
    public IReadOnlyDictionary<string, V2AlbumSummary>? Albums { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("views")]
    public V2TrackViews? Views { get; init; }

    /// <summary>For each requested view: <c>ok</c>, <c>none</c> when empty, <c>partial</c> when autoplay needs more time, or <c>unavailable</c> to retry later.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("viewStatus")]
    public IReadOnlyDictionary<string, string>? ViewStatus { get; init; }
}

/// <summary>Server-computed facts about one track. Only requested views that have data are present.</summary>
public sealed record V2TrackViews
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("lyrics")]
    public RichLyrics? Lyrics { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("lyricsSources")]
    public ClientLyricsSources? LyricsSources { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("match")]
    public ClientItemMatch? Match { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("autoplay")]
    public V2AutoplayResponse? Autoplay { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("credits")]
    public V2TrackCreditsView? Credits { get; init; }
}

public sealed record V2AutoplayResponse(
    [property: JsonPropertyName("tracks")] IReadOnlyList<V2Track> Tracks,
    [property: JsonPropertyName("next"), Description("Opaque continuation cursor; null when exhausted. A partial page can have no tracks and still have a next cursor.")] string? Next);

public sealed record V2BatchRequest
{
    [Required, MinLength(1), MaxLength(V2Contract.MaximumBatchRequests), JsonPropertyName("requests")]
    public required V2BatchItem[] Requests { get; init; }
}

public sealed record V2BatchItem
{
    [Required, StringLength(64, MinimumLength = 1), JsonPropertyName("id")]
    public required string Id { get; init; }

    [Required, StringLength(8192, MinimumLength = 1), JsonPropertyName("path"), Description("A GET path of this API with its query, such as `/allstarr/v1/tracks/trk_…?views=lyrics`.")]
    public required string Path { get; init; }

    [StringLength(8192), JsonPropertyName("ifNoneMatch"), Description("The route's stored ETag. A match returns 304 with no body.")]
    public string? IfNoneMatch { get; init; }
}

public sealed record V2BatchResponse(
    [property: JsonPropertyName("responses")] IReadOnlyDictionary<string, V2BatchResult> Responses);

/// <summary>One sub-request's answer: the body that route returns on its own, or its <c>{code,error}</c>.</summary>
public sealed record V2BatchResult(
    [property: JsonPropertyName("status")] int Status,
    [property: JsonPropertyName("body"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Body,
    [property: JsonPropertyName("etag")] string? ETag);
