using System.Net;
using System.Text.Json;
using allstarr.Core.Identity;
using allstarr.Core.Music;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Smart;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // Jellyfin 10.9+ apps ask the permission route before offering edits, and an "Add to playlist" list reads the
    // listing instead: both must say that mixes and smart playlists are read-only, and neither may reveal hidden ids.
    [Fact]
    public async Task JellyfinMixesAndSmartPlaylists_AreReadOnlyInPermissionsAndListings()
    {
        using var factory = ClientMixFactory(new());
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var mix = await SeedClientMixAsync(factory);
        await factory.Services.GetRequiredService<IDurableRuntimeSettings>().ApplyBatchAsync([new(PersonalMixService.PublishKey, "true")], "fixture");
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var smartPlaylists = factory.Services.GetRequiredService<SmartPlaylistService>();
        var smart = await smartPlaylists.CreateAsync(owner, new("Saved hearts",
            JsonDocument.Parse("""{"all":[{"is":{"loved":true}}]}""").RootElement.Clone(), TimeZoneId: "UTC"));
        Assert.True((await smartPlaylists.RefreshAsync(owner, smart.Id, force: true))!.Generation > 0);
        var linked = Guid.NewGuid();
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            var account = Guid.NewGuid();
            db.ProviderAccounts.Add(new() { Id = account, OwnerUserId = owner, ProviderId = "spotify", Enabled = true });
            db.PlaylistLinks.Add(new()
            {
                Id = linked,
                OwnerUserId = owner,
                ProviderAccountId = account,
                SourceProviderId = "spotify",
                SourcePlaylistId = "saved-road-trip",
                SourcePlaylistIdHash = linked.ToString("N").PadRight(64, 'a'),
                TargetProtocol = "jellyfin",
                TargetBackendInstanceId = "primary",
                Mode = PlaylistLinkMode.Virtual,
                Enabled = true
            });
            db.PlaylistSourceSnapshots.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = owner,
                PlaylistLinkId = linked,
                ProviderAccountId = account,
                Name = "Saved road trip",
                SnapshotVersion = 1,
                ProviderRevision = "1",
                PayloadSha256 = new('a', 64),
                RetrievedAt = DateTimeOffset.UtcNow,
                PublishedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var mixId = PlaylistVirtualizationService.CreateProtocolId(mix.Id);
        var smartId = smart.PlaylistId;
        var linkedId = PlaylistVirtualizationService.CreateProtocolId(linked);
        var expected = new Dictionary<string, string> { [mixId] = "Mix", [smartId] = "Smart" };

        foreach (var id in expected.Keys)
        {
            using var mine = await client.GetAsync($"/Playlists/{id}/Users/listener");
            Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
            using (var body = JsonDocument.Parse(await mine.Content.ReadAsStringAsync()))
            {
                Assert.Equal("listener", body.RootElement.GetProperty("UserId").GetString());
                Assert.False(body.RootElement.GetProperty("CanEdit").GetBoolean());
            }
            using var users = await client.GetAsync($"/Playlists/{id}/Users");
            Assert.Equal(HttpStatusCode.OK, users.StatusCode);
            using (var body = JsonDocument.Parse(await users.Content.ReadAsStringAsync()))
                Assert.Equal(0, body.RootElement.GetArrayLength());
        }

        // CanDelete is one of Jellyfin's optional fields, so listings carry it when an app asks for it, as Jellyfin
        // does; the read-only marker and kind are always there.
        foreach (var fields in new[] { "", "&Fields=CanDelete" })
            foreach (var path in new[]
                     {
                         "/Items?IncludeItemTypes=Playlist&Recursive=true",
                         "/Users/listener/Items?IncludeItemTypes=Playlist&Recursive=true",
                         "/Items?IncludeItemTypes=Playlist&Recursive=true&SearchTerm=Saved"
                     })
            {
                using var response = await client.GetAsync(path + fields);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var rows = body.RootElement.GetProperty("Items").EnumerateArray()
                    .ToDictionary(row => row.GetProperty("Id").GetString()!, row => row.Clone());
                foreach (var (id, kind) in expected) AssertReadOnlyRow(rows[id], kind, canDelete: fields.Length > 0);
                AssertEditableRow(rows[linkedId]);
            }
        foreach (var (id, kind) in expected)
        {
            using var single = await client.GetAsync($"/Items/{id}");
            Assert.Equal(HttpStatusCode.OK, single.StatusCode);
            using var body = JsonDocument.Parse(await single.Content.ReadAsStringAsync());
            AssertReadOnlyRow(body.RootElement, kind, canDelete: true);
        }

        // Another listener, and an id nobody has, can't learn that these playlists exist.
        client.DefaultRequestHeaders.Remove("X-Emby-Token");
        client.DefaultRequestHeaders.Add("X-Emby-Token", "other-token");
        foreach (var id in new[] { mixId, smartId, PlaylistVirtualizationService.CreateProtocolId(Guid.NewGuid()) })
        {
            using var other = await client.GetAsync($"/Playlists/{id}/Users/other");
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
            using var users = await client.GetAsync($"/Playlists/{id}/Users");
            Assert.Equal(HttpStatusCode.NotFound, users.StatusCode);
        }

        static void AssertReadOnlyRow(JsonElement row, string kind, bool canDelete)
        {
            Assert.True(row.GetProperty("AllstarrReadOnly").GetBoolean());
            Assert.Equal(canDelete, row.TryGetProperty("CanDelete", out var delete));
            if (canDelete) Assert.False(delete.GetBoolean());
            Assert.Equal(kind, row.GetProperty("AllstarrPlaylistKind").GetString());
        }

        static void AssertEditableRow(JsonElement row)
        {
            Assert.False(row.TryGetProperty("AllstarrReadOnly", out _));
            Assert.Equal("Yours", row.GetProperty("AllstarrPlaylistKind").GetString());
        }
    }
}
