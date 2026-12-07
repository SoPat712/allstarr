using System.Text.Json;
using allstarr.Core.ClientApi;
using allstarr.Core.Enrichment;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class LibraryPromotionTests
{
    private readonly Guid secondRecording = Guid.CreateVersion7();
    private readonly Guid thirdRecording = Guid.CreateVersion7();

    [Fact]
    public async Task Allowance_HoldsAnAdditionPastTheLimitAndStartsItOnceTheWindowFrees()
    {
        var administrator = await AddPromotionUserAsync(true);
        await SaveAllowanceAsync(administrator, new(Requests: 1));
        var batch = AllowanceService();
        var first = (await batch.StartOrRequestAsync(Context, Request())).Run!;

        var held = (await batch.StartOrRequestAsync(Context, AlbumRequest(secondRecording, "second"))).Request!;

        Assert.Equal("waiting", held.State);
        Assert.Null(held.RunId);
        Assert.Equal(("waitingForAllowance", "Waiting for your allowance to free up; it starts by itself then."),
            (ClientLibraryAdditions.From(held).State, ClientLibraryAdditions.From(held).Reason));
        // Asking again joins the waiting addition instead of queueing another.
        Assert.Equal(held.Id, (await batch.StartOrRequestAsync(Context, AlbumRequest(secondRecording, "again"))).Request!.Id);
        var status = await batch.AllowanceAsync(Context);
        Assert.Equal((true, 1, (int?)1, 1, true), (status.Limited, status.Used, status.Limit, status.Waiting, status.UsedUp));
        Assert.Equal(first.CreatedAt.AddDays(7), status.FreesAt);
        Assert.False((await batch.AllowanceAsync(administrator)).Limited);
        Assert.Equal(status.FreesAt, await batch.ReleaseWaitingAsync(owner));

        await using (var db = factory.CreateDbContext())
        {
            (await db.Set<PromotionRunRecord>().SingleAsync(item => item.Id == first.Id)).CreatedAt = DateTimeOffset.UtcNow.AddDays(-8);
            await db.SaveChangesAsync();
        }
        Assert.Null(await batch.ReleaseWaitingAsync(owner));

        await using var verify = factory.CreateDbContext();
        var started = await verify.PromotionRequests.SingleAsync(item => item.Id == held.Id);
        Assert.Equal("approved", started.State);
        Assert.Equal($"request:{held.Id:N}", (await verify.Set<PromotionRunRecord>().SingleAsync(item => item.Id == started.RunId)).RequestKey);
        Assert.Contains(await verify.AuditEvents.Where(item => item.SubjectId == held.Id.ToString("N")).Select(item => item.Action).ToArrayAsync(),
            action => action == "request-started");
    }

    [Fact]
    public async Task Allowance_CountsAnAlbumAsOneAndFreesUpWhenARequestIsDeclined()
    {
        await SetPromotionRoleAsync(false, false);
        var administrator = await AddPromotionUserAsync(true);
        await SaveAllowanceAsync(administrator, new(Requests: 2, PeriodDays: 30));
        var batch = AllowanceService();
        var album = (await batch.StartOrRequestAsync(Context, Request())).Request!;
        Assert.Equal((3, 1), (album.SongCount, (await batch.AllowanceAsync(Context)).Used));
        var second = (await batch.StartOrRequestAsync(Context, AlbumRequest(secondRecording, "second"))).Request!;
        var third = (await batch.StartOrRequestAsync(Context, AlbumRequest(thirdRecording, "third"))).Request!;
        Assert.Equal(("pending", "waiting"), (second.State, third.State));

        await batch.DeclineRequestAsync(administrator, second.Id, null);
        Assert.Equal(1, (await batch.AllowanceAsync(Context)).Used);
        Assert.Null(await batch.ReleaseWaitingAsync(owner));

        // A listener who needs approval gets a request for the administrator once there is room.
        Assert.Equal("pending", (await batch.GetRequestAsync(Context, third.Id)).State);
        Assert.Equal(2, (await batch.AllowanceAsync(Context)).Used);
    }

    [Fact]
    public async Task Allowance_StorageBudgetHoldsAdditionsOnceTheirFilesFillIt()
    {
        var administrator = await AddPromotionUserAsync(true);
        await SaveAllowanceAsync(administrator, new(StorageBytes: 100));
        var batch = AllowanceService();
        var first = (await batch.StartOrRequestAsync(Context, Request())).Run!;
        await using (var db = factory.CreateDbContext())
        {
            var run = await db.Set<PromotionRunRecord>().SingleAsync(item => item.Id == first.Id);
            var album = LibraryPromotionService.ReadAlbum(run)!;
            foreach (var track in album.Tracks) (track.Outcome, track.Length) = ("Placed", 60);
            run.PlanJson = JsonSerializer.Serialize(album);
            await db.SaveChangesAsync();
        }

        var held = (await batch.StartOrRequestAsync(Context, AlbumRequest(secondRecording, "second"))).Request!;

        Assert.Equal("waiting", held.State);
        var status = await batch.AllowanceAsync(Context);
        Assert.Equal((180L, (long?)100, (int?)null), (status.UsedBytes, status.StorageBytes, status.Limit));
        Assert.Equal(first.CreatedAt.AddDays(7), status.FreesAt);
        // The listener can withdraw an addition that waits.
        Assert.Equal("cancelled", (await batch.CancelRequestAsync(Context, held.Id)).State);
        Assert.Equal(0, (await batch.AllowanceAsync(Context)).Waiting);
    }

    [Fact]
    public async Task Allowance_SavingTheHouseholdWithoutItKeepsItAndRefusesLimitsOutOfRange()
    {
        var administrator = await AddPromotionUserAsync(true);
        var household = new PromotionProfiles(factory);
        Assert.False((await household.GetHouseholdAsync(administrator)).Allowance!.Enabled);
        await household.SaveHouseholdAsync(administrator, new(new() { NamingConfirmed = true }, "admins", new(Requests: 5, PeriodDays: 30)));

        var saved = await household.SaveHouseholdAsync(administrator, new(new() { NamingConfirmed = true }, "admins"));

        Assert.Equal(new PromotionAllowance(5, 30), saved.Allowance);
        Assert.Equal(new PromotionAllowance(5, 30), (await household.GetHouseholdAsync(administrator)).Allowance);
        foreach (var invalid in new PromotionAllowance[] { new(Requests: 0), new(PeriodDays: 0), new(StorageBytes: 0), new(Requests: 1, PeriodDays: 400) })
            await Assert.ThrowsAsync<ArgumentException>(() => household.SaveHouseholdAsync(administrator,
                new(new() { NamingConfirmed = true }, "admins", invalid)));
        Assert.False((await household.SaveHouseholdAsync(administrator, new(new() { NamingConfirmed = true }, "admins", new()))).Allowance!.Enabled);
    }

    private PromoteSongRequest AlbumRequest(Guid recording, string key) => new(recording, artifactId, rootId, "music", key);

    private Task SaveAllowanceAsync(ProtocolExecutionContext administrator, PromotionAllowance allowance) =>
        new PromotionProfiles(factory).SaveHouseholdAsync(administrator, new(new() { NamingConfirmed = true }, "admins-and-trusted-listeners", allowance));

    // Three albums: the first has three songs, the others one each.
    private LibraryPromotionService AllowanceService()
    {
        var catalog = new Mock<IPromotionCatalog>();
        Song Song(Guid id, string album, string release, int track) => new()
        {
            CanonicalRecordingId = id,
            Title = "Song " + track,
            Artist = "Artist",
            Album = album,
            Year = 2022,
            Track = track,
            AlbumId = release,
            ExternalProvider = "source"
        };
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Song(recordingId, "Album", "release", 1), Song(Guid.CreateVersion7(), "Album", "release", 2),
                Song(Guid.CreateVersion7(), "Album", "release", 3) });
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), secondRecording, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Song(secondRecording, "Second Album", "release-2", 1) });
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), thirdRecording, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { Song(thirdRecording, "Third Album", "release-3", 1) });
        return BatchService(catalog.Object, Mock.Of<IPromotionAcquisition>());
    }
}
