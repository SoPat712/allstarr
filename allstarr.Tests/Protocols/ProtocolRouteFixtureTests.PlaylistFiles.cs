using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using allstarr.Core.Playlists;
using allstarr.Core.Storage;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_APlaylistFileIsPreviewedReadAgainWithOtherColumnsAndImportedAsAPlaylist()
    {
        using var factory = ClientMeFactory();
        using var client = CreateClientApiClient(factory);
        var (owner, _) = await SeedClientMeAsync(factory, false);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");

        using var sent = await client.PostAsync("/allstarr/v1/me/playlists/files?fileName=" + Uri.EscapeDataString("late drive.csv"),
            new StringContent("Performer one,Digital Love,Discovery\nPerformer two,D.A.N.C.E.,Cross\n", Encoding.UTF8, "text/csv"));
        var sentBody = await sent.Content.ReadAsStringAsync();
        Assert.True(sent.StatusCode == HttpStatusCode.OK, sentBody);
        var preview = JsonNode.Parse(sentBody)!;
        Assert.Equal("late drive", preview["name"]!.GetValue<string>());
        Assert.Equal(2, preview["songCount"]!.GetValue<int>());
        Assert.Equal(3, preview["columns"]!.AsArray().Count);
        Assert.Equal("Digital Love", preview["songs"]![0]!["title"]!.GetValue<string>());
        var uploadId = preview["uploadId"]!.GetValue<string>();

        using var mapped = await client.PutAsJsonAsync($"/allstarr/v1/me/playlists/files/{uploadId}/mapping", new { title = 1, artist = 0, album = 2 });
        var mappedBody = await mapped.Content.ReadAsStringAsync();
        Assert.True(mapped.StatusCode == HttpStatusCode.OK, mappedBody);
        Assert.Equal("Discovery", JsonNode.Parse(mappedBody)!["songs"]![0]!["album"]!.GetValue<string>());

        using var imported = await client.PostAsJsonAsync($"/allstarr/v1/me/playlists/files/{uploadId}/import", new { name = "Late drive" });
        var importedBody = await imported.Content.ReadAsStringAsync();
        Assert.True(imported.StatusCode == HttpStatusCode.OK, importedBody);
        var playlist = JsonNode.Parse(importedBody)!;
        Assert.Equal("Late drive", playlist["name"]!.GetValue<string>());
        Assert.Equal(PlaylistFiles.ProviderId, playlist["source"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(playlist["playlistLibraryId"]!.GetValue<string>()));

        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        var link = await db.PlaylistLinks.AsNoTracking().SingleAsync(item => item.SourceProviderId == PlaylistFiles.ProviderId);
        Assert.Equal(owner, link.OwnerUserId);
        Assert.Equal(playlist["id"]!.GetValue<string>(), link.Id.ToString("N"));
        Assert.Null(link.ProviderAccountId);
        Assert.Equal(PlaylistImportMode.OneTime, link.ImportMode);
        Assert.Contains(await db.Jobs.AsNoTracking().ToListAsync(), job => job.Type == "playlist.materialize" && job.OwnerUserId == owner);
        var upload = await db.PlaylistFileUploads.AsNoTracking().SingleAsync();
        Assert.NotNull(upload.ImportedAt);
        Assert.Null(upload.ExpiresAt);

        // An imported file is no longer a preview: it cannot be imported twice or read again with other columns.
        using var again = await client.PostAsJsonAsync($"/allstarr/v1/me/playlists/files/{uploadId}/import", new { });
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task ClientApiV2_AFileThatNamesNoSongIsRefusedWithItsReason()
    {
        using var factory = ClientMeFactory();
        using var client = CreateClientApiClient(factory);
        await SeedClientMeAsync(factory, false);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");

        using var response = await client.PostAsync("/allstarr/v1/me/playlists/files",
            new ByteArrayContent([137, 80, 78, 71, 0, 0, 0, 13]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("playlist_file_unsupported", await response.Content.ReadAsStringAsync());
        using var missing = await client.PostAsJsonAsync($"/allstarr/v1/me/playlists/files/{Guid.CreateVersion7():N}/import", new { });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
