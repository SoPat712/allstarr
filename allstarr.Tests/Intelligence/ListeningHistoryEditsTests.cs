using allstarr.Core.Intelligence;
using allstarr.Core.Jobs;
using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed class ListeningHistoryEditsTests : IAsyncLifetime
{
    private readonly Guid _listener = Guid.CreateVersion7();
    private readonly Guid _other = Guid.CreateVersion7();
    private readonly IntelligenceScope _scope;
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private SqliteTestDatabase _database = null!;
    private Factory _factory = null!;
    private ListeningHistoryEdits _edits = null!;

    public ListeningHistoryEditsTests() => _scope = new(_listener, "jellyfin", "main");

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Users.AddRange(User(_listener, "listener"), User(_other, "other-listener"));
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _listener,
                Protocol = "jellyfin",
                BackendInstanceId = "main",
                ProviderId = "allstarr",
                ResourceKind = "personal-mixes",
                ExternalIdHash = new string('a', 64),
                PayloadJson = "{}",
                PayloadSha256 = new string('b', 64),
                SnapshotVersion = 1,
                BackendPrincipalId = "listener",
                ProviderRevision = "1",
                CorrelationId = "history-edits-test",
                RetrievedAt = _now
            });
            await db.SaveChangesAsync();
        }
        var clock = new SystemPlatformClock();
        var options = new DurableJobOptions();
        _edits = new(_factory, new DurableJobQueue(_factory, options, new JobPayloadPolicy(options), clock), clock);
    }

    [Fact]
    public async Task AListenerRemovesOnePlayAndOnlyThatPlayAndTheirMixesAreRebuilt()
    {
        var keep = await PlayAsync(_listener, "Get Lucky", "Daft Punk", _now.AddHours(-2));
        var remove = await PlayAsync(_listener, "Around the World", "Daft Punk", _now.AddHours(-1));
        var others = await PlayAsync(_other, "Around the World", "Daft Punk", _now.AddHours(-1));

        Assert.False(await _edits.RemoveAsync(_scope, others, default));
        Assert.True(await _edits.RemoveAsync(_scope, remove, default));
        Assert.False(await _edits.RemoveAsync(_scope, remove, default));

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal([keep, others], (await db.ListeningEvents.OrderBy(item => item.ListenedAt).Select(item => item.Id).ToListAsync()).Order());
        Assert.Contains(await db.Jobs.ToListAsync(), job => job.Type == PersonalMixService.JobType && job.OwnerUserId == _listener);
    }

    [Fact]
    public async Task CorrectingTheSongClearsTheOldMatchSoTheHistoryMatcherMatchesTheNewWords()
    {
        var play = await PlayAsync(_listener, "Get Lucky", "Daft Punk", _now.AddHours(-1), matched: true);

        var edited = await _edits.EditAsync(_scope, play, new(Title: "Instant Crush", Album: ""), default);

        Assert.NotNull(edited);
        Assert.Equal("Instant Crush", edited.Title);
        Assert.False(edited.Matched);
        await using var db = await _factory.CreateDbContextAsync();
        var row = await db.ListeningEvents.SingleAsync();
        Assert.Equal("Instant Crush", row.Title);
        Assert.Equal("Daft Punk", row.Artist);
        Assert.Null(row.Album);
        Assert.Null(row.CanonicalRecordingId);
        Assert.Null(row.Isrc);
        Assert.StartsWith("edited:", row.TrackReference, StringComparison.Ordinal);
        Assert.Contains(await db.Jobs.ToListAsync(), job => job.Type == ListeningHistoryResolution.JobTypeName);
    }

    [Fact]
    public async Task MovingAPlayInTimeKeepsTheSongAndItsMatch()
    {
        var play = await PlayAsync(_listener, "Get Lucky", "Daft Punk", _now.AddHours(-1), matched: true);
        var earlier = _now.AddDays(-3);

        var edited = await _edits.EditAsync(_scope, play, new(PlayedAt: earlier), default);

        Assert.True(edited!.Matched);
        Assert.Equal(earlier, edited.PlayedAt);
        await using var db = await _factory.CreateDbContextAsync();
        var row = await db.ListeningEvents.SingleAsync();
        Assert.Equal(earlier.AddMinutes(-4).ToUnixTimeSeconds(), row.StartedAt!.Value.ToUnixTimeSeconds());
        Assert.NotNull(row.CanonicalRecordingId);
    }

    [Fact]
    public async Task AnEditThatNamesNothingOrPutsThePlayInTheFutureIsRefusedAndAnotherListenersPlayIsNotFound()
    {
        var play = await PlayAsync(_listener, "Get Lucky", "Daft Punk", _now.AddHours(-1));
        var others = await PlayAsync(_other, "Get Lucky", "Daft Punk", _now.AddHours(-1));
        await Assert.ThrowsAsync<ArgumentException>(() => _edits.EditAsync(_scope, play, new(), default));
        await Assert.ThrowsAsync<ArgumentException>(() => _edits.EditAsync(_scope, play, new(Title: " "), default));
        await Assert.ThrowsAsync<ArgumentException>(() => _edits.EditAsync(_scope, play, new(PlayedAt: _now.AddDays(1)), default));
        Assert.Null(await _edits.EditAsync(_scope, others, new(Title: "Instant Crush"), default));
    }

    [Fact]
    public async Task AnotherAppsPlayOfASongAllstarrHeardWithinTenMinutesIsTheSamePlay()
    {
        await PlayAsync(_listener, "Get Lucky (feat. Pharrell Williams)", "Daft Punk", _now.AddMinutes(-30));

        Assert.True(await _edits.HeardHereAsync(_scope, "Get Lucky", "Daft Punk, Pharrell Williams", null, null, _now.AddMinutes(-26), default));
        Assert.False(await _edits.HeardHereAsync(_scope, "Get Lucky", "Daft Punk", null, null, _now.AddMinutes(-10), default));
        Assert.False(await _edits.HeardHereAsync(_scope, "Instant Crush", "Daft Punk", null, null, _now.AddMinutes(-30), default));
        Assert.False(await _edits.HeardHereAsync(new(_other, "jellyfin", "main"), "Get Lucky", "Daft Punk", null, null, _now.AddMinutes(-30), default));
    }

    [Fact]
    public async Task PlaysListNewestFirstWithTheirIdsAndPageByTime()
    {
        var older = await PlayAsync(_listener, "Get Lucky", "Daft Punk", _now.AddHours(-2));
        var newer = await PlayAsync(_listener, "Instant Crush", "Daft Punk", _now.AddHours(-1));

        var first = await _edits.ListAsync(_scope, 1, null, default);
        var second = await _edits.ListAsync(_scope, 1, first.Next, default);

        Assert.Equal(newer, Assert.Single(first.Plays).Id);
        Assert.Equal(older, Assert.Single(second.Plays).Id);
        Assert.Null(second.Next);
    }

    private async Task<Guid> PlayAsync(Guid owner, string title, string artist, DateTimeOffset at, bool matched = false)
    {
        var id = Guid.CreateVersion7();
        await using var db = await _factory.CreateDbContextAsync();
        if (matched && !await db.CanonicalRecordings.AnyAsync())
            db.CanonicalRecordings.Add(new() { Id = Recording, CreatedByUserId = owner, Title = title, PublicId = "rec-example", CreatedAt = _now, UpdatedAt = _now });
        db.ListeningEvents.Add(new ListeningEventRecord
        {
            Id = id,
            OwnerUserId = owner,
            Protocol = "jellyfin",
            BackendInstanceId = "main",
            OccurrenceKey = id.ToString("N"),
            State = ListeningEventState.Completed,
            StartedAt = at.AddMinutes(-4),
            ListenedAt = at,
            UpdatedAt = at,
            SourceKind = "protocol",
            TrackReference = "library-item",
            Title = title,
            Artist = artist,
            Album = "Random Access Memories",
            Isrc = matched ? "USQX91300108" : null,
            CanonicalRecordingId = matched ? Recording : null,
            DurationMilliseconds = 240_000
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static readonly Guid Recording = Guid.CreateVersion7();

    private UserRecord User(Guid id, string principal) => new()
    {
        Id = id,
        BackendType = "jellyfin",
        BackendInstanceId = "main",
        BackendPrincipalId = principal,
        DisplayName = principal,
        Enabled = true,
        CreatedAt = _now,
        UpdatedAt = _now,
        LastSeenAt = _now
    };

    public async Task DisposeAsync()
    {
        if (_database != null) await _database.DisposeAsync();
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
