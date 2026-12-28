using System.Text.Json.Nodes;
using System.Xml.Linq;
using allstarr.Core.Music;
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
