using allstarr.Core.Health;
using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace allstarr.Tests;

public sealed class ReleaseFormerHealthListenersMigrationTests
{
    [Fact]
    public async Task OnlyTheChecksCurrentListenerAndOneWithCleanupLeftStaySynthetic()
    {
        await using var database = await SqliteTestDatabase.CreateAsync(useTemplate: false);
        await using var db = new AllstarrDbContext(database.Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261207210000_LibraryQuarantine");
        var now = DateTimeOffset.UtcNow;
        UserRecord User(string principal, bool synthetic) => new()
        {
            Id = Guid.CreateVersion7(),
            BackendType = "subsonic",
            BackendInstanceId = "primary",
            BackendPrincipalId = principal,
            DisplayName = principal,
            Enabled = true,
            IsSynthetic = synthetic,
            CreatedAt = now,
            UpdatedAt = now,
            LastSeenAt = now
        };
        // A listener an older check marked and then stopped using, the check's listener now, one whose old run still has a
        // playlist to remove, and an ordinary listener.
        var former = User("former-listener", true);
        var current = User("current-listener", true);
        var pending = User("pending-cleanup", true);
        var ordinary = User("ordinary-listener", false);
        db.Users.AddRange(former, current, pending, ordinary);
        // The migration names the empty artifacts as the check writes them.
        var nothingLeft = "{\"itemId\":null,\"originalHeart\":null,\"playlistId\":null,\"playlistName\":null,\"playing\":false}";
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(new HealthSmokeArtifacts(), HealthSmokeService.Json), nothingLeft);
        HealthSmokeRunRecord Run(Guid owner, string artifacts) =>
            new() { Id = Guid.CreateVersion7(), OwnerUserId = owner, CreatedAt = now, CompletedJson = "{}", ArtifactsJson = artifacts };
        db.HealthSmokeRuns.AddRange(Run(former.Id, nothingLeft),
            Run(pending.Id, "{\"itemId\":null,\"originalHeart\":null,\"playlistId\":\"p1\",\"playlistName\":null,\"playing\":false}"));
        await db.SaveChangesAsync();
        // Written as SQL: the schedule table here has the columns of this point in the history, not today's model.
        var scheduleOwner = current.Id.ToString().ToUpperInvariant();
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            INSERT INTO job_schedules ("Id", "OwnerUserId", "JobType", "CronExpression", "TimeZoneId", "OverlapPolicy",
                "MisfirePolicy", "RetryPolicyJson", "PayloadTemplateJson", "Enabled", "CreatedAt", "UpdatedAt", "Revision")
            VALUES ({{Guid.CreateVersion7().ToString().ToUpperInvariant()}}, {{scheduleOwner}}, {{HealthSmokeService.JobType}}, '* * * * *',
                'UTC', 'Skip', 'RunOnce', '{}', '{}', 1, 0, 0, 0)
            """);

        await migrator.MigrateAsync("20261208010000_ReleaseFormerHealthListeners");

        db.ChangeTracker.Clear();
        var synthetic = await db.Users.AsNoTracking().Where(user => user.IsSynthetic).Select(user => user.BackendPrincipalId).OrderBy(id => id).ToArrayAsync();
        Assert.Equal(["current-listener", "pending-cleanup"], synthetic);
    }
}
