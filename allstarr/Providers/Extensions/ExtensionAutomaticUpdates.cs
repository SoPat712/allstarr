using System.Data.Common;
using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Providers.Extensions;

/// <summary>Something is being played, downloaded or searched through the extension, so it isn't replaced now.</summary>
internal sealed class ExtensionInUseException() : InvalidOperationException("The extension is in use.");

public sealed record ExtensionUpdateJobPayload(string ExtensionId);

/// <summary>
/// Once a day, looks in the catalogs of the extensions that update themselves and queues an update for each one that has
/// a newer version. Only the catalog an extension was installed from is read for it.
/// </summary>
public sealed class ExtensionUpdateCheck(ExtensionControlPlaneService controlPlane, ExtensionManager manager,
    DurableJobQueue jobs, IDbContextFactory<AllstarrDbContext> contextFactory, IPlatformClock clock,
    ILogger<ExtensionUpdateCheck> logger) : IUpkeepTask
{
    public string JobType => UpkeepSchedules.ExtensionUpdatesJobType;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        foreach (var catalog in (await controlPlane.SelfUpdatingAsync(null, cancellationToken)).GroupBy(item => item.Catalog.Id))
        {
            IReadOnlyList<StoreExtensionItem> offers;
            try { offers = await manager.ReadCatalogAsync(catalog.First().Catalog, cancellationToken); }
            catch (Exception error) when (ExtensionUpdateJobHandler.IsUnreachable(error, cancellationToken) || error is InvalidDataException or JsonException)
            {
                // The catalog's own row in Sources says so too; the next check asks again.
                logger.LogWarning("The extension catalog {Catalog} couldn't be read for updates ({ErrorType}); it's asked again tomorrow",
                    catalog.First().Catalog.Name, error.GetType().Name);
                continue;
            }
            foreach (var (package, _) in catalog)
                if (offers.FirstOrDefault(item => item.Id == package.ExtensionId) is { } offer &&
                    await controlPlane.MayTakeAsync(package, offer.Version, cancellationToken))
                    await QueueAsync(package, cancellationToken);
        }
    }

    private async Task QueueAsync(ExtensionPackageRecord package, CancellationToken cancellationToken)
    {
        var prefix = $"{package.ExtensionId}:";
        await using (var db = await contextFactory.CreateDbContextAsync(cancellationToken))
            if (await db.Jobs.AnyAsync(item => item.Type == ExtensionUpdateJobHandler.Type && item.IdempotencyKey.StartsWith(prefix) &&
                    (item.State == DurableJobState.Pending || item.State == DurableJobState.Running ||
                     item.State == DurableJobState.RetryScheduled), cancellationToken)) return;
        // The day is part of the key: a version that couldn't be downloaded yesterday is asked for again today.
        await jobs.EnqueueAsync(new DurableJobEnqueueRequest<ExtensionUpdateJobPayload>(ExtensionUpdateJobHandler.Type,
            $"{prefix}{package.Id:N}:{clock.UtcNow:yyyyMMdd}", new(package.ExtensionId), MaxAttempts: 4), cancellationToken);
    }
}

/// <summary>
/// Updates one extension that updates itself: waits until nothing uses it, takes the version its catalog offers, and turns
/// it on when it asks for nothing new. A version that doesn't work leaves the running one in place and is held.
/// </summary>
public sealed class ExtensionUpdateJobHandler(ExtensionControlPlaneService controlPlane, ExtensionManager manager,
    ExtensionRuntimeCoordinator runtime, IPlatformClock clock, ILogger<ExtensionUpdateJobHandler> logger,
    IEnumerable<IPlaybackActivitySource>? playing = null, IPlaybackDeliveryActivitySource? deliveries = null) : IDurableJobHandler
{
    public const string Type = "extension.update";
    internal static readonly TimeSpan BusyWait = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(10);

    public string JobType => Type;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        if (context.Claim.Payload.Deserialize<ExtensionUpdateJobPayload>() is not { ExtensionId.Length: > 0 } payload)
            return DurableJobCompletion.Failure("extension_update_invalid", "The saved extension update is invalid.");
        var operationId = context.Claim.JobId;
        // Turned off, updated by hand or no longer updating itself: there's nothing left to do.
        if ((await controlPlane.SelfUpdatingAsync(payload.ExtensionId, cancellationToken)).FirstOrDefault() is not { Package: { } running, Catalog: { } catalog })
            return DurableJobCompletion.Success();
        if (await controlPlane.UnfinishedUpdateAsync(running, cancellationToken) is { } unfinished)
        {
            await controlPlane.FailUpdateAsync(running.ExtensionId, unfinished, "didn't get installed: Allstarr stopped in the middle of it.", operationId);
            return DurableJobCompletion.Success();
        }
        if (IsBusy(running.ExtensionId)) return WaitUntilIdle(running);

        StoreExtensionItem? offer;
        try { offer = (await manager.ReadCatalogAsync(catalog, cancellationToken)).FirstOrDefault(item => item.Id == running.ExtensionId); }
        catch (Exception error) when (IsUnreachable(error, cancellationToken) || error is InvalidDataException or JsonException)
        {
            return DurableJobCompletion.Retry("extension_catalog_unreachable",
                $"The catalog of {running.DisplayName} couldn't be read. It stays on version {running.Version}.", RetryDelay);
        }
        if (offer == null || !await controlPlane.MayTakeAsync(running, offer.Version, cancellationToken)) return DurableJobCompletion.Success();

        ExtensionPackageRecord staged;
        try { staged = await manager.StageUpdateAsync(running, offer, cancellationToken); }
        catch (Exception error) when (IsUnreachable(error, cancellationToken))
        {
            return DurableJobCompletion.Retry("extension_download_failed",
                $"Version {offer.Version} of {running.DisplayName} couldn't be downloaded. It stays on version {running.Version}.", RetryDelay);
        }
        catch (Exception error) when (error is ExtensionSdkValidationException or InvalidDataException or ArgumentException or JsonException)
        {
            var failed = error is ExtensionSdkValidationException ? SafeOperationalText.Sanitize(error.Message, 200) : null;
            await controlPlane.FailUpdateAsync(running.ExtensionId, offer.Version, failed == null ? "didn't pass its checks." : $"didn't pass its checks: {failed.TrimEnd('.')}.", operationId);
            return DurableJobCompletion.Success();
        }
        return await InstallAsync(running, staged, operationId, cancellationToken);
    }

    private async Task<DurableJobCompletion> InstallAsync(ExtensionPackageRecord running, ExtensionPackageRecord staged,
        Guid operationId, CancellationToken cancellationToken)
    {
        try
        {
            var start = await controlPlane.StartUpdateAsync(running.Id, staged.Id, operationId, cancellationToken);
            if (start.Asks.Count > 0) return DurableJobCompletion.Success();
            await runtime.ActivateAsync(staged.Id, start.Update.Revision, start.Running, () => IsBusy(running.ExtensionId), cancellationToken);
        }
        catch (ExtensionInUseException)
        {
            await controlPlane.ForgetUpdateAsync(running, staged.Id);
            return WaitUntilIdle(running);
        }
        catch (Exception error)
        {
            // Somebody changed the extension meanwhile, the database or the disk was busy, or Allstarr is stopping. That says
            // nothing about a version that hadn't taken over yet, so it isn't held.
            if ((error is DbUpdateException or DbException or IOException || cancellationToken.IsCancellationRequested) &&
                await controlPlane.ForgetUpdateAsync(running, staged.Id))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return DurableJobCompletion.Retry("extension_update_interrupted",
                    $"The update of {running.DisplayName} was interrupted. It stays on version {running.Version}.", RetryDelay);
            }
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning(error, "Extension {ExtensionId} couldn't update itself from version {From} to {To}",
                running.ExtensionId, running.Version, staged.Version);
            await ComeBackAsync(staged, cancellationToken);
            await controlPlane.FailUpdateAsync(running.ExtensionId, staged.Version, "didn't start.", operationId);
            return DurableJobCompletion.Success();
        }
        await controlPlane.RecordUpdateAsync(staged, running.Version, operationId);
        return DurableJobCompletion.Success();
    }

    // A version that failed before it took over never replaced anything. One that failed after it goes back to the version
    // before it, which was kept for exactly this.
    private async Task ComeBackAsync(ExtensionPackageRecord failing, CancellationToken cancellationToken)
    {
        var current = (await controlPlane.ListPackagesAsync(failing.ExtensionId, cancellationToken)).FirstOrDefault(item => item.Id == failing.Id);
        if (current?.State != ExtensionPackageState.Active) return;
        try
        {
            var before = await controlPlane.StageComeBackAsync(current, cancellationToken);
            await runtime.ActivateAsync(before.Id, before.Revision, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(error, "The earlier version of extension {ExtensionId} couldn't be put back", failing.ExtensionId);
        }
    }

    private DurableJobCompletion WaitUntilIdle(ExtensionPackageRecord running) => DurableJobCompletion.WaitUntil("extension_in_use",
        $"{running.DisplayName} is in use. It updates once nothing plays or downloads through it.", clock.UtcNow + BusyWait);

    // What runs through the extension itself, and songs from it that an app is still playing after it got all of them.
    private bool IsBusy(string extensionId) => runtime.IsInUse(extensionId) ||
        deliveries != null && (playing ?? []).SelectMany(item => item.GetActivePlaybackStates(BusyWait))
            .Any(item => deliveries.StreamFor(item.UserId, item.DeviceId, item.ItemId)?.ProviderId == extensionId);

    // A server or a disk that isn't there right now says nothing about the version, so it isn't held against it.
    internal static bool IsUnreachable(Exception error, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && error is HttpRequestException or IOException or OperationCanceledException or TimeoutException;
}
