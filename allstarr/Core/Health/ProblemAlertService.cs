using System.Data;
using System.Text;
using System.Text.Json;
using allstarr.Core.Configuration;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Notifications;
using allstarr.Core.Operations;
using allstarr.Core.Secrets;
using allstarr.Core.Storage;
using allstarr.Providers.Contracts;
using allstarr.Services.Admin;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Health;

// Token and ChatId are only for Telegram (bot token, chat id) and Gotify (application token). Events left out keep
// what the channel has.
public sealed record NotificationChannelRequest(string DisplayName, string Kind, bool Enabled, bool Household,
    string? Destination = null, long ExpectedRevision = 0, Dictionary<string, bool>? Events = null,
    string? Token = null, string? ChatId = null);
public sealed record NotificationChannelView(Guid Id, string DisplayName, string Kind, bool Enabled, bool Household,
    bool HasDestination, long Revision, IReadOnlyDictionary<string, bool> Events);
/// <summary>A listener's channel with its latest delivery, for the client API.</summary>
public sealed record NotificationChannelSummary(NotificationChannelView Channel, string? LastEvent, string? LastStatus,
    DateTimeOffset? LastAt, string? LastError);
public sealed record ProblemAlertThresholds(long WarningBytes = 5368709120, double WarningPercent = 5,
    long CriticalBytes = 1073741824, double CriticalPercent = 1, long HysteresisBytes = 1073741824,
    double HysteresisPercent = 1, int CooldownMinutes = 30);
public sealed record ProblemAlertEvidence(string Kind, string Resource, Guid? OwnerUserId, bool Active,
    string Severity, DateTimeOffset ObservedAt, int OpenAfter = 1, int RecoverAfter = 1, ProblemAlertDetail? Detail = null);
public sealed record ProblemAlertDetail(string[]? Roots = null, long? FreeBytes = null, long? TotalBytes = null,
    string[]? HealthSteps = null, string? Protocol = null);
public sealed record ProblemAlertDeliveryPayload(Guid DeliveryId);
public sealed record ProblemAlertMessage(int Version, Guid DeliveryId, Guid? IncidentId, string Event,
    string Kind, string Severity, string Message, string Action, DateTimeOffset OccurredAt, ProblemAlertDetail? Detail = null);

public sealed class ProblemAlertService(IDbContextFactory<AllstarrDbContext> factory, EncryptedSecretStore secrets,
    DurableJobQueue jobs, IPlatformClock clock, BackendSelectionAuthority backend, IdentityOptions identity,
    IProviderRegistry? registry = null)
{
    public const string DeliveryJobType = "problem-alert.delivery";
    public const string DestinationPurpose = "problem-alert-destination";
    private readonly SemaphoreSlim _gate = new(1, 1);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string Deployment => $"{backend.EffectiveValue.ToLowerInvariant()}:{identity.BackendInstanceId}";

    internal async Task<UserRecord> RequireSessionAsync(AllstarrDbContext db, AdminAuthSession session, CancellationToken token)
    {
        if (!session.BackendType.Equals(backend.EffectiveValue, StringComparison.OrdinalIgnoreCase) ||
            session.BackendInstanceId != identity.BackendInstanceId || session.AllstarrUserId == null)
            throw new UnauthorizedAccessException();
        return await db.Users.SingleOrDefaultAsync(user => user.Id == session.AllstarrUserId && user.Enabled &&
            user.BackendType == backend.EffectiveValue.ToLower() && user.BackendInstanceId == identity.BackendInstanceId &&
            user.IsAdmin == session.IsAdministrator, token) ?? throw new UnauthorizedAccessException();
    }

    // A listener signed in through the client API manages only their own channels.
    internal async Task<UserRecord> RequireListenerAsync(AllstarrDbContext db, Guid userId, CancellationToken token) =>
        await db.Users.SingleOrDefaultAsync(user => user.Id == userId && user.Enabled && !user.IsSynthetic &&
            user.BackendType == backend.EffectiveValue.ToLower() && user.BackendInstanceId == identity.BackendInstanceId, token)
            ?? throw new UnauthorizedAccessException();

    internal async Task<bool> ChannelAuthorizedAsync(AllstarrDbContext db, NotificationChannelRecord channel, CancellationToken token)
    {
        if (!channel.Enabled) return false;
        return await db.Users.AnyAsync(user => user.Id == channel.OwnerUserId && user.Enabled &&
            (!channel.Household || user.IsAdmin) && user.BackendType == backend.EffectiveValue.ToLower() &&
            user.BackendInstanceId == identity.BackendInstanceId, token);
    }

    public async Task<object> ReadAsync(AdminAuthSession session, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        return await ReadWithinAsync(db, await RequireSessionAsync(db, session, token), token);
    }

    private async Task<object> ReadWithinAsync(AllstarrDbContext db, UserRecord user, CancellationToken token)
    {
        var channels = await db.NotificationChannels.AsNoTracking().Where(item => item.OwnerUserId == user.Id && item.HealthScheduleId == null)
            .OrderBy(item => item.DisplayName).ToArrayAsync(token);
        var ids = channels.Select(item => item.Id).ToArray();
        var rows = await db.NotificationDeliveries.AsNoTracking().Where(item => ids.Contains(item.ChannelId))
            .OrderByDescending(item => item.CreatedAt).Take(100).ToArrayAsync(token);
        var jobIds = rows.Select(item => item.JobId).ToArray();
        var states = await db.Jobs.AsNoTracking().Where(item => jobIds.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, item => item.State, token);
        var deliveryIds = rows.Select(item => item.Id).ToArray();
        var batched = await db.ListenerNotifications.AsNoTracking().Where(item => deliveryIds.Contains(item.DeliveryId))
            .GroupBy(item => item.DeliveryId).Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Key, item => item.Count, token);
        var deliveries = rows.Select(item =>
        {
            var status = states.GetValueOrDefault(item.JobId) switch
            {
                DurableJobState.Failed => "failed",
                DurableJobState.Cancelled => "cancelled",
                _ => item.Status
            };
            return new
            {
                item.Id,
                item.IncidentId,
                item.ChannelId,
                item.Event,
                item.Kind,
                item.Severity,
                status,
                item.Attempt,
                nextAttemptAt = status is "failed" or "cancelled" ? null : item.NextAttemptAt,
                safeError = status == "failed" ? item.SafeError ?? "The notification work could not complete." : item.SafeError,
                item.CreatedAt,
                items = batched.GetValueOrDefault(item.Id),
                canResend = status == "failed"
            };
        }).ToArray();
        var config = user.IsAdmin ? await db.ProblemAlertConfigurations.AsNoTracking().SingleOrDefaultAsync(token) : null;
        return new
        {
            channels = channels.Select(View),
            deliveries,
            thresholds = user.IsAdmin ? ParseThresholds(config) : null,
            permittedDestinations = user.IsAdmin ? ParseAuthorities(config) : null,
            revision = config?.Revision ?? 0
        };
    }

    public Task<NotificationChannelView> SaveChannelAsync(AdminAuthSession session, Guid? id,
        NotificationChannelRequest request, CancellationToken token) =>
        SaveChannelCoreAsync(db => RequireSessionAsync(db, session, token), id, request, token);

    // From an app a listener reaches only their personal channels, even when they are also an administrator.
    public Task<NotificationChannelView> SaveListenerChannelAsync(Guid listener, Guid? id,
        NotificationChannelRequest request, CancellationToken token) =>
        SaveChannelCoreAsync(db => RequireListenerAsync(db, listener, token), id, request with { Household = false }, token, personalOnly: true);

    public async Task<IReadOnlyList<NotificationChannelSummary>> ListListenerChannelsAsync(Guid listener, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await RequireListenerAsync(db, listener, token);
        var channels = await db.NotificationChannels.AsNoTracking().Where(item => item.OwnerUserId == user.Id && !item.Household &&
            item.HealthScheduleId == null).OrderBy(item => item.DisplayName).ThenBy(item => item.Id).ToArrayAsync(token);
        var result = new List<NotificationChannelSummary>(channels.Length);
        foreach (var channel in channels)
        {
            var last = await db.NotificationDeliveries.AsNoTracking().Where(item => item.ChannelId == channel.Id)
                .OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(token);
            var state = last == null ? null : await db.Jobs.AsNoTracking().Where(item => item.Id == last.JobId)
                .Select(item => (DurableJobState?)item.State).SingleOrDefaultAsync(token);
            var status = state switch { DurableJobState.Failed => "failed", DurableJobState.Cancelled => "cancelled", _ => last?.Status };
            result.Add(new(View(channel), last?.Kind, status, last?.CreatedAt,
                status == "failed" ? last?.SafeError ?? "The notification work could not complete." : null));
        }
        return result;
    }

    private async Task<NotificationChannelView> SaveChannelCoreAsync(Func<AllstarrDbContext, Task<UserRecord>> resolve, Guid? id,
        NotificationChannelRequest request, CancellationToken token, bool personalOnly = false)
    {
        if (string.IsNullOrWhiteSpace(request.DisplayName) || request.DisplayName.Length > 80 || request.DisplayName.Any(char.IsControl) ||
            !NotificationDestination.Kinds.Contains(request.Kind)) throw new ArgumentException("Enter a channel name and supported channel kind.");
        var replacing = request.Destination != null || request.Token != null || request.ChatId != null;
        var destination = replacing ? NotificationDestination.Compose(request.Kind, request.Destination, request.Token, request.ChatId) : null;
        if (request.Events != null && (request.Events.Count > 64 || request.Events.Keys.Any(kind => NotificationEvents.Find(kind) == null)))
            throw new ArgumentException("Choose only listed notification events.");
        await _gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await resolve(db);
            if (request.Household && !user.IsAdmin) throw new UnauthorizedAccessException();
            if (destination != null && !await DestinationPermittedAsync(db, user.Id, NotificationDestination.Parse(request.Kind, destination).Uri, token))
                throw new ArgumentException("An administrator must permit this destination before it can be used.");
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
            var channel = id == null ? null : await db.NotificationChannels.SingleOrDefaultAsync(item => item.Id == id &&
                item.OwnerUserId == user.Id && item.HealthScheduleId == null && (!personalOnly || !item.Household), token) ?? throw new UnauthorizedAccessException();
            if ((channel?.Revision ?? 0) != request.ExpectedRevision) throw new InvalidOperationException("Channel settings changed. Reload before saving.");
            if (channel == null && destination == null) throw new ArgumentException("Enter a destination.");
            // A Telegram or Gotify destination holds more than an address, so it can't carry over to another kind.
            if (channel != null && destination == null && channel.Kind != request.Kind &&
                (NotificationDestination.HasCredentials(channel.Kind) || NotificationDestination.HasCredentials(request.Kind)))
                throw new ArgumentException("Enter the destination again when changing the channel kind.");
            if (channel == null && await db.NotificationChannels.CountAsync(item => item.OwnerUserId == user.Id, token) >= 12)
                throw new ArgumentException("The channel limit has been reached.");
            var reference = channel?.DestinationReferenceId ?? Guid.Empty;
            if (destination != null)
            {
                var stored = await secrets.StoreWithinTransactionAsync(db, user.Id, DestinationPurpose,
                    Encoding.UTF8.GetBytes(destination), cancellationToken: token);
                if (reference != Guid.Empty)
                    (await db.SecretReferences.SingleAsync(item => item.Id == reference, token)).RevokedAt = clock.UtcNow;
                reference = stored.Id;
            }
            if (channel == null)
            {
                channel = new() { Id = Guid.CreateVersion7(), OwnerUserId = user.Id };
                db.NotificationChannels.Add(channel);
            }
            channel.DisplayName = request.DisplayName.Trim();
            channel.Kind = request.Kind;
            channel.Enabled = request.Enabled;
            channel.Household = request.Household;
            channel.DestinationReferenceId = reference;
            if (request.Events != null)
            {
                var events = ReadEvents(channel);
                foreach (var (kind, enabled) in request.Events) events[kind] = enabled;
                channel.EventsJson = JsonSerializer.Serialize(events, Json);
            }
            channel.Revision++;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return View(channel);
        }
        finally { _gate.Release(); }
    }

    internal static Uri ValidateDestination(string value)
    {
        if (value.Length > 2048 || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Fragment.Length != 0 || !OutboundRequestGuard.TryCreateConfiguredServiceUri(uri.GetLeftPart(UriPartial.Path), out _, out _))
            throw new ArgumentException("Enter an HTTP or HTTPS destination without a fragment or embedded username.");
        return uri;
    }

    internal static async Task<bool> DestinationPermittedAsync(AllstarrDbContext db, Guid owner, Uri uri, CancellationToken token)
    {
        if (await db.Users.AnyAsync(user => user.Id == owner && user.Enabled && user.IsAdmin, token)) return true;
        var row = await db.ProblemAlertConfigurations.AsNoTracking().SingleOrDefaultAsync(token);
        return ParseAuthorities(row).Contains(uri.Authority, StringComparer.OrdinalIgnoreCase);
    }

    private static string[] ParseAuthorities(ProblemAlertConfigurationRecord? row) => row == null ? [] :
        JsonSerializer.Deserialize<string[]>(row.AllowedAuthoritiesJson, Json) ?? [];

    public async Task SaveNetworkAsync(AdminAuthSession session, string[] authorities, long expectedRevision, CancellationToken token)
    {
        if (authorities.Length > 32 || authorities.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 255 ||
            value.Any(character => character is '/' or '?' or '#' or '@' || char.IsWhiteSpace(character)) ||
            !Uri.TryCreate("https://" + value, UriKind.Absolute, out _)))
            throw new ArgumentException("Enter up to 32 permitted host names with optional ports.");
        await SaveConfigurationAsync(session, expectedRevision, row => row.AllowedAuthoritiesJson =
            JsonSerializer.Serialize(authorities.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), Json), token);
    }

    public async Task SaveThresholdsAsync(AdminAuthSession session, ProblemAlertThresholds thresholds, long expectedRevision, CancellationToken token)
    {
        if (thresholds.CriticalBytes < 0 || thresholds.WarningBytes < thresholds.CriticalBytes || thresholds.WarningBytes > 1L << 50 ||
            !double.IsFinite(thresholds.WarningPercent) || !double.IsFinite(thresholds.CriticalPercent) ||
            thresholds.CriticalPercent < 0 || thresholds.WarningPercent < thresholds.CriticalPercent || thresholds.WarningPercent > 99 ||
            thresholds.HysteresisBytes < 0 || thresholds.HysteresisBytes > 1L << 50 || !double.IsFinite(thresholds.HysteresisPercent) ||
            thresholds.HysteresisPercent is < 0 or > 50 || thresholds.CooldownMinutes is < 1 or > 1440)
            throw new ArgumentException("Enter valid disk thresholds, hysteresis and cooldown.");
        await SaveConfigurationAsync(session, expectedRevision, row => row.ThresholdsJson = JsonSerializer.Serialize(thresholds, Json), token);
    }

    private async Task SaveConfigurationAsync(AdminAuthSession session, long expectedRevision,
        Action<ProblemAlertConfigurationRecord> change, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            if (!(await RequireSessionAsync(db, session, token)).IsAdmin) throw new UnauthorizedAccessException();
            var row = await db.ProblemAlertConfigurations.SingleOrDefaultAsync(token);
            if ((row?.Revision ?? 0) != expectedRevision) throw new InvalidOperationException("Alert settings changed. Reload before saving.");
            if (row == null) { row = new() { Id = 1 }; db.ProblemAlertConfigurations.Add(row); }
            change(row);
            row.Revision++;
            await db.SaveChangesAsync(token);
        }
        finally { _gate.Release(); }
    }

    internal static ProblemAlertThresholds ParseThresholds(ProblemAlertConfigurationRecord? row) =>
        row == null ? new() : JsonSerializer.Deserialize<ProblemAlertThresholds>(row.ThresholdsJson, Json) ?? new();

    public async Task<IReadOnlyList<object>> ReadIncidentsAsync(AdminAuthSession session, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await RequireSessionAsync(db, session, token);
        var scope = Deployment + ":";
        var rows = await db.ProblemIncidents.AsNoTracking().Where(item => item.ScopeKey.StartsWith(scope) && item.Transition > 0 &&
            (item.OwnerUserId == user.Id || item.OwnerUserId == null && user.IsAdmin))
            .OrderByDescending(item => item.LastObservedAt).Take(100).ToArrayAsync(token);
        var names = await SourceNamesAsync(db, rows.Select(item => item.Resource).ToArray(), token);
        return rows.Select(item => (object)new
        {
            item.Id,
            item.Kind,
            item.Severity,
            item.State,
            item.OpenedAt,
            item.ResolvedAt,
            item.LastObservedAt,
            item.Revision,
            resource = names.GetValueOrDefault(item.Resource),
            detail = JsonSerializer.Deserialize<ProblemAlertDetail>(item.DetailJson, Json),
            message = Message(item.Kind, item.State),
            action = Action(item.Kind)
        }).ToArray();
    }

    /// <summary>
    /// Tells the evidence that can change an incident from what is known already. The monitor sees the same samples in
    /// every round, and each one it reports takes the database's write lock.
    /// </summary>
    internal async Task<Func<ProblemAlertEvidence, bool>> NewEvidenceAsync(AllstarrDbContext db, CancellationToken token)
    {
        var known = await db.ProblemIncidents.AsNoTracking().Select(item => new { item.ScopeKey, item.Resource, item.Kind, item.LastObservedAt })
            .ToDictionaryAsync(item => (item.ScopeKey, item.Resource, item.Kind), item => item.LastObservedAt, token);
        var reported = new HashSet<(string, string, string)>();
        return evidence =>
        {
            var key = (Scope(evidence.OwnerUserId), evidence.Resource, evidence.Kind);
            if (!reported.Contains(key) && (known.TryGetValue(key, out var last) ? last >= evidence.ObservedAt : !evidence.Active)) return false;
            // What was reported in this round changed the incident, so the next sample is judged by the incident itself.
            reported.Add(key);
            return true;
        };
    }

    private string Scope(Guid? owner) => Deployment + ":" + (owner?.ToString("N") ?? "household");

    public async Task ObserveAsync(ProblemAlertEvidence evidence, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
            await ObserveWithinAsync(db, evidence, token);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Closes the open source alerts of these resources without a message: they didn't recover, they are gone.</summary>
    internal async Task RetireAsync(IReadOnlyCollection<string> resources, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var scope = Deployment + ":";
            var rows = await db.ProblemIncidents.Where(item => item.ScopeKey.StartsWith(scope) && item.State == "open" &&
                (item.Kind == "provider-login" || item.Kind == "source-failure") && resources.Contains(item.Resource)).ToArrayAsync(token);
            foreach (var row in rows)
            {
                row.State = "resolved";
                row.ResolvedAt = clock.UtcNow;
                row.Failures = 0;
                row.WindowStartedAt = null;
                row.Transition++;
                row.Revision++;
            }
            await db.SaveChangesAsync(token);
        }
        finally { _gate.Release(); }
    }

    internal async Task ObserveWithinAsync(AllstarrDbContext db, ProblemAlertEvidence evidence, CancellationToken token, Guid? healthRunId = null, Guid? healthScheduleId = null)
    {
        if (evidence.Kind is not ("provider-login" or "source-failure" or "disk-space" or "health-check") ||
            evidence.Resource.Length is < 1 or > 300 || evidence.Severity is not ("warning" or "critical"))
            throw new ArgumentException("Invalid problem observation.");
        var scope = Scope(evidence.OwnerUserId);
        var row = await db.ProblemIncidents.SingleOrDefaultAsync(item => item.ScopeKey == scope &&
            item.Resource == evidence.Resource && item.Kind == evidence.Kind, token);
        if (row == null)
        {
            if (!evidence.Active) return;
            row = new()
            {
                Id = Guid.CreateVersion7(),
                ScopeKey = scope,
                OwnerUserId = evidence.OwnerUserId,
                Resource = evidence.Resource,
                Kind = evidence.Kind
            };
            db.ProblemIncidents.Add(row);
        }
        if (row.LastObservedAt >= evidence.ObservedAt) return;
        row.LastObservedAt = evidence.ObservedAt;
        row.DetailJson = JsonSerializer.Serialize(evidence.Detail, Json);
        row.Revision++;
        string? change = null;
        var lifecycleChanged = false;
        if (evidence.Active)
        {
            row.Successes = 0;
            if (row.WindowStartedAt?.AddMinutes(10) < evidence.ObservedAt) row.Failures = 0;
            if (row.Failures == 0) row.WindowStartedAt = evidence.ObservedAt;
            row.Failures = Math.Min(100, row.Failures + 1);
            if (row.State == "open")
            {
                if (row.Severity != "critical" && evidence.Severity == "critical") change = "escalated";
                else if (row.OpenedAt > row.LastNotifiedAt)
                {
                    var thresholds = ParseThresholds(await db.ProblemAlertConfigurations.AsNoTracking().SingleOrDefaultAsync(token));
                    if (row.LastNotifiedAt!.Value.AddMinutes(thresholds.CooldownMinutes) <= clock.UtcNow) change = "opened";
                }
            }
            else if (row.Failures >= evidence.OpenAfter)
            {
                var thresholds = ParseThresholds(await db.ProblemAlertConfigurations.AsNoTracking().SingleOrDefaultAsync(token));
                var notify = row.LastNotifiedAt == null || row.LastNotifiedAt.Value.AddMinutes(thresholds.CooldownMinutes) <= clock.UtcNow ||
                    evidence.Severity == "critical" && row.Severity != "critical";
                row.State = "open";
                row.OpenedAt = clock.UtcNow;
                row.ResolvedAt = null;
                row.Severity = evidence.Severity;
                lifecycleChanged = true;
                if (notify) change = "opened";
            }
            row.Severity = evidence.Severity == "critical" || row.State != "open" ? evidence.Severity : row.Severity;
        }
        else
        {
            row.Failures = 0;
            row.WindowStartedAt = null;
            row.Successes = Math.Min(100, row.Successes + 1);
            if (row.State == "open" && row.Successes >= evidence.RecoverAfter)
            {
                var notifiedOpening = row.OpenedAt <= row.LastNotifiedAt;
                row.State = "resolved";
                row.ResolvedAt = clock.UtcNow;
                lifecycleChanged = true;
                if (notifiedOpening) change = "resolved";
            }
        }
        if (change == null)
        {
            if (lifecycleChanged) row.Transition++;
            return;
        }
        row.Transition++;
        row.LastNotifiedAt = clock.UtcNow;
        var channels = await db.NotificationChannels.Where(item => item.Enabled &&
            (item.HealthScheduleId == null || evidence.Kind == "health-check" && item.HealthScheduleId == healthScheduleId) &&
            (evidence.OwnerUserId == null ? item.Household : !item.Household && item.OwnerUserId == evidence.OwnerUserId)).ToArrayAsync(token);
        var destinations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var channel in channels.OrderByDescending(item => item.HealthScheduleId.HasValue))
        {
            if (channel.HealthScheduleId == null && !NotificationEvents.Wants(ReadEvents(channel), channel.Household, evidence.Kind)) continue;
            if (!await ChannelAuthorizedAsync(db, channel, token)) continue;
            var destinationKey = channel.Id.ToString("N");
            try
            {
                using var destination = await secrets.OpenAsync(channel.DestinationReferenceId,
                    channel.HealthScheduleId == null ? new(channel.OwnerUserId, DestinationPurpose) :
                        new(null, HealthSmokeService.WebhookPurpose, AllowShared: true), token);
                destinationKey = NotificationDestination.Parse(channel.Kind, destination.ReadUtf8()).Key;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { }
            if (destinations.Add(destinationKey)) await EnqueueWithinAsync(db, channel, row, change, token, healthRunId);
        }
    }

    internal async Task<NotificationDeliveryRecord> EnqueueWithinAsync(AllstarrDbContext db, NotificationChannelRecord channel,
        ProblemIncidentRecord? incident, string change, CancellationToken token, Guid? healthRunId = null, string? kind = null,
        DateTimeOffset? availableAt = null)
    {
        var delivery = new NotificationDeliveryRecord
        {
            Id = Guid.CreateVersion7(),
            IncidentId = incident?.Id,
            ChannelId = channel.Id,
            ChannelRevision = channel.Revision,
            Transition = incident?.Transition ?? 0,
            Event = change,
            Kind = incident?.Kind ?? kind ?? "test",
            Severity = incident?.Severity ?? "warning",
            CreatedAt = clock.UtcNow,
            HealthRunId = healthRunId,
            DetailJson = incident?.DetailJson ?? "null",
            NextAttemptAt = availableAt
        };
        var queued = await jobs.EnqueueInExistingTransactionAsync(db,
            new DurableJobEnqueueRequest<ProblemAlertDeliveryPayload>(DeliveryJobType, $"problem-alert:{delivery.Id:N}",
                new(delivery.Id), channel.OwnerUserId, MaxAttempts: 5, AvailableAt: availableAt), token);
        delivery.JobId = queued.JobId;
        db.NotificationDeliveries.Add(delivery);
        return delivery;
    }

    internal async Task ReconcileHealthChannelWithinAsync(AllstarrDbContext db, Guid scheduleId, Guid? reference, CancellationToken token)
    {
        var channel = await db.NotificationChannels.SingleOrDefaultAsync(item => item.HealthScheduleId == scheduleId, token);
        if (channel != null && channel.DestinationReferenceId != reference)
        {
            channel.Enabled = false;
            channel.Revision++;
        }
    }

    internal async Task ObserveHealthWithinAsync(AllstarrDbContext db, HealthSmokeRunBinding binding,
        HealthSmokeCompleted completed, HealthSmokeAlertDecision decision, Guid runId, CancellationToken token, HealthSmokeCompleted? previous = null)
    {
        await ReconcileHealthChannelWithinAsync(db, binding.ScheduleId, binding.Configuration.WebhookReferenceId, token);
        if (binding.Configuration.WebhookReferenceId is { } reference)
        {
            var channel = await db.NotificationChannels.SingleOrDefaultAsync(item => item.HealthScheduleId == binding.ScheduleId, token);
            var administrator = await db.Users.Where(user => user.Enabled && user.IsAdmin &&
                user.BackendType == backend.EffectiveValue.ToLower() && user.BackendInstanceId == identity.BackendInstanceId)
                .OrderBy(user => user.Id).Select(user => (Guid?)user.Id).FirstOrDefaultAsync(token);
            if (administrator != null)
            {
                if (channel == null)
                {
                    channel = new()
                    {
                        Id = Guid.CreateVersion7(),
                        OwnerUserId = administrator.Value,
                        Kind = "webhook",
                        DisplayName = "Health webhook",
                        Household = true,
                        HealthScheduleId = binding.ScheduleId
                    };
                    db.NotificationChannels.Add(channel);
                }
                if (channel.DestinationReferenceId != reference) channel.Revision++;
                channel.DestinationReferenceId = reference;
                channel.Enabled = true;
                await db.SaveChangesAsync(token);
            }
        }
        var scope = Deployment + ":household";
        if (previous?.OpenAlertSteps.Length > 0 && !await db.ProblemIncidents.AnyAsync(item => item.ScopeKey == scope &&
            item.Resource == "health" && item.Kind == "health-check", token))
        {
            db.ProblemIncidents.Add(new()
            {
                Id = Guid.CreateVersion7(),
                ScopeKey = scope,
                Resource = "health",
                Kind = "health-check",
                State = "open",
                Transition = 1,
                OpenedAt = previous.CompletedAt,
                LastObservedAt = previous.CompletedAt,
                LastNotifiedAt = previous.CompletedAt,
                Revision = 1,
                DetailJson = JsonSerializer.Serialize(new ProblemAlertDetail(HealthSteps: previous.OpenAlertSteps, Protocol: previous.Protocol), Json)
            });
            await db.SaveChangesAsync(token);
        }
        if (completed.OpenAlertSteps.Length == 0 && completed.Steps.Any(step => step.Status == "failed")) return;
        var steps = completed.OpenAlertSteps.Length > 0 ? completed.OpenAlertSteps : decision.Changes.Select(change => change.Step).ToArray();
        await ObserveWithinAsync(db, new("health-check", "health", null, completed.OpenAlertSteps.Length > 0,
            "warning", completed.CompletedAt, Detail: new(HealthSteps: steps, Protocol: binding.Protocol)), token, runId, binding.ScheduleId);
    }

    public Task<Guid> TestAsync(AdminAuthSession session, Guid channelId, CancellationToken token, string? kind = null) =>
        TestCoreAsync(db => RequireSessionAsync(db, session, token), channelId, kind, token);

    public Task<Guid> TestListenerAsync(Guid listener, Guid channelId, string? kind, CancellationToken token) =>
        TestCoreAsync(db => RequireListenerAsync(db, listener, token), channelId, kind, token, personalOnly: true);

    // A test without an event sends the plain test message; with a good-news event it sends that event's built-in
    // wording filled with example values.
    private async Task<Guid> TestCoreAsync(Func<AllstarrDbContext, Task<UserRecord>> resolve, Guid channelId, string? kind, CancellationToken token,
        bool personalOnly = false)
    {
        if (kind != null && !NotificationEvents.IsGoodNews(kind)) throw new ArgumentException("Choose a listed good-news event to test.");
        await _gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await resolve(db);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
            var channel = await db.NotificationChannels.SingleOrDefaultAsync(item => item.Id == channelId &&
                item.OwnerUserId == user.Id && item.HealthScheduleId == null && (!personalOnly || !item.Household), token) ?? throw new UnauthorizedAccessException();
            if (!await ChannelAuthorizedAsync(db, channel, token)) throw new ArgumentException("Enable the channel before sending a test.");
            var cutoff = clock.UtcNow.AddMinutes(-1);
            if (await db.NotificationDeliveries.AnyAsync(item => item.ChannelId == channelId && item.Event == "test" && item.CreatedAt > cutoff, token))
                throw new InvalidOperationException("Wait one minute before sending another test.");
            var delivery = await EnqueueWithinAsync(db, channel, null, "test", token, kind: kind);
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return delivery.Id;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Sends a failed delivery again with a fresh job, usually after its channel was fixed. The same delivery row is
    /// reused, so the log keeps one line and a problem that has moved on still cancels rather than arriving late.
    /// </summary>
    public async Task ResendAsync(AdminAuthSession session, Guid deliveryId, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await RequireSessionAsync(db, session, token);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
            var row = await db.NotificationDeliveries.SingleOrDefaultAsync(item => item.Id == deliveryId, token) ?? throw new UnauthorizedAccessException();
            var channel = await db.NotificationChannels.SingleOrDefaultAsync(item => item.Id == row.ChannelId &&
                item.OwnerUserId == user.Id && item.HealthScheduleId == null, token) ?? throw new UnauthorizedAccessException();
            var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(item => item.Id == row.JobId, token);
            if (row.Status != "failed" && job?.State != DurableJobState.Failed) throw new ArgumentException("Only a failed notification can be sent again.");
            if (!await ChannelAuthorizedAsync(db, channel, token)) throw new ArgumentException("Enable the channel before sending again.");
            var queued = await jobs.EnqueueInExistingTransactionAsync(db,
                new DurableJobEnqueueRequest<ProblemAlertDeliveryPayload>(DeliveryJobType, $"problem-alert:{row.Id:N}:{Guid.CreateVersion7():N}",
                    new(row.Id), channel.OwnerUserId, MaxAttempts: 5), token);
            row.JobId = queued.JobId;
            row.ChannelRevision = channel.Revision;
            row.Status = "pending";
            row.Attempt = 0;
            row.SafeError = null;
            row.NextAttemptAt = null;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
        finally { _gate.Release(); }
    }

    internal async Task<IDisposable> LockDeliveryAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        return new DeliveryLease(_gate);
    }

    private sealed class DeliveryLease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    internal static NotificationChannelView View(NotificationChannelRecord channel) =>
        new(channel.Id, channel.DisplayName, channel.Kind, channel.Enabled, channel.Household, true, channel.Revision,
            NotificationEvents.Effective(ReadEvents(channel), channel.Household));

    internal static Dictionary<string, bool> ReadEvents(NotificationChannelRecord channel) =>
        JsonSerializer.Deserialize<Dictionary<string, bool>>(channel.EventsJson, Json) ?? new(StringComparer.Ordinal);

    // An incident keeps the id of an account or a source; people know it by its name.
    internal async Task<Dictionary<string, string>> SourceNamesAsync(AllstarrDbContext db, IReadOnlyCollection<string> resources, CancellationToken token)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var ids = new List<Guid>();
        foreach (var resource in resources)
            if (Guid.TryParseExact(resource, "N", out var id)) ids.Add(id);
            else if (ProviderAccountNames.DefaultName(resource, registry) is { } name) names[resource] = name;
        foreach (var account in await db.ProviderAccounts.AsNoTracking().Where(item => ids.Contains(item.Id)).ToArrayAsync(token))
        {
            var name = ProviderAccountNames.DefaultName(account.ProviderId, registry) ?? account.ProviderId;
            names[account.Id.ToString("N")] = ProviderAccountNames.CustomLabel(account, registry) is { } label && label != name ? $"{name} ({label})" : name;
        }
        return names;
    }

    internal static string Action(string kind) => kind switch
    {
        "provider-login" => "Sign in again under Sources → Accounts.",
        "source-failure" => "Open Sources to see why.",
        "disk-space" => "Free up some space on it.",
        "health-check" => "See Settings → Health for the results.",
        _ => "Manage these under Settings → Alerts."
    };
    internal static string Message(string kind, string state, string? source = null) => state == "resolved" ? kind switch
    {
        "disk-space" => "The drive Allstarr writes to has enough space again.",
        "health-check" => "Allstarr's health check passes again.",
        _ => $"{source ?? "The source"} works again."
    } : kind switch
    {
        "provider-login" => $"{source ?? "A source"} needs you to sign in again.",
        "source-failure" => $"{source ?? "A source"} keeps failing, or was paused because of it.",
        "disk-space" => "A drive Allstarr writes to is nearly full.",
        "health-check" => "An Allstarr health check is failing.",
        _ => "This is a test notification from Allstarr."
    };
}
