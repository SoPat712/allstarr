using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using System.Text.Json;
using allstarr.Models.Domain;
using allstarr.Models.Subsonic;
using allstarr.Core.Protocols;
using allstarr.Core.Music;

namespace allstarr.Services.Subsonic;

public partial class SubsonicResponseBuilder(IHttpContextAccessor? httpContexts = null)
{
    public Dictionary<string, object?> ConvertFavoriteToJson(allstarr.Core.Favorites.FavoriteViewItem favorite)
    {
        object converted = favorite.Resource.ResourceKind switch
        {
            allstarr.Providers.Contracts.ProviderResourceKind.Track => ConvertSongToJson(favorite.Song()),
            allstarr.Providers.Contracts.ProviderResourceKind.Album => ConvertAlbumToJson(favorite.Album()),
            allstarr.Providers.Contracts.ProviderResourceKind.Artist => ConvertArtistToJson(favorite.Artist()),
            _ => throw new ArgumentException("The saved favorite resource kind is unsupported.", nameof(favorite))
        };
        var result = JsonSerializer.SerializeToElement(converted).EnumerateObject()
            .ToDictionary(property => property.Name, property => (object?)property.Value.Clone(), StringComparer.Ordinal);
        result["starred"] = favorite.FavoritedAt.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        return result;
    }

    public XElement ConvertFavoriteToXml(allstarr.Core.Favorites.FavoriteViewItem favorite, XNamespace ns)
    {
        var item = favorite.Resource.ResourceKind switch
        {
            allstarr.Providers.Contracts.ProviderResourceKind.Track => ConvertSongToXml(favorite.Song(), ns),
            allstarr.Providers.Contracts.ProviderResourceKind.Album => ConvertAlbumToXml(favorite.Album(), ns),
            allstarr.Providers.Contracts.ProviderResourceKind.Artist => ConvertArtistToXml(favorite.Artist(), ns),
            _ => throw new ArgumentException("The saved favorite resource kind is unsupported.", nameof(favorite))
        };
        item.SetAttributeValue("starred", favorite.FavoritedAt.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        return item;
    }

    private const string SubsonicNamespace = "http://subsonic.org/restapi";
    private const string SubsonicVersion = "1.16.1";
    // The playback source is selected later; catalog metadata may have no known container.
    internal const string UnknownSongContentType = "application/octet-stream";

    public IActionResult CreateOkResponse(string format) => CreateResponse(format, null, new { });

    public IActionResult CreateResponse(string format, string? elementName, object data)
    {
        if (format == "json")
        {
            return CreateJsonResponse(new { status = "ok", version = SubsonicVersion });
        }

        var ns = XNamespace.Get(SubsonicNamespace);
        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                elementName == null ? null : new XElement(ns + elementName)
            )
        );
        return Xml(doc);
    }

    public IActionResult CreateError(string format, int code, string message)
    {
        if (format == "json")
        {
            return CreateJsonResponse(new
            {
                status = "failed",
                version = SubsonicVersion,
                error = new { code, message }
            });
        }

        var ns = XNamespace.Get(SubsonicNamespace);
        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "failed"),
                new XAttribute("version", SubsonicVersion),
                new XElement(ns + "error",
                    new XAttribute("code", code),
                    new XAttribute("message", message)
                )
            )
        );
        return Xml(doc);
    }

    public IActionResult CreateTranscodeDecisionResponse(string format, ProviderAudioDeliveryDecision delivery)
    {
        var decision = new Dictionary<string, object?>
        {
            ["canDirectPlay"] = delivery.SupportsDirectPlay,
            ["canTranscode"] = delivery.SupportsTranscoding
        };
        if (delivery.Error != null) decision["errorReason"] = delivery.Error;
        if (delivery.SupportsTranscoding && delivery.Media is { } target)
        {
            var parameters = new Dictionary<string, string?>
            {
                ["format"] = target.Container,
                ["audioCodec"] = target.Codec,
                ["maxBitRate"] = target.Bitrate is { } bitrate ? ((bitrate + 999) / 1000).ToString(CultureInfo.InvariantCulture) : null,
                ["maxAudioSampleRate"] = target.SampleRate?.ToString(CultureInfo.InvariantCulture),
                ["maxAudioChannels"] = target.Channels?.ToString(CultureInfo.InvariantCulture),
                ["timeOffset"] = delivery.StartTimeTicks > 0 ? (delivery.StartTimeTicks / (double)TimeSpan.TicksPerSecond).ToString("0.#######", CultureInfo.InvariantCulture) : null
            };
            decision["transcodeParams"] = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString("", parameters).TrimStart('?');
        }
        var source = new Dictionary<string, object?> { ["protocol"] = "http" };
        if (delivery.Media is { } media)
        {
            source["container"] = media.Container;
            source["codec"] = media.Codec;
            void Fact(string key, int? value) { if (value is > 0) source[key] = value.Value; }
            Fact("audioBitrate", media.Bitrate);
            Fact("audioSamplerate", media.SampleRate);
            Fact("audioBitdepth", media.BitDepth);
            Fact("audioChannels", media.Channels);
            decision["sourceStream"] = source;
        }
        if (format == "json")
            return CreateJsonResponse(new { status = "ok", version = SubsonicVersion, openSubsonic = true, transcodeDecision = decision });
        var ns = XNamespace.Get(SubsonicNamespace);
        var element = new XElement(ns + "transcodeDecision",
            decision.Where(pair => pair.Key != "sourceStream").Select(pair => new XAttribute(pair.Key,
                pair.Value is bool flag ? flag ? "true" : "false" : pair.Value!)));
        if (delivery.Media != null) element.Add(new XElement(ns + "sourceStream", source.Select(pair => new XAttribute(pair.Key, pair.Value!))));
        return Xml(new XDocument(new XElement(ns + "subsonic-response", new XAttribute("status", "ok"),
            new XAttribute("version", SubsonicVersion), new XAttribute("openSubsonic", "true"), element)));
    }

    public IActionResult CreateSongResponse(string format, Song song)
    {
        if (format == "json")
        {
            return CreateJsonResponse(new
            {
                status = "ok",
                version = SubsonicVersion,
                song = ConvertSongToJson(song)
            });
        }

        var ns = XNamespace.Get(SubsonicNamespace);
        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                ConvertSongToXml(song, ns)
            )
        );
        return Xml(doc);
    }

    /// <summary>The classic getLyrics answer: the words as one text, with the artist and title asked for.</summary>
    public IActionResult CreateLyricsResponse(string format, string artist, string title, string text)
    {
        if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
            return CreateJsonResponse(new { status = "ok", version = SubsonicVersion, lyrics = new { artist, title, value = text } });
        var ns = XNamespace.Get(SubsonicNamespace);
        var doc = new XDocument(new XElement(ns + "subsonic-response",
            new XAttribute("status", "ok"),
            new XAttribute("version", SubsonicVersion),
            new XElement(ns + "lyrics", new XAttribute("artist", artist), new XAttribute("title", title), text)));
        return Xml(doc);
    }

    /// <summary>
    /// getLyricsBySongId. Without <paramref name="enhanced"/> the shape is songLyrics version 1; with it, the entry is
    /// marked <c>kind="main"</c> and word timing is added as <c>cueLine</c> entries (songLyrics version 2).
    /// </summary>
    public IActionResult CreateLyricsBySongIdResponse(
        string format,
        SubsonicStructuredLyrics? lyrics,
        bool enhanced = false)
    {
        var hasContent = lyrics is { Lines.Count: > 0 };
        var cueLines = CueLines(hasContent && enhanced && lyrics!.Synced ? lyrics : null);
        var agents = cueLines.Count > 0 ? lyrics!.Agents ?? [] : [];
        if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
        {
            object lyricsList = new { };
            if (hasContent)
            {
                var entry = new Dictionary<string, object?>
                {
                    ["displayArtist"] = lyrics!.DisplayArtist,
                    ["displayTitle"] = lyrics.DisplayTitle,
                    ["lang"] = string.IsNullOrWhiteSpace(lyrics.Language) ? "xxx" : lyrics.Language,
                    ["offset"] = lyrics.OffsetMilliseconds,
                    ["synced"] = lyrics.Synced,
                    ["line"] = lyrics.Lines.Select(line => lyrics.Synced
                        ? (object)new { start = line.StartMilliseconds, value = line.Text }
                        : new { value = line.Text }).ToList()
                };
                if (enhanced) entry["kind"] = "main";
                if (agents.Count > 0)
                    entry["agents"] = agents.Select(agent =>
                    {
                        var value = new Dictionary<string, object?> { ["id"] = agent.Id, ["role"] = agent.Role };
                        if (agent.Name != null) value["name"] = agent.Name;
                        return value;
                    }).ToList();
                if (cueLines.Count > 0)
                    entry["cueLine"] = cueLines.Select(item =>
                    {
                        var cueLine = new Dictionary<string, object?> { ["index"] = item.Index };
                        if (agents.Count > 0) cueLine["agentId"] = item.Line.AgentId;
                        cueLine["start"] = item.Line.StartMilliseconds;
                        if (item.End is { } end) cueLine["end"] = end;
                        cueLine["value"] = item.Line.Text;
                        cueLine["cue"] = item.Line.Cues!.Select(cue =>
                        {
                            var value = new Dictionary<string, object?> { ["start"] = cue.StartMilliseconds };
                            if (item.End != null) value["end"] = cue.EndMilliseconds;
                            value["value"] = cue.Text;
                            value["byteStart"] = cue.ByteStart;
                            value["byteEnd"] = cue.ByteEnd;
                            return value;
                        }).ToList();
                        return cueLine;
                    }).ToList();
                lyricsList = new { structuredLyrics = new[] { entry } };
            }

            return CreateJsonResponse(new
            {
                status = "ok",
                version = SubsonicVersion,
                lyricsList
            });
        }

        var ns = XNamespace.Get(SubsonicNamespace);
        var lyricsListElement = new XElement(ns + "lyricsList");
        if (hasContent)
        {
            var structured = new XElement(ns + "structuredLyrics",
                new XAttribute("displayArtist", lyrics!.DisplayArtist),
                new XAttribute("displayTitle", lyrics.DisplayTitle),
                new XAttribute("lang", string.IsNullOrWhiteSpace(lyrics.Language) ? "xxx" : lyrics.Language),
                new XAttribute("offset", lyrics.OffsetMilliseconds),
                new XAttribute("synced", lyrics.Synced.ToString().ToLowerInvariant()));
            if (enhanced) structured.Add(new XAttribute("kind", "main"));
            foreach (var line in lyrics.Lines)
            {
                var element = new XElement(ns + "line", line.Text);
                if (lyrics.Synced)
                {
                    element.Add(new XAttribute("start", line.StartMilliseconds));
                }

                structured.Add(element);
            }

            foreach (var agent in agents)
                structured.Add(new XElement(ns + "agent", new XAttribute("id", agent.Id), new XAttribute("role", agent.Role),
                    agent.Name == null ? null : new XAttribute("name", agent.Name)));
            foreach (var item in cueLines)
            {
                var cueLine = new XElement(ns + "cueLine", new XAttribute("index", item.Index),
                    agents.Count == 0 ? null : new XAttribute("agentId", item.Line.AgentId!),
                    new XAttribute("start", item.Line.StartMilliseconds));
                if (item.End is { } end) cueLine.Add(new XAttribute("end", end));
                cueLine.Add(new XAttribute("value", item.Line.Text));
                foreach (var cue in item.Line.Cues!)
                {
                    var element = new XElement(ns + "cue", cue.Text, new XAttribute("start", cue.StartMilliseconds));
                    if (item.End != null) element.Add(new XAttribute("end", cue.EndMilliseconds!.Value));
                    element.Add(new XAttribute("byteStart", cue.ByteStart), new XAttribute("byteEnd", cue.ByteEnd));
                    cueLine.Add(element);
                }
                structured.Add(cueLine);
            }

            lyricsListElement.Add(structured);
        }

        return Xml(new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                lyricsListElement)));
    }

    private static ContentResult Xml(XDocument answer)
    {
        Readable(answer.Root!);
        return new ContentResult { Content = answer.ToString(), ContentType = "application/xml" };
    }

    // XML can't carry most control characters, and one in a title or a lyrics line would fail the whole answer. A space
    // keeps the positions of the words.
    private static XElement Readable(XElement element)
    {
        foreach (var part in element.DescendantsAndSelf())
        {
            foreach (var attribute in part.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                if (Readable(attribute.Value) is { } value) attribute.Value = value;
            foreach (var text in part.Nodes().OfType<XText>())
                if (Readable(text.Value) is { } value) text.Value = value;
        }
        return element;
    }

    /// <summary>The text with a space for everything XML can't carry, or null when it can carry all of it.</summary>
    private static string? Readable(string text)
    {
        char[]? changed = null;
        for (var index = 0; index < text.Length; index++)
        {
            if (XmlConvert.IsXmlChar(text[index])) continue;
            if (index + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[index + 1], text[index])) index++;
            else (changed ??= text.ToCharArray())[index] = ' ';
        }
        return changed == null ? null : new(changed);
    }

    // The spec puts "end" on every cue of a cue line or on none, so a line with a word whose end nobody knows gets none.
    private static List<(int Index, SubsonicLyricLine Line, long? End)> CueLines(SubsonicStructuredLyrics? lyrics) =>
        (lyrics?.Lines ?? []).SelectMany((line, index) => (line.Vocals ?? [line]).Select(vocal => (Index: index, Line: vocal)))
            .Where(item => item.Line.Cues is { Count: > 0 })
            .Select(item => (item.Index, item.Line, item.Line.Cues!.All(cue => cue.EndMilliseconds.HasValue)
                ? item.Line.Cues![^1].EndMilliseconds : null))
            .ToList();

    /// <param name="songs">The album's rows in the answer's format, when some of them are the listener's own files.</param>
    public IActionResult CreateAlbumResponse(string format, Album album, IEnumerable<object>? songs = null)
    {
        if (format == "json")
        {
            var result = ConvertAlbumToJson(album);
            result["isCompilation"] = ReleaseType(album) == "Compilation";
            result["song"] = songs ?? album.Songs.Select(ConvertSongToJson).ToList();
            return CreateJsonResponse(new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["version"] = SubsonicVersion,
                ["album"] = result
            });
        }

        var ns = XNamespace.Get(SubsonicNamespace);
        var albumElement = ConvertAlbumToXml(album, ns);
        albumElement.Add(songs ?? album.Songs.Select(song => ConvertSongToXml(song, ns)));
        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                albumElement
            )
        );
        return Xml(doc);
    }

    // Subsonic has no equivalent discovery surface, so external playlists project as albums.
    public IActionResult CreatePlaylistAsAlbumResponse(string format, ExternalPlaylist playlist, List<Song> tracks)
    {
        var artistName = $"🎵 {char.ToUpper(playlist.Provider[0])}{playlist.Provider.Substring(1)}";
        if (!string.IsNullOrEmpty(playlist.CuratorName))
        {
            artistName += $" {playlist.CuratorName}";
        }

        var artistId = $"curator-{playlist.Provider}-{playlist.CuratorName?.ToLowerInvariant().Replace(" ", "-") ?? "unknown"}";

        var genres = tracks
            .Where(s => !string.IsNullOrEmpty(s.Genre))
            .Select(s => s.Genre!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var genreString = genres.Count > 0 ? string.Join(", ", genres) : "Playlist";

        if (format == "json")
        {
            var album = new Dictionary<string, object?>
            {
                ["id"] = playlist.Id,
                ["name"] = playlist.Name,
                ["artist"] = artistName,
                ["artistId"] = artistId,
                ["songCount"] = tracks.Count,
                ["genre"] = genreString,
                ["isCompilation"] = false,
                ["song"] = tracks.Select(ConvertSongToJson).ToList()
            };
            if (TryGetTotalDuration(tracks, out var totalDuration)) album["duration"] = totalDuration;
            if (playlist.CreatedDate.HasValue)
            {
                album["year"] = playlist.CreatedDate.Value.Year;
                album["created"] = playlist.CreatedDate.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            }
            if (!string.IsNullOrWhiteSpace(playlist.CoverUrl)) album["coverArt"] = playlist.Id;

            return CreateJsonResponse(new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["version"] = SubsonicVersion,
                ["album"] = album
            });
        }

        var ns = XNamespace.Get(SubsonicNamespace);
        var albumElement = new XElement(ns + "album",
            new XAttribute("id", playlist.Id),
            new XAttribute("name", playlist.Name),
            new XAttribute("artist", artistName),
            new XAttribute("artistId", artistId),
            new XAttribute("songCount", tracks.Count),
            new XAttribute("genre", genreString)
        );

        if (TryGetTotalDuration(tracks, out var xmlDuration))
            albumElement.Add(new XAttribute("duration", xmlDuration));
        if (!string.IsNullOrWhiteSpace(playlist.CoverUrl))
            albumElement.Add(new XAttribute("coverArt", playlist.Id));

        if (playlist.CreatedDate.HasValue)
        {
            albumElement.Add(new XAttribute("year", playlist.CreatedDate.Value.Year));
            albumElement.Add(new XAttribute("created", playlist.CreatedDate.Value.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)));
        }

        foreach (var song in tracks)
        {
            albumElement.Add(ConvertSongToXml(song, ns));
        }

        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                albumElement
            )
        );
        return Xml(doc);
    }

    public IActionResult CreateArtistResponse(string format, Artist artist, List<Album> albums,
        IReadOnlyDictionary<string, object>? nativeAlbums = null)
    {
        if (format == "json")
        {
            return CreateJsonResponse(new
            {
                status = "ok",
                version = SubsonicVersion,
                artist = new
                {
                    id = artist.Id,
                    name = artist.Name,
                    coverArt = artist.Id,
                    albumCount = albums.Count,
                    artistImageUrl = artist.ImageUrl,
                    album = albums.Select(a => nativeAlbums?.GetValueOrDefault(a.Id) ?? ConvertAlbumToJson(a)).ToList()
                }
            });
        }

        var ns = XNamespace.Get(SubsonicNamespace);
        var doc = new XDocument(
            new XElement(ns + "subsonic-response",
                new XAttribute("status", "ok"),
                new XAttribute("version", SubsonicVersion),
                new XElement(ns + "artist",
                    new XAttribute("id", artist.Id),
                    new XAttribute("name", artist.Name),
                    new XAttribute("coverArt", artist.Id),
                    new XAttribute("albumCount", albums.Count),
                    albums.Select(a => nativeAlbums?.GetValueOrDefault(a.Id) is XElement native
                        ? new XElement(native) : ConvertAlbumToXml(a, ns))
                )
            )
        );
        return Xml(doc);
    }

    // The protocol requires the hyphenated top-level key.
    public IActionResult CreateJsonResponse(object responseContent)
    {
        var response = new Dictionary<string, object>
        {
            ["subsonic-response"] = responseContent
        };
        return new JsonResult(response);
    }

    public Dictionary<string, object> ConvertSongToJson(Song song)
    {
        var result = new Dictionary<string, object>
        {
            ["id"] = song.Id,
            ["isDir"] = false,
            ["title"] = ExternalTrackPresentation.Title(song, ExternalTrackPresentation.Preferences(httpContexts?.HttpContext)),
            ["type"] = "music",
            ["mediaType"] = "song",
            ["isVideo"] = false,
            ["isExternal"] = !song.IsLocal,
            ["isrc"] = string.IsNullOrWhiteSpace(song.Isrc) ? [] : new[] { song.Isrc },
            ["genres"] = string.IsNullOrWhiteSpace(song.Genre)
                ? []
                : new[] { new Dictionary<string, string> { ["name"] = song.Genre } },
            ["artists"] = KnownArtists(song)
                .Select(artist => new Dictionary<string, string>
                {
                    ["id"] = artist.Id,
                    ["name"] = artist.Name
                }).ToList(),
            ["explicitStatus"] = ExplicitStatus(song)
        };

        if (song.OriginalItemId != null) result["originalItemId"] = song.OriginalItemId;
        if (!string.IsNullOrWhiteSpace(song.AlbumId))
        {
            result["parent"] = song.AlbumId;
            result["albumId"] = song.AlbumId;
        }
        if (!string.IsNullOrWhiteSpace(song.Album)) result["album"] = song.Album;
        if (!string.IsNullOrWhiteSpace(song.Artist))
        {
            result["artist"] = song.Artist;
            result["displayArtist"] = song.Artist;
        }
        if (!string.IsNullOrWhiteSpace(song.ArtistId)) result["artistId"] = song.ArtistId;
        if (song.Duration is > 0) result["duration"] = song.Duration.Value;
        if (song.Track is > 0) result["track"] = song.Track.Value;
        if (song.DiscNumber is > 0) result["discNumber"] = song.DiscNumber.Value;
        if (song.Year is > 0) result["year"] = song.Year.Value;
        if (song.Bpm is > 0) result["bpm"] = song.Bpm.Value;
        if (!string.IsNullOrWhiteSpace(song.Genre)) result["genre"] = song.Genre;
        var albumArtist = !string.IsNullOrWhiteSpace(song.AlbumArtist) ? song.AlbumArtist : song.Artist;
        if (!string.IsNullOrWhiteSpace(albumArtist)) result["displayAlbumArtist"] = albumArtist;
        if (!string.IsNullOrWhiteSpace(song.Composer)) result["displayComposer"] = song.Composer;

        if (song.IsLocal || !string.IsNullOrWhiteSpace(song.CoverArtUrl))
        {
            result["coverArt"] = song.Id;
        }

        if (TryGetKnownMediaType(song.LocalPath, out var suffix, out var contentType))
        {
            result["suffix"] = suffix;
            result["contentType"] = contentType;
        }
        else if (!song.IsLocal)
        {
            result["contentType"] = UnknownSongContentType;
        }

        AddSongDescription(song, result);
        AddTrackMetadata(song, result);
        return result;
    }

    public Dictionary<string, object?> ConvertAlbumToJson(Album album)
    {
        var result = new Dictionary<string, object?>
        {
            ["id"] = album.Id,
            ["name"] = album.Title,
            ["isExternal"] = !album.IsLocal
        };
        if (!string.IsNullOrWhiteSpace(album.Artist))
        {
            result["artist"] = album.Artist;
            result["displayArtist"] = album.Artist;
        }
        if (!string.IsNullOrWhiteSpace(album.ArtistId)) result["artistId"] = album.ArtistId;
        if (album.Songs.Count > 0) result["songCount"] = album.Songs.Count;
        else if (album.SongCount.HasValue) result["songCount"] = album.SongCount.Value;
        if (TryGetTotalDuration(album.Songs, out var duration)) result["duration"] = duration;
        if (album.Year is > 0) result["year"] = album.Year.Value;
        if (album.IsLocal || !string.IsNullOrWhiteSpace(album.CoverArtUrl))
        {
            result["coverArt"] = album.Id;
        }

        if (!string.IsNullOrWhiteSpace(album.Genre))
        {
            result["genre"] = album.Genre;
        }

        AddAlbumDescription(album, result);
        return result;
    }

    public object ConvertArtistToJson(Artist artist)
    {
        var result = new Dictionary<string, object>
        {
            ["id"] = artist.Id,
            ["name"] = artist.Name,
            ["albumCount"] = artist.AlbumCount ?? 0,
            ["isExternal"] = !artist.IsLocal
        };
        if (artist.IsLocal || !string.IsNullOrWhiteSpace(artist.ImageUrl))
        {
            result["coverArt"] = artist.Id;
        }

        return result;
    }

    public XElement ConvertSongToXml(Song song, XNamespace ns)
    {
        var element = new XElement(ns + "song",
            new XAttribute("id", song.Id),
            new XAttribute("isDir", "false"),
            new XAttribute("title", ExternalTrackPresentation.Title(song, ExternalTrackPresentation.Preferences(httpContexts?.HttpContext))),
            new XAttribute("type", "music"),
            new XAttribute("mediaType", "song"),
            new XAttribute("isVideo", "false"),
            new XAttribute("isExternal", (!song.IsLocal).ToString().ToLowerInvariant()),
            new XAttribute("explicitStatus", ExplicitStatus(song))
        );

        if (song.OriginalItemId != null) element.SetAttributeValue("originalItemId", song.OriginalItemId);
        if (!string.IsNullOrWhiteSpace(song.Isrc))
            element.Add(new XElement(ns + "isrc", song.Isrc));
        if (!string.IsNullOrWhiteSpace(song.Genre))
            element.Add(new XElement(ns + "genres", new XAttribute("name", song.Genre)));
        foreach (var artist in KnownArtists(song))
            element.Add(new XElement(ns + "artists",
                new XAttribute("id", artist.Id),
                new XAttribute("name", artist.Name)));

        if (!string.IsNullOrWhiteSpace(song.AlbumId))
        {
            element.Add(new XAttribute("parent", song.AlbumId));
            element.Add(new XAttribute("albumId", song.AlbumId));
        }
        if (!string.IsNullOrWhiteSpace(song.Album)) element.Add(new XAttribute("album", song.Album));
        if (!string.IsNullOrWhiteSpace(song.Artist))
        {
            element.Add(new XAttribute("artist", song.Artist));
            element.Add(new XAttribute("displayArtist", song.Artist));
        }
        if (!string.IsNullOrWhiteSpace(song.ArtistId))
        {
            element.Add(new XAttribute("artistId", song.ArtistId));
        }
        if (song.Duration is > 0) element.Add(new XAttribute("duration", song.Duration.Value));
        if (song.Track is > 0) element.Add(new XAttribute("track", song.Track.Value));
        if (song.DiscNumber is > 0) element.Add(new XAttribute("discNumber", song.DiscNumber.Value));
        if (song.Year is > 0) element.Add(new XAttribute("year", song.Year.Value));
        if (song.Bpm is > 0) element.Add(new XAttribute("bpm", song.Bpm.Value));
        var albumArtist = !string.IsNullOrWhiteSpace(song.AlbumArtist) ? song.AlbumArtist : song.Artist;
        if (!string.IsNullOrWhiteSpace(albumArtist))
            element.Add(new XAttribute("displayAlbumArtist", albumArtist));
        if (!string.IsNullOrWhiteSpace(song.Composer))
            element.Add(new XAttribute("displayComposer", song.Composer));

        if (song.IsLocal || !string.IsNullOrWhiteSpace(song.CoverArtUrl))
        {
            element.Add(new XAttribute("coverArt", song.Id));
        }

        if (!string.IsNullOrWhiteSpace(song.Genre))
        {
            element.Add(new XAttribute("genre", song.Genre));
        }

        if (TryGetKnownMediaType(song.LocalPath, out var suffix, out var contentType))
        {
            element.Add(new XAttribute("suffix", suffix));
            element.Add(new XAttribute("contentType", contentType));
        }
        else if (!song.IsLocal)
        {
            element.Add(new XAttribute("contentType", UnknownSongContentType));
        }

        AddSongDescription(song, element);
        AddTrackMetadata(song, element);
        return Readable(element);
    }

    private static List<(string Id, string Name)> KnownArtists(Song song)
    {
        var artists = song.Artists
            .Select((name, index) => (Name: name, Index: index))
            .Where(artist => !string.IsNullOrWhiteSpace(artist.Name) &&
                             artist.Index < song.ArtistIds.Count &&
                             !string.IsNullOrWhiteSpace(song.ArtistIds[artist.Index]))
            .Select(artist => (song.ArtistIds[artist.Index], artist.Name))
            .ToList();

        if (artists.Count == 0 &&
            !string.IsNullOrWhiteSpace(song.ArtistId) &&
            !string.IsNullOrWhiteSpace(song.Artist))
        {
            artists.Add((song.ArtistId, song.Artist));
        }

        return artists;
    }

    private static string ExplicitStatus(Song song) => song.ExplicitContentLyrics switch
    {
        1 => "explicit",
        0 or 3 => "clean",
        _ => string.Empty
    };

    public XElement ConvertAlbumToXml(Album album, XNamespace ns)
    {
        var element = new XElement(ns + "album",
            new XAttribute("id", album.Id),
            new XAttribute("name", album.Title),
            new XAttribute("isExternal", (!album.IsLocal).ToString().ToLower())
        );

        if (!string.IsNullOrWhiteSpace(album.Artist))
        {
            element.Add(new XAttribute("artist", album.Artist));
            element.Add(new XAttribute("displayArtist", album.Artist));
        }
        if (!string.IsNullOrWhiteSpace(album.ArtistId))
            element.Add(new XAttribute("artistId", album.ArtistId));
        if (album.Songs.Count > 0) element.Add(new XAttribute("songCount", album.Songs.Count));
        else if (album.SongCount.HasValue) element.Add(new XAttribute("songCount", album.SongCount.Value));
        if (TryGetTotalDuration(album.Songs, out var duration))
            element.Add(new XAttribute("duration", duration));
        if (album.Year is > 0) element.Add(new XAttribute("year", album.Year.Value));
        if (album.IsLocal || !string.IsNullOrWhiteSpace(album.CoverArtUrl))
        {
            element.Add(new XAttribute("coverArt", album.Id));
        }

        if (!string.IsNullOrWhiteSpace(album.Genre))
        {
            element.Add(new XAttribute("genre", album.Genre));
        }

        AddAlbumDescription(album, element);
        return Readable(element);
    }

    /// <summary>Renders an album as a folder-based directory entry (search2), named by <c>title</c>.</summary>
    public Dictionary<string, object> ConvertAlbumToDirectoryJson(Album album)
    {
        var result = new Dictionary<string, object>
        {
            ["id"] = album.Id,
            ["isDir"] = true,
            ["title"] = album.Title,
            ["album"] = album.Title,
            ["isExternal"] = !album.IsLocal
        };
        if (!string.IsNullOrWhiteSpace(album.Artist)) result["artist"] = album.Artist;
        if (!string.IsNullOrWhiteSpace(album.ArtistId)) result["artistId"] = album.ArtistId;
        if (album.Year is > 0) result["year"] = album.Year.Value;
        if (!string.IsNullOrWhiteSpace(album.Genre)) result["genre"] = album.Genre;
        if (album.IsLocal || !string.IsNullOrWhiteSpace(album.CoverArtUrl)) result["coverArt"] = album.Id;
        return result;
    }

    /// <summary>Renders an album as a folder-based directory entry (search2), named by <c>title</c>.</summary>
    public XElement ConvertAlbumToDirectoryXml(Album album, XNamespace ns)
    {
        var element = new XElement(ns + "album",
            new XAttribute("id", album.Id),
            new XAttribute("isDir", "true"),
            new XAttribute("title", album.Title),
            new XAttribute("album", album.Title),
            new XAttribute("isExternal", (!album.IsLocal).ToString().ToLowerInvariant()));
        if (!string.IsNullOrWhiteSpace(album.Artist)) element.Add(new XAttribute("artist", album.Artist));
        if (!string.IsNullOrWhiteSpace(album.ArtistId)) element.Add(new XAttribute("artistId", album.ArtistId));
        if (album.Year is > 0) element.Add(new XAttribute("year", album.Year.Value));
        if (!string.IsNullOrWhiteSpace(album.Genre)) element.Add(new XAttribute("genre", album.Genre));
        if (album.IsLocal || !string.IsNullOrWhiteSpace(album.CoverArtUrl))
            element.Add(new XAttribute("coverArt", album.Id));
        return Readable(element);
    }

    public XElement ConvertArtistToXml(Artist artist, XNamespace ns)
    {
        var element = new XElement(ns + "artist",
            new XAttribute("id", artist.Id),
            new XAttribute("name", artist.Name),
            new XAttribute("albumCount", artist.AlbumCount ?? 0),
            new XAttribute("isExternal", (!artist.IsLocal).ToString().ToLower())
        );
        if (artist.IsLocal || !string.IsNullOrWhiteSpace(artist.ImageUrl))
        {
            element.Add(new XAttribute("coverArt", artist.Id));
        }

        return Readable(element);
    }

    public object ConvertSubsonicJsonElement(JsonElement element, bool isLocal)
    {
        var dict = new Dictionary<string, object>();
        foreach (var prop in element.EnumerateObject())
        {
            dict[prop.Name] = ConvertJsonValue(prop.Value);
        }
        dict["isExternal"] = !isLocal;
        return dict;
    }

    public XElement ConvertSubsonicXmlElement(XElement element, string type)
    {
        var newElement = new XElement(element);
        newElement.SetAttributeValue("isExternal", "false");
        return newElement;
    }

    private object ConvertJsonValue(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.TryGetInt32(out var i) ? i : value.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Array => value.EnumerateArray().Select(ConvertJsonValue).ToList(),
            JsonValueKind.Object => value.EnumerateObject().ToDictionary(p => p.Name, p => ConvertJsonValue(p.Value)),
            JsonValueKind.Null => null!,
            _ => value.ToString()
        };
    }

    private static bool TryGetKnownMediaType(
        string? path,
        out string suffix,
        out string contentType)
    {
        suffix = Path.GetExtension(path ?? string.Empty).TrimStart('.').ToLowerInvariant();
        contentType = suffix switch
        {
            "mp3" => "audio/mpeg",
            "flac" => "audio/flac",
            "ogg" => "audio/ogg",
            "m4a" => "audio/mp4",
            "aac" => "audio/aac",
            "wav" => "audio/wav",
            _ => string.Empty
        };
        return contentType.Length > 0;
    }

    private static bool TryGetTotalDuration(
        IReadOnlyCollection<Song> songs,
        out int duration)
    {
        duration = 0;
        if (songs.Count == 0 || songs.Any(song => song.Duration is not > 0)) return false;
        try
        {
            duration = checked(songs.Sum(song => song.Duration!.Value));
            return true;
        }
        catch (OverflowException)
        {
            return false;
        }
    }
}
