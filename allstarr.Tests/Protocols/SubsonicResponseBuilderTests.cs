using Microsoft.AspNetCore.Mvc;
using allstarr.Models.Domain;
using allstarr.Models.Subsonic;
using allstarr.Services.Subsonic;
using allstarr.Core.Protocols.Subsonic;
using System.Text.Json;
using System.Xml.Linq;

namespace allstarr.Tests;

public class SubsonicResponseBuilderTests
{
    private readonly SubsonicResponseBuilder _builder;

    public SubsonicResponseBuilderTests()
    {
        _builder = new SubsonicResponseBuilder();
    }

    [Fact]
    public void AlbumRowsPreserveVerifiedCleanEvidence()
    {
        var album = new Album { Id = "clean", Title = "Album (Clean)", IsExplicit = false };
        Assert.Equal("clean", _builder.ConvertAlbumToJson(album)["explicitStatus"]);
        Assert.Equal("clean", _builder.ConvertAlbumToXml(album, XNamespace.None).Attribute("explicitStatus")!.Value);
    }

    [Theory]
    [InlineData("album", "Album")]
    [InlineData("single", "Single")]
    [InlineData("ep", "EP")]
    [InlineData("compile", "Compilation")]
    [InlineData("appearance", null)]
    [InlineData(null, null)]
    public void AlbumRowsNameTheirReleaseTypeOnlyWhenItIsKnown(string? given, string? sent)
    {
        var album = new Album { Id = "typed", Title = "Album", ReleaseType = given };
        string[] expected = sent == null ? [] : [sent];
        Assert.Equal(expected, _builder.ConvertAlbumToJson(album).GetValueOrDefault("releaseTypes") as string[] ?? []);
        Assert.Equal(expected, _builder.ConvertAlbumToXml(album, XNamespace.None).Elements("releaseTypes").Select(type => type.Value));
        var opened = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(_builder.CreateAlbumResponse("json", album)).Value));
        Assert.Equal(sent == "Compilation", opened.RootElement.GetProperty("subsonic-response").GetProperty("album").GetProperty("isCompilation").GetBoolean());
    }

    [Theory]
    [InlineData("2017-07-21", null, "2017-07-21T00:00:00Z")]
    [InlineData(null, 2017, "2017-01-01T00:00:00Z")]
    [InlineData(null, null, null)]
    public void AServiceAlbumCountsAsAddedTheDayItCameOut(string? date, int? year, string? expected)
    {
        var album = new Album { Id = "ext-fixture-album-1", Title = "Lust for Life", Artist = "Lana Del Rey", ReleaseDate = date, Year = year };
        Assert.Equal(expected, _builder.ConvertAlbumToJson(album).GetValueOrDefault("created"));
        Assert.Equal(expected, _builder.ConvertAlbumToXml(album, XNamespace.None).Attribute("created")?.Value);
    }

    [Fact]
    public void CreateLyricsBySongIdResponse_Json_SyncedBuildsOpenSubsonicShape()
    {
        var lyrics = new SubsonicStructuredLyrics(
            "Daft Punk",
            "Get Lucky",
            "xxx",
            0,
            true,
            [new SubsonicLyricLine(1_000, "one")]);

        var result = _builder.CreateLyricsBySongIdResponse("json", lyrics);

        var root = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value))
            .RootElement.GetProperty("subsonic-response");
        var structured = root.GetProperty("lyricsList").GetProperty("structuredLyrics")[0];
        Assert.Equal("Daft Punk", structured.GetProperty("displayArtist").GetString());
        Assert.True(structured.GetProperty("synced").GetBoolean());
        Assert.Equal(1_000, structured.GetProperty("line")[0].GetProperty("start").GetInt64());
    }

    [Fact]
    public void Xml_CarriesAServicesNamesWhateverIsInThem()
    {
        var song = new Song { Id = "one", Title = "Half\ud83d a \ud83d\ude00", Artist = "Art\uffffist", Album = "Al\u0001bum" };

        var answer = XDocument.Parse(Assert.IsType<ContentResult>(_builder.CreateSongResponse("xml", song)).Content!);

        XNamespace ns = "http://subsonic.org/restapi";
        var element = answer.Root!.Element(ns + "song")!;
        Assert.StartsWith("Half  a \ud83d\ude00", element.Attribute("title")!.Value);
        Assert.Equal("Art ist", element.Attribute("artist")!.Value);
        Assert.Equal("Al bum", _builder.ConvertSongToXml(song, ns).Attribute("album")!.Value);
    }

    [Fact]
    public void CreateLyricsBySongIdResponse_Xml_UnsyncedOmitsStart()
    {
        var lyrics = new SubsonicStructuredLyrics(
            "Art\u0001ist",
            "Title\ufffe",
            "xxx",
            0,
            false,
            [new SubsonicLyricLine(0, "plain\u0001line")]);

        var result = Assert.IsType<ContentResult>(
            _builder.CreateLyricsBySongIdResponse("xml", lyrics));

        var document = XDocument.Parse(result.Content!);
        XNamespace ns = "http://subsonic.org/restapi";
        var structured = document.Root!.Element(ns + "lyricsList")!.Element(ns + "structuredLyrics")!;
        var line = Assert.Single(structured.Elements(ns + "line"));
        Assert.Null(line.Attribute("start"));
        Assert.Equal("plain line", line.Value);
    }

    [Fact]
    public void CreateLyricsBySongIdResponse_WithoutEnhancedKeepsVersionOneShape()
    {
        var lyrics = new SubsonicStructuredLyrics("Artist", "Title", "xxx", 0, true,
            [new SubsonicLyricLine(1_000, "Hello", [new SubsonicLyricCue(1_000, 1_400, 0, 1, "He"), new SubsonicLyricCue(1_400, 1_800, 2, 4, "llo")])]);
        var structured = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(_builder.CreateLyricsBySongIdResponse("json", lyrics)).Value))
            .RootElement.GetProperty("subsonic-response").GetProperty("lyricsList").GetProperty("structuredLyrics")[0];
        Assert.False(structured.TryGetProperty("kind", out _));
        Assert.False(structured.TryGetProperty("cueLine", out _));
    }

    [Fact]
    public void CreateLyricsBySongIdResponse_EnhancedLeavesEveryEndOffWhenOneWordHasNoEnd()
    {
        var lyrics = new SubsonicStructuredLyrics("Artist", "Title", "xxx", 0, true,
        [
            new SubsonicLyricLine(1_000, "Hello", [new SubsonicLyricCue(1_000, 1_400, 0, 1, "He"), new SubsonicLyricCue(1_400, null, 2, 4, "llo")]),
            new SubsonicLyricLine(3_000, "No words")
        ]);
        var structured = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(
                _builder.CreateLyricsBySongIdResponse("json", lyrics, enhanced: true)).Value))
            .RootElement.GetProperty("subsonic-response").GetProperty("lyricsList").GetProperty("structuredLyrics")[0];
        var cueLine = Assert.Single(structured.GetProperty("cueLine").EnumerateArray());
        Assert.False(cueLine.TryGetProperty("end", out _));
        Assert.All(cueLine.GetProperty("cue").EnumerateArray(), cue => Assert.False(cue.TryGetProperty("end", out _)));
        Assert.Equal(["start", "value", "byteStart", "byteEnd"], cueLine.GetProperty("cue")[1].EnumerateObject().Select(item => item.Name));
    }

    [Theory]
    [InlineData("json")]
    [InlineData("xml")]
    public void CreateLyricsBySongIdResponse_EnhancedNamesWhoSingsEachCueLine(string format)
    {
        var lyrics = new SubsonicStructuredLyrics("Artist", "Title", "xxx", 0, true,
            [new SubsonicLyricLine(1_000, "Hello (hey)", Vocals:
            [
                new SubsonicLyricLine(1_000, "Hello", [new SubsonicLyricCue(1_000, 1_800, 0, 4, "Hello")], "v1"),
                new SubsonicLyricLine(1_500, "(hey)", [new SubsonicLyricCue(1_500, 1_900, 0, 4, "(hey)")], "v1-bg")
            ])],
            [new SubsonicLyricAgent("v1", "main", "First Singer"), new SubsonicLyricAgent("v1-bg", "bg")]);
        var result = _builder.CreateLyricsBySongIdResponse(format, lyrics, enhanced: true);
        if (format == "json")
        {
            var structured = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value))
                .RootElement.GetProperty("subsonic-response").GetProperty("lyricsList").GetProperty("structuredLyrics")[0];
            Assert.Equal("Hello (hey)", Assert.Single(structured.GetProperty("line").EnumerateArray()).GetProperty("value").GetString());
            Assert.Equal("""[{"id":"v1","role":"main","name":"First Singer"},{"id":"v1-bg","role":"bg"}]""", structured.GetProperty("agents").GetRawText());
            Assert.Equal([(0, "v1", "Hello"), (0, "v1-bg", "(hey)")], structured.GetProperty("cueLine").EnumerateArray().Select(line =>
                (line.GetProperty("index").GetInt32(), line.GetProperty("agentId").GetString()!, line.GetProperty("value").GetString()!)));
            return;
        }
        XNamespace ns = "http://subsonic.org/restapi";
        var element = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!).Root!.Element(ns + "lyricsList")!.Element(ns + "structuredLyrics")!;
        Assert.Equal(["line", "agent", "agent", "cueLine", "cueLine"], element.Elements().Select(child => child.Name.LocalName));
        Assert.Equal([("v1", "main", "First Singer"), ("v1-bg", "bg", null)], element.Elements(ns + "agent").Select(agent =>
            (agent.Attribute("id")!.Value, agent.Attribute("role")!.Value, agent.Attribute("name")?.Value)));
        Assert.Equal([("0", "v1", "Hello"), ("0", "v1-bg", "(hey)")], element.Elements(ns + "cueLine").Select(line =>
            (line.Attribute("index")!.Value, line.Attribute("agentId")!.Value, line.Attribute("value")!.Value)));
    }

    [Fact]
    public void CreateLyricsBySongIdResponse_EnhancedUnsyncedLyricsHaveNoCueLines()
    {
        var lyrics = new SubsonicStructuredLyrics("Artist", "Title", "xxx", 0, false,
            [new SubsonicLyricLine(0, "Hello", [new SubsonicLyricCue(1_000, 1_400, 0, 4, "Hello")])]);
        var document = XDocument.Parse(Assert.IsType<ContentResult>(_builder.CreateLyricsBySongIdResponse("xml", lyrics, enhanced: true)).Content!);
        XNamespace ns = "http://subsonic.org/restapi";
        var structured = document.Root!.Element(ns + "lyricsList")!.Element(ns + "structuredLyrics")!;
        Assert.Equal("main", structured.Attribute("kind")!.Value);
        Assert.Empty(structured.Elements(ns + "cueLine"));
    }

    [Fact]
    public void StructuredLyricsMapperReadsEnhancedLrcWordTagsAsByteOffsetCues()
    {
        var lyrics = SubsonicStructuredLyricsMapper.Map(new Song { Title = "Title", Artist = "Artist" },
            new allstarr.Models.Lyrics.LyricsInfo { SyncedLyrics = "[00:01.00]<00:01.00>Café <00:01.50>olé<00:02.00>" });
        var line = Assert.Single(lyrics!.Lines);
        Assert.Equal("Café olé", line.Text);
        Assert.Equal([new SubsonicLyricCue(1_000, 1_500, 0, 5, "Café "), new SubsonicLyricCue(1_500, 2_000, 6, 9, "olé")], line.Cues!);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("xml")]
    public void CreateLyricsBySongIdResponse_MissingLyricsReturnsSuccessfulEmptyList(string format)
    {
        var result = _builder.CreateLyricsBySongIdResponse(format, null);

        if (format == "json")
        {
            var root = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value))
                .RootElement.GetProperty("subsonic-response");
            Assert.False(root.GetProperty("lyricsList").TryGetProperty("structuredLyrics", out _));
            return;
        }

        var document = XDocument.Parse(Assert.IsType<ContentResult>(result).Content!);
        XNamespace ns = "http://subsonic.org/restapi";
        Assert.Empty(document.Root!.Element(ns + "lyricsList")!.Elements());
    }

    [Fact]
    public void CreateResponse_JsonFormat_ReturnsJsonWithOkStatus()
    {
        var result = _builder.CreateResponse("json", "testElement", new { });

        var jsonResult = Assert.IsType<JsonResult>(result);
        Assert.NotNull(jsonResult.Value);

        // Serialize and deserialize to check structure
        var json = JsonSerializer.Serialize(jsonResult.Value);
        var doc = JsonDocument.Parse(json);
        Assert.Equal("ok", doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        Assert.Equal("1.16.1", doc.RootElement.GetProperty("subsonic-response").GetProperty("version").GetString());
    }

    [Fact]
    public void CreateResponse_XmlFormat_ReturnsXmlWithOkStatus()
    {
        var result = _builder.CreateResponse("xml", "testElement", new { });

        var contentResult = Assert.IsType<ContentResult>(result);
        Assert.Equal("application/xml", contentResult.ContentType);

        var doc = XDocument.Parse(contentResult.Content!);
        var root = doc.Root!;
        Assert.Equal("subsonic-response", root.Name.LocalName);
        Assert.Equal("ok", root.Attribute("status")?.Value);
        Assert.Equal("1.16.1", root.Attribute("version")?.Value);
    }

    [Fact]
    public void CreateError_JsonFormat_ReturnsJsonWithError()
    {
        var result = _builder.CreateError("json", 70, "Test error message");

        var jsonResult = Assert.IsType<JsonResult>(result);
        var json = JsonSerializer.Serialize(jsonResult.Value);
        var doc = JsonDocument.Parse(json);
        var response = doc.RootElement.GetProperty("subsonic-response");

        Assert.Equal("failed", response.GetProperty("status").GetString());
        Assert.Equal(70, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("Test error message", response.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void CreateError_XmlFormat_ReturnsXmlWithError()
    {
        var result = _builder.CreateError("xml", 70, "Test error message");

        var contentResult = Assert.IsType<ContentResult>(result);
        Assert.Equal("application/xml", contentResult.ContentType);

        var doc = XDocument.Parse(contentResult.Content!);
        var root = doc.Root!;
        Assert.Equal("failed", root.Attribute("status")?.Value);

        var ns = root.GetDefaultNamespace();
        var errorElement = root.Element(ns + "error");
        Assert.NotNull(errorElement);
        Assert.Equal("70", errorElement.Attribute("code")?.Value);
        Assert.Equal("Test error message", errorElement.Attribute("message")?.Value);
    }

    [Fact]
    public void CreateSongResponse_JsonFormat_ReturnsSongData()
    {
        var song = new Song
        {
            Id = "song123",
            Title = "Test Song",
            Artist = "Test Artist",
            Album = "Test Album",
            Duration = 180,
            Track = 5,
            Year = 2023,
            Genre = "Rock",
            LocalPath = "/music/test.mp3"
        };

        var result = _builder.CreateSongResponse("json", song);

        var jsonResult = Assert.IsType<JsonResult>(result);
        var json = JsonSerializer.Serialize(jsonResult.Value);
        var doc = JsonDocument.Parse(json);
        var songData = doc.RootElement.GetProperty("subsonic-response").GetProperty("song");

        Assert.Equal("song123", songData.GetProperty("id").GetString());
        Assert.Equal("Test Song [A]", songData.GetProperty("title").GetString());
        Assert.Equal("Test Artist", songData.GetProperty("artist").GetString());
        Assert.Equal("Test Album", songData.GetProperty("album").GetString());
        Assert.Equal(180, songData.GetProperty("duration").GetInt32());
        Assert.Equal(5, songData.GetProperty("track").GetInt32());
        Assert.Equal(2023, songData.GetProperty("year").GetInt32());
        Assert.Equal("mp3", songData.GetProperty("suffix").GetString());
        Assert.Equal("audio/mpeg", songData.GetProperty("contentType").GetString());
    }

    [Fact]
    public void CreateSongResponse_XmlFormat_ReturnsSongData()
    {
        var song = new Song
        {
            Id = "song123",
            Title = "Test Song",
            Artist = "Test Artist",
            Album = "Test Album",
            Duration = 180
        };

        var result = _builder.CreateSongResponse("xml", song);

        var contentResult = Assert.IsType<ContentResult>(result);
        Assert.Equal("application/xml", contentResult.ContentType);

        var doc = XDocument.Parse(contentResult.Content!);
        var ns = doc.Root!.GetDefaultNamespace();
        var songElement = doc.Root!.Element(ns + "song");
        Assert.NotNull(songElement);
        Assert.Equal("song123", songElement.Attribute("id")?.Value);
        Assert.Equal("Test Song [A]", songElement.Attribute("title")?.Value);
        Assert.Equal("false", songElement.Attribute("isDir")?.Value);
        Assert.Equal("music", songElement.Attribute("type")?.Value);
        Assert.Equal("false", songElement.Attribute("isVideo")?.Value);
        Assert.Null(songElement.Attribute("suffix"));
        Assert.Equal("application/octet-stream", songElement.Attribute("contentType")?.Value);
        Assert.Null(songElement.Attribute("coverArt"));
        Assert.Null(songElement.Attribute("track"));
        Assert.Null(songElement.Attribute("discNumber"));
        Assert.Null(songElement.Attribute("year"));
    }

    [Fact]
    public void ConvertSongToXml_UsesOnlyKnownMediaAndArtworkFacts()
    {
        var song = new Song
        {
            Id = "song-1",
            Title = "Fixture",
            IsLocal = true,
            LocalPath = "/library/fixture.flac",
            AlbumId = "album-1",
            ArtistId = "artist-1",
            DiscNumber = 2
        };

        var element = _builder.ConvertSongToXml(song, XNamespace.Get("http://subsonic.org/restapi"));

        Assert.Equal("album-1", element.Attribute("parent")?.Value);
        Assert.Equal("album-1", element.Attribute("albumId")?.Value);
        Assert.Equal("artist-1", element.Attribute("artistId")?.Value);
        Assert.Equal("2", element.Attribute("discNumber")?.Value);
        Assert.Equal("flac", element.Attribute("suffix")?.Value);
        Assert.Equal("audio/flac", element.Attribute("contentType")?.Value);
        Assert.Equal("song-1", element.Attribute("coverArt")?.Value);
        Assert.Null(element.Attribute("duration"));
        Assert.Null(element.Attribute("track"));
        Assert.Null(element.Attribute("year"));
    }

    [Fact]
    public void ConvertSong_EmitsKnownOpenSubsonicFactsInJsonAndXml()
    {
        var song = new Song
        {
            Id = "song-1",
            Title = "Fixture",
            Artist = "Lead & Guest",
            ArtistId = "display-artist",
            Artists = ["Lead", "Guest", "Unknown"],
            ArtistIds = ["artist-1", "artist-2"],
            Genre = "Rock",
            Isrc = "USRC17607839",
            ExplicitContentLyrics = 1
        };

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(_builder.ConvertSongToJson(song)));
        Assert.Equal("song", json.RootElement.GetProperty("mediaType").GetString());
        Assert.Equal("USRC17607839", Assert.Single(json.RootElement.GetProperty("isrc").EnumerateArray()).GetString());
        Assert.Equal("Rock", Assert.Single(json.RootElement.GetProperty("genres").EnumerateArray()).GetProperty("name").GetString());
        var artists = json.RootElement.GetProperty("artists").EnumerateArray().ToArray();
        Assert.Equal(["artist-1", "artist-2"], artists.Select(artist => artist.GetProperty("id").GetString()));
        Assert.Equal(["Lead", "Guest"], artists.Select(artist => artist.GetProperty("name").GetString()));
        Assert.Equal("explicit", json.RootElement.GetProperty("explicitStatus").GetString());

        XNamespace ns = "http://subsonic.org/restapi";
        var xml = _builder.ConvertSongToXml(song, ns);
        Assert.Equal("song", xml.Attribute("mediaType")?.Value);
        Assert.Equal("USRC17607839", Assert.Single(xml.Elements(ns + "isrc")).Value);
        Assert.Equal("Rock", Assert.Single(xml.Elements(ns + "genres")).Attribute("name")?.Value);
        Assert.Equal(["artist-1", "artist-2"], xml.Elements(ns + "artists").Select(artist => artist.Attribute("id")?.Value));
        Assert.Equal(["Lead", "Guest"], xml.Elements(ns + "artists").Select(artist => artist.Attribute("name")?.Value));
        Assert.Equal("explicit", xml.Attribute("explicitStatus")?.Value);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData(0, "clean")]
    [InlineData(1, "explicit")]
    [InlineData(2, "")]
    [InlineData(3, "clean")]
    public void ConvertSong_MapsOnlyKnownExplicitStates(int? value, string expected)
    {
        var song = new Song { ExplicitContentLyrics = value };

        Assert.Equal(expected, _builder.ConvertSongToJson(song)["explicitStatus"]);
        Assert.Equal(expected, _builder.ConvertSongToXml(song, XNamespace.None).Attribute("explicitStatus")?.Value);
    }

    [Fact]
    public void CreateAlbumResponse_JsonFormat_ReturnsAlbumWithSongs()
    {
        var album = new Album
        {
            Id = "album123",
            Title = "Test Album",
            Artist = "Test Artist",
            Year = 2023,
            Songs = new List<Song>
            {
                new Song { Id = "song1", Title = "Song 1", Duration = 180 },
                new Song { Id = "song2", Title = "Song 2", Duration = 200 }
            }
        };

        var result = _builder.CreateAlbumResponse("json", album);

        var jsonResult = Assert.IsType<JsonResult>(result);
        var json = JsonSerializer.Serialize(jsonResult.Value);
        var doc = JsonDocument.Parse(json);
        var albumData = doc.RootElement.GetProperty("subsonic-response").GetProperty("album");

        Assert.Equal("album123", albumData.GetProperty("id").GetString());
        Assert.Equal("Test Album", albumData.GetProperty("name").GetString());
        Assert.Equal(2, albumData.GetProperty("songCount").GetInt32());
        Assert.Equal(380, albumData.GetProperty("duration").GetInt32());
    }

    [Fact]
    public void CreateAlbumResponse_XmlFormat_ReturnsAlbumWithSongs()
    {
        var album = new Album
        {
            Id = "album123",
            Title = "Test Album",
            Artist = "Test Artist",
            SongCount = 2,
            Songs = new List<Song>
            {
                new Song { Id = "song1", Title = "Song 1" },
                new Song { Id = "song2", Title = "Song 2" }
            }
        };

        var result = _builder.CreateAlbumResponse("xml", album);

        var contentResult = Assert.IsType<ContentResult>(result);
        Assert.Equal("application/xml", contentResult.ContentType);

        var doc = XDocument.Parse(contentResult.Content!);
        var ns = doc.Root!.GetDefaultNamespace();
        var albumElement = doc.Root!.Element(ns + "album");
        Assert.NotNull(albumElement);
        Assert.Equal("album123", albumElement.Attribute("id")?.Value);
        Assert.Equal("2", albumElement.Attribute("songCount")?.Value);
    }

    [Fact]
    public void CreateArtistResponse_JsonFormat_ReturnsArtistData()
    {
        var artist = new Artist
        {
            Id = "artist123",
            Name = "Test Artist"
        };
        var albums = new List<Album>
        {
            new Album { Id = "album1", Title = "Album 1" },
            new Album { Id = "album2", Title = "Album 2" }
        };

        var result = _builder.CreateArtistResponse("json", artist, albums);

        var jsonResult = Assert.IsType<JsonResult>(result);
        var json = JsonSerializer.Serialize(jsonResult.Value);
        var doc = JsonDocument.Parse(json);
        var artistData = doc.RootElement.GetProperty("subsonic-response").GetProperty("artist");

        Assert.Equal("artist123", artistData.GetProperty("id").GetString());
        Assert.Equal("Test Artist", artistData.GetProperty("name").GetString());
        Assert.Equal(2, artistData.GetProperty("albumCount").GetInt32());
    }

    [Fact]
    public void CreateArtistResponse_XmlFormat_ReturnsArtistData()
    {
        var artist = new Artist
        {
            Id = "artist123",
            Name = "Test Artist"
        };
        var albums = new List<Album>
        {
            new Album { Id = "album1", Title = "Album 1" },
            new Album { Id = "album2", Title = "Album 2" }
        };

        var result = _builder.CreateArtistResponse("xml", artist, albums);

        var contentResult = Assert.IsType<ContentResult>(result);
        Assert.Equal("application/xml", contentResult.ContentType);

        var doc = XDocument.Parse(contentResult.Content!);
        var ns = doc.Root!.GetDefaultNamespace();
        var artistElement = doc.Root!.Element(ns + "artist");
        Assert.NotNull(artistElement);
        Assert.Equal("artist123", artistElement.Attribute("id")?.Value);
        Assert.Equal("Test Artist", artistElement.Attribute("name")?.Value);
        Assert.Equal("2", artistElement.Attribute("albumCount")?.Value);
    }

    [Fact]
    public void CreateSongResponse_SongWithNullValues_HandlesGracefully()
    {
        var song = new Song
        {
            Id = "song123",
            Title = "Test Song"
            // Other fields are null
        };

        var result = _builder.CreateSongResponse("json", song);

        var jsonResult = Assert.IsType<JsonResult>(result);
        var json = JsonSerializer.Serialize(jsonResult.Value);
        var doc = JsonDocument.Parse(json);
        var songData = doc.RootElement.GetProperty("subsonic-response").GetProperty("song");

        Assert.Equal("song123", songData.GetProperty("id").GetString());
        Assert.Equal("Test Song [A]", songData.GetProperty("title").GetString());
        Assert.Equal("application/octet-stream", songData.GetProperty("contentType").GetString());
        foreach (var field in new[]
                 {
                     "parent", "album", "artist", "albumId", "artistId", "duration",
                     "track", "discNumber", "year", "suffix"
                 })
        {
            Assert.False(songData.TryGetProperty(field, out _), field);
        }
    }

    [Fact]
    public void CreateAlbumResponse_UnknownSongFacts_OmitsCountsAndDuration()
    {
        var album = new Album
        {
            Id = "album123",
            Title = "Empty Album",
            Artist = "Test Artist",
            Songs = new List<Song>()
        };

        var result = _builder.CreateAlbumResponse("json", album);

        var jsonResult = Assert.IsType<JsonResult>(result);
        var json = JsonSerializer.Serialize(jsonResult.Value);
        var doc = JsonDocument.Parse(json);
        var albumData = doc.RootElement.GetProperty("subsonic-response").GetProperty("album");

        Assert.False(albumData.TryGetProperty("songCount", out _));
        Assert.False(albumData.TryGetProperty("duration", out _));
    }

    [Fact]
    public void CreateAlbumResponse_IncompleteDurations_OmitsAggregateInBothFormats()
    {
        var album = new Album
        {
            Id = "album123",
            Title = "Partial Album",
            Songs =
            [
                new Song { Id = "song1", Title = "Known", Duration = 180 },
                new Song { Id = "song2", Title = "Unknown" }
            ]
        };

        var jsonResult = Assert.IsType<JsonResult>(_builder.CreateAlbumResponse("json", album));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(jsonResult.Value));
        Assert.False(json.RootElement.GetProperty("subsonic-response").GetProperty("album")
            .TryGetProperty("duration", out _));

        var xmlResult = Assert.IsType<ContentResult>(_builder.CreateAlbumResponse("xml", album));
        var document = XDocument.Parse(xmlResult.Content!);
        Assert.Null(document.Root!.Elements().Single().Attribute("duration"));
    }
}
