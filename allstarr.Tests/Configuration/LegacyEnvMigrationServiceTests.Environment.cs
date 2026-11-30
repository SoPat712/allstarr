using System.Text.Json;
using allstarr.Core.Configuration;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class LegacyEnvMigrationServiceTests
{
    [Fact]
    public async Task Environment_ComposeOnlyInstallImportsAccountsPlaylistLinksAndSettings()
    {
        // Every variable the version 2 compose file passes, at its default, plus the values an install filled in.
        var variables = LegacyComposeFixture.DefaultEnvironment();
        variables["Backend__Type"] = "Jellyfin";
        variables["Jellyfin__ApiKey"] = "env-private-media-key";
        variables["Deezer__Arl"] = "env-private-arl";
        variables["SpotifyApi__SessionCookie"] = "env-private-cookie";
        variables["SpotifyImport__Playlists"] = """[["Release Radar","source-id","target-id","first","0 8 * * *"]]""";
        variables["Cache__LyricsDays"] = "21";
        variables["PATH"] = "/usr/local/bin";
        var source = LegacyComposeEnvironment.BuildDocument(variables);
        Assert.NotNull(source);

        var service = CreateService();
        var preview = await service.PreviewAsync(source, Actor());
        Assert.True(preview.CanApply, string.Join(" | ", preview.Conflicts));
        Assert.Equal("21", Assert.Single(preview.Items, item => item.Key == "CACHE_LYRICS_DAYS").ValuePreview);
        Assert.Equal("import_playlist_link", Assert.Single(preview.PlaylistHandoffs).Action);
        Assert.Contains(preview.ProviderAccounts, item => item.ProviderId == "deezer" && item.Action == "create_disabled_if_missing");
        Assert.Contains(preview.ProviderAccounts, item => item.ProviderId == "spotify" && item.Action == "create_disabled_if_missing");
        Assert.DoesNotContain(preview.Items, item => item.Key == "PATH");
        Assert.All(preview.Items.Where(item => item.Sensitive), item => Assert.Null(item.ValuePreview));
        Assert.DoesNotContain("env-private", JsonSerializer.Serialize(preview), StringComparison.Ordinal);

        var result = await service.ApplyAsync(preview.PreviewToken, preview.Revision, true, Actor());
        Assert.True(result.Success);
        Assert.Equal(1, result.PlaylistLinksCreated);
        Assert.DoesNotContain("env-private", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        await using var db = await _factory.CreateDbContextAsync();
        var providers = await db.ProviderAccounts.Where(item => item.OwnerUserId == null).Select(item => item.ProviderId).ToListAsync();
        Assert.Equal(new[] { "deezer", "spotify" }, providers.Order(StringComparer.Ordinal).ToArray());
        Assert.Contains(await db.RuntimeSettings.ToListAsync(), item => item.Key == "Cache:LyricsDays");
        Assert.Equal("target-id", (await db.PlaylistLinks.SingleAsync()).TargetPlaylistId);
    }

    [Fact]
    public async Task Environment_DocumentIsStableSoARepeatedPreviewKeepsItsRevision()
    {
        var variables = new Dictionary<string, string>
        {
            ["Cache__LyricsDays"] = "21",
            ["Deezer__Arl"] = "env-private-arl",
            ["Jellyfin__ExplicitFilter"] = "All"
        };
        var service = CreateService();
        var first = await service.PreviewAsync(LegacyComposeEnvironment.BuildDocument(variables)!, Actor());
        var reordered = new Dictionary<string, string>(variables.Reverse());
        var second = await service.PreviewAsync(LegacyComposeEnvironment.BuildDocument(reordered)!, Actor());
        Assert.Equal(first.SourceSha256, second.SourceSha256);
        Assert.Equal(first.Revision, second.Revision);
    }
}
