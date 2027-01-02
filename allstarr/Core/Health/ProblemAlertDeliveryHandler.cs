using System.Net;
using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Notifications;
using allstarr.Core.Operations;
using allstarr.Core.Secrets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Health;

public sealed class ProblemAlertDeliveryHandler(IDbContextFactory<AllstarrDbContext> factory,
    EncryptedSecretStore secrets, IHttpClientFactory clients, ProblemAlertService alerts, IPlatformClock clock,
    ListenerNotificationService? listener = null) : IDurableJobHandler
{
    public string JobType => ProblemAlertService.DeliveryJobType;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken token)
    {
        using var configuration = await alerts.LockDeliveryAsync(token);
        var payload = context.Claim.Payload.Deserialize<ProblemAlertDeliveryPayload>();
        await using var db = await factory.CreateDbContextAsync(token);
        var row = payload == null ? null : await db.NotificationDeliveries.SingleOrDefaultAsync(item =>
            item.Id == payload.DeliveryId && item.JobId == context.Claim.JobId, token);
        if (row == null) return DurableJobCompletion.Failure("alert_unavailable", "The notification is unavailable.");
        if (row.Status is "delivered" or "cancelled") return DurableJobCompletion.Success();
        if (row.Status == "failed") return DurableJobCompletion.Failure("alert_delivery_failed", row.SafeError);
        var channel = await db.NotificationChannels.SingleOrDefaultAsync(item => item.Id == row.ChannelId &&
            item.OwnerUserId == context.Claim.OwnerUserId, token);
        var goodNews = row.Event == ListenerNotificationService.ListenerEvent || row.Event == "test" && NotificationEvents.IsGoodNews(row.Kind);
        if (channel == null) return await CancelAsync(db, row, token);
        if (!await AuthorizedAsync(db, row, channel, goodNews, token))
        {
            if (channel.Enabled && channel.Revision == row.ChannelRevision &&
                !await db.SecretReferences.AnyAsync(item => item.Id == channel.DestinationReferenceId && item.RevokedAt == null, token))
                return await FailAsync(db, row, "alert_destination_unavailable", "The notification destination is unavailable.", token);
            return await CancelAsync(db, row, token);
        }
        var text = goodNews ? listener == null ? null : await listener.RenderAsync(db, row, token) : await ProblemTextAsync(db, row, token);
        if (text == null) return await CancelAsync(db, row, token);
        row.Attempt = context.Claim.AttemptNumber;
        row.Status = "sending";
        await db.SaveChangesAsync(token);
        return await SendAsync(db, row, channel, text, token);
    }

    // Whether the channel may still get this: its owner and destination are still allowed, and the problem it tells of is as it was.
    private async Task<bool> AuthorizedAsync(AllstarrDbContext db, NotificationDeliveryRecord row, NotificationChannelRecord channel, bool goodNews,
        CancellationToken token)
    {
        // Batched news outlives edits to its channel (events, a fixed address); problems are tied to the
        // channel as it was when they opened.
        var authorized = (goodNews || channel.Revision == row.ChannelRevision) && await alerts.ChannelAuthorizedAsync(db, channel, token);
        if (authorized && row.Event == ListenerNotificationService.ListenerEvent)
            authorized = ProblemAlertService.ReadEvents(channel).GetValueOrDefault(row.Kind, true);
        if (authorized && channel.HealthScheduleId is { } scheduleId)
        {
            var schedule = await db.JobSchedules.AsNoTracking().SingleOrDefaultAsync(item => item.Id == scheduleId &&
                item.JobType == HealthSmokeService.JobType, token);
            var current = schedule == null ? null : HealthSmokeService.Parse<HealthSmokeSchedule>(schedule.PayloadTemplateJson);
            authorized = current?.WebhookReferenceId == channel.DestinationReferenceId;
        }
        if (authorized && row.IncidentId is { } incidentId)
        {
            var incident = await db.ProblemIncidents.AsNoTracking().SingleOrDefaultAsync(item => item.Id == incidentId, token);
            authorized = incident != null && incident.Transition == row.Transition && (incident.OwnerUserId == null ? channel.Household :
                !channel.Household && incident.OwnerUserId == channel.OwnerUserId);
            if (authorized && incident!.Kind is "provider-login" or "source-failure" && Guid.TryParse(incident.Resource.Split('/')[0], out var accountId))
                authorized = await db.ProviderAccounts.AnyAsync(item => item.Id == accountId && item.Enabled &&
                    item.OwnerUserId == incident!.OwnerUserId, token);
        }
        if (authorized)
            authorized = await db.SecretReferences.AnyAsync(item => item.Id == channel.DestinationReferenceId && item.RevokedAt == null &&
                (channel.HealthScheduleId == null ? item.UserId == channel.OwnerUserId && item.Purpose == ProblemAlertService.DestinationPurpose :
                    item.UserId == null && item.Purpose == HealthSmokeService.WebhookPurpose), token);
        return authorized;
    }

    private async Task<DurableJobCompletion> SendAsync(AllstarrDbContext db, NotificationDeliveryRecord row, NotificationChannelRecord channel,
        NotificationText text, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var delay = TimeSpan.FromSeconds(Math.Min(3600, 30 * Math.Pow(2, Math.Clamp(row.Attempt - 1, 0, 7))));
        try
        {
            using var lease = await secrets.OpenAsync(channel.DestinationReferenceId,
                channel.HealthScheduleId == null ? new(channel.OwnerUserId, ProblemAlertService.DestinationPurpose) :
                    new(null, HealthSmokeService.WebhookPurpose, AllowShared: true), deadline.Token);
            var endpoint = channel.HealthScheduleId.HasValue ? new NotificationEndpoint("webhook", ProblemAlertService.ValidateDestination(lease.ReadUtf8()))
                : NotificationDestination.Parse(channel.Kind, lease.ReadUtf8());
            if (!await ProblemAlertService.DestinationPermittedAsync(db, channel.OwnerUserId, endpoint.Uri, token))
                return await CancelAsync(db, row, token);
            using var client = clients.CreateClient("problem-alerts");
            using var request = NotificationDestination.Build(endpoint, text, row.Id);
            if (channel.HealthScheduleId.HasValue)
            {
                var detail = JsonSerializer.Deserialize<ProblemAlertDetail>(row.DetailJson, ProblemAlertService.Json);
                request.Content?.Dispose();
                request.Content = JsonContent.Create(new
                {
                    eventType = row.Event == "resolved" ? "allstarr.health.recovered" : "allstarr.health.failed",
                    protocol = detail?.Protocol,
                    changes = (detail?.HealthSteps ?? []).Select(step => new { step, state = row.Event == "resolved" ? "recovered" : "failed" }),
                    occurredAt = row.CreatedAt,
                    incidentId = row.IncidentId,
                    deliveryId = row.Id
                });
            }
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.IsSuccessStatusCode)
            {
                row.Status = "delivered";
                row.SafeError = null;
                row.NextAttemptAt = null;
                if (row.HealthRunId is { } runId)
                    await db.HealthSmokeRuns.Where(item => item.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(item => item.AlertStatus, "delivered"), token);
                await db.SaveChangesAsync(token);
                return DurableJobCompletion.Success();
            }
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                if (RetryAfterHeader.Read(response, clock.UtcNow) is { } retry && retry > delay) delay = TimeSpan.FromSeconds(Math.Clamp(retry.TotalSeconds, 30, 3600));
            }
            if ((int)response.StatusCode < 500 && response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout))
                return await FailAsync(db, row, "alert_rejected", "The destination rejected the notification.", token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is ArgumentException or UnauthorizedAccessException or KeyNotFoundException or System.Security.Cryptography.CryptographicException)
        {
            return await FailAsync(db, row, "alert_destination_unavailable", "The notification destination is unavailable.", token);
        }
        catch (Exception) { }
        row.Status = row.Attempt >= 5 ? "failed" : "retrying";
        row.SafeError = "The notification could not be delivered.";
        row.NextAttemptAt = row.Attempt >= 5 ? null : clock.UtcNow.Add(delay);
        if (row.HealthRunId is { } healthRunId)
            await db.HealthSmokeRuns.Where(item => item.Id == healthRunId).ExecuteUpdateAsync(setters => setters.SetProperty(item => item.AlertStatus, "failed"), token);
        await db.SaveChangesAsync(token);
        return DurableJobCompletion.Retry("alert_delivery_failed", row.SafeError, delay);
    }

    private static async Task<DurableJobCompletion> CancelAsync(AllstarrDbContext db, NotificationDeliveryRecord row, CancellationToken token)
    {
        row.Status = "cancelled";
        row.NextAttemptAt = null;
        await db.SaveChangesAsync(token);
        return DurableJobCompletion.Success();
    }

    private static async Task<DurableJobCompletion> FailAsync(AllstarrDbContext db, NotificationDeliveryRecord row, string code, string error,
        CancellationToken token)
    {
        row.Status = "failed";
        row.SafeError = error;
        row.NextAttemptAt = null;
        await db.SaveChangesAsync(token);
        return DurableJobCompletion.Failure(code, error);
    }

    private async Task<NotificationText> ProblemTextAsync(AllstarrDbContext db, NotificationDeliveryRecord row, CancellationToken token)
    {
        var resource = await db.ProblemIncidents.Where(item => item.Id == row.IncidentId).Select(item => item.Resource).SingleOrDefaultAsync(token);
        var source = resource == null ? null : (await alerts.SourceNamesAsync(db, [resource], token)).GetValueOrDefault(resource);
        var message = new ProblemAlertMessage(1, row.Id, row.IncidentId, row.Event, row.Kind, row.Severity,
            ProblemAlertService.Message(row.Kind, row.Event, source), ProblemAlertService.Action(row.Kind), row.CreatedAt,
            JsonSerializer.Deserialize<ProblemAlertDetail>(row.DetailJson, ProblemAlertService.Json));
        var details = message.Detail?.FreeBytes is { } free ? $" {free / 1073741824d:0.0} GB left on {string.Join(", ", message.Detail.Roots ?? [])}." :
            message.Detail?.HealthSteps is { Length: > 0 } steps ? $" Failed checks: {string.Join(", ", steps)}." : "";
        return new("Allstarr problem alert", $"{message.Message}{details}{(row.Event == "resolved" ? "" : $"\n{message.Action}")}", null, message);
    }
}
