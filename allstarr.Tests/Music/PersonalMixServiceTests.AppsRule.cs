using allstarr.Core.ClientApi;
using allstarr.Core.Playlists;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class PersonalMixServiceTests
{
    // The client API's mix list and the media server's playlist list answer "is this mix in my apps" for the same mixes,
    // so a service feed whose account is turned off must be missing from both, and back on both once it is on again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServiceFeedMixes_ShowInAppsOnBothSurfacesOnlyWhileTheirAccountIsOn(bool accountOn)
    {
        protocol = "jellyfin";
        publish = true;
        await using (var db = factory.CreateDbContext())
        {
            (await db.Users.SingleAsync(item => item.Id == owner)).BackendType = protocol;
            await db.SaveChangesAsync();
        }
        var feeds = new[]
        {
            await ExternalLink("listenbrainz", "createdfor:weekly-jams"),
            await ExternalLink("listenbrainz", "createdfor:weekly-exploration"),
            await ExternalLink("lastfm", "loved"),
            await ExternalLink("lastfm", "similar"),
            await ExternalLink("lastfm", "top:1month:50")
        };
        var ids = feeds.Select(link => link.Id).ToHashSet();
        if (!accountOn)
        {
            await using var db = factory.CreateDbContext();
            foreach (var account in await db.ProviderAccounts.Where(item => item.OwnerUserId == owner).ToArrayAsync())
                account.Enabled = false;
            await db.SaveChangesAsync();
        }

        var mixes = (await NewService().ListAsync(Context(owner))).Where(mix => ids.Contains(mix.Id)).ToArray();
        var clientInApps = mixes.Where(mix => MixReader.IsInApps(mix, publish)).Select(mix => mix.Id).ToHashSet();
        var virtualization = new PlaylistVirtualizationService(factory, new(factory, access.Object), access.Object, personalMixes: NewService());
        var jellyfinListed = (await virtualization.ListAsync(Context(owner))).Select(item => item.LinkId)
            .Where(ids.Contains).ToHashSet();

        Assert.Equal(jellyfinListed.Order(), clientInApps.Order());
        Assert.Equal(accountOn ? ids.Order().ToArray() : [], clientInApps.Order().ToArray());
        if (!accountOn)
            Assert.All(mixes, mix => Assert.NotNull(mix.AppsUnavailableReason));
    }
}
