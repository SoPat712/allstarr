using System.Text.Json.Nodes;
using System.Xml.Linq;
using allstarr.Core.Music;
using allstarr.Core.Protocols.Subsonic;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using allstarr.Services.Subsonic;

namespace allstarr.Controllers;

public partial class SubsonicController
{
    private async Task<List<object>> ReadOwnedArtistAlbumsAsync(Artist artist, IReadOnlyList<Album> catalog,
        SubsonicRequestParameters parameters, string format)
    {
        var artistName = artist.Name;
        var artistKey = FuzzyMatcher.NormalizeForMatching(artistName);
        if (artistKey.Length == 0 || catalog.Count == 0) return [];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var request = SubsonicRequestParameters.FromDictionary(parameters.Select(RelayAuthParameters))
                .SetValue("f", format);
            var search = await _proxyService.RelayRawAsync("rest/search3.view", request
                .SetValue("query", artistName).SetValue("artistCount", "20")
                .SetValue("albumCount", "0").SetValue("songCount", "0"), deadline.Token);
            if (!search.IsSuccessStatusCode) return [];
            var candidates = _modelMapper.ParseSearchResponse(search.Body, search.ContentType).Artists
                .Select(row => SubsonicModelMapper.ToNativeItem(row, MusicItemKind.Artist))
                .Where(item => item.Id.Length > 0 && FuzzyMatcher.NormalizeForMatching(item.Name) == artistKey)
                .Take(5);
            foreach (var candidate in candidates)
            {
                var native = await _proxyService.RelayRawAsync("rest/getArtist.view", request.SetValue("id", candidate.Id), deadline.Token);
                if (!native.IsSuccessStatusCode) continue;
                var rows = _modelMapper.ParseSearchResponse(native.Body, native.ContentType, "artist").Albums;
                var albums = DescribeNativeAlbums(rows, artistName);
                // Require a shared release before adding a same-named library artist's albums.
                if (albums.Any(owned => catalog.Any(album => MusicAlbumReleases.Compatible(owned, album) &&
                        MusicAlbumReleases.FamilyKey(owned) == MusicAlbumReleases.FamilyKey(album))))
                {
                    foreach (var row in rows) FileUnder(row, candidate.Id, artist.Id);
                    return rows;
                }
            }
        }
        catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning("Library albums for the service artist were unavailable ({ExceptionType})", error.GetType().Name);
        }
        return [];
    }

    // Apps list the albums that carry the open page's id as the artist's own, so the library's id for the same artist
    // gives way to it. Everybody else's credit stays.
    private static void FileUnder(object row, string libraryArtistId, string pageArtistId)
    {
        if (row is XElement xml)
        {
            foreach (var id in xml.Elements().Where(child => child.Name.LocalName == "artists").Select(child => child.Attribute("id"))
                         .Append(xml.Attribute("artistId")))
                if (id?.Value == libraryArtistId) id.Value = pageArtistId;
            return;
        }
        if (row is not Dictionary<string, object> json) return;
        if (json.GetValueOrDefault("artistId") is string lead && lead == libraryArtistId) json["artistId"] = pageArtistId;
        if (json.GetValueOrDefault("artists") is not List<object> credits) return;
        foreach (var credit in credits.OfType<Dictionary<string, object>>())
            if (credit.GetValueOrDefault("id") is string id && id == libraryArtistId) credit["id"] = pageArtistId;
    }

    // An album page never waits longer than this for the listener's copies of the songs it lacks.
    private static readonly TimeSpan LibraryCopyWait = TimeSpan.FromSeconds(3);

    // An album's songs that come from a service. One the listener has on another release is that file, so its plays, star and
    // lyrics are the library's, shown at its place on this album.
    private async Task<List<object>> AlbumSongRowsAsync(IReadOnlyList<Song> songs, SubsonicRequestParameters parameters, string format)
    {
        var copies = new Dictionary<Song, object>(ReferenceEqualityComparer.Instance);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        limit.CancelAfter(LibraryCopyWait);
        try
        {
            var native = new SubsonicNativeMusicSearch(_proxyService, _modelMapper, _responseBuilder, SubsonicRequestParameters
                .FromDictionary(parameters.Select(RelayAuthParameters)), format);
            foreach (var entry in await _musicSearch.ProjectSongsAsync(CurrentProtocolContext, songs, native, limit.Token, cacheSearch: true))
                if (entry is { Native: { } copy, Origin: { } song }) copies[song] = copy.Payload;
        }
        catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogDebug("Library copies of an album's songs were not read in time");
        }
        return [.. songs.Select(song =>
        {
            object row = format == "json" ? _responseBuilder.ConvertSongToJson(song)
                : _responseBuilder.ConvertSongToXml(song, XNamespace.Get("http://subsonic.org/restapi"));
            if (!copies.TryGetValue(song, out var copy)) return row;
            PutAtAlbumPlace(copy, row);
            return copy;
        })];
    }

    private static void PutAtAlbumPlace(object copy, object place)
    {
        foreach (var key in new[] { "album", "albumId", "parent", "track", "discNumber", "coverArt" })
            if (copy is XElement xml && place is XElement xmlPlace)
            {
                if (xmlPlace.Attribute(key) is { } value) xml.SetAttributeValue(key, value.Value);
                // Without a cover of its own the place shows the file's; any other value is the other release's.
                else if (key != "coverArt") xml.SetAttributeValue(key, null);
            }
            else if (copy is Dictionary<string, object> json && place is Dictionary<string, object> jsonPlace)
            {
                if (jsonPlace.TryGetValue(key, out var value)) json[key] = value;
                else if (key != "coverArt") json.Remove(key);
            }
    }

    /// <summary>A library artist's name, or nothing when the media server doesn't give it.</summary>
    private async Task<string> ReadLibraryArtistNameAsync(string id, SubsonicRequestParameters parameters)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var native = await _proxyService.RelayRawAsync("rest/getArtist.view", SubsonicRequestParameters
                .FromDictionary(parameters.Select(RelayAuthParameters)).SetValue("f", "json").SetValue("id", id), deadline.Token);
            return native.IsSuccessStatusCode &&
                JsonNode.Parse(native.Body)?["subsonic-response"]?["artist"]?["name"] is JsonValue name && name.TryGetValue<string>(out var text)
                    ? text.Trim() : "";
        }
        catch (Exception error) when (error is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning("The library artist's name was unavailable ({ExceptionType})", error.GetType().Name);
            return "";
        }
    }
}
