using allstarr.Core.Playback;
using allstarr.Core.Providers;
using allstarr.Providers.Contracts;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Globalization;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin/provider-diagnostics")]
[ServiceFilter(typeof(AdminPortFilter))]
public sealed class ProviderDiagnosticsController(
    IDbContextFactory<AllstarrDbContext> contextFactory,
    ProviderCtsDiagnosticRunner diagnosticRunner,
    IEffectiveProviderPolicyResolver providerPolicy,
    IProviderRegistry providers) : ControllerBase
{
    [HttpGet("deep-stream/latest")]
    public async Task<IActionResult> LatestDeepStream(CancellationToken cancellationToken)
    {
        if (!TryGetAdministrator(out var session, out var authError)) return authError!;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var auditRows = await db.AuditEvents.AsNoTracking()
            .Where(item => item.Category == "provider-cts" &&
                           (item.ActorUserId == session.AllstarrUserId ||
                            item.ActorUserId == null && item.Action == "scheduled.measure"))
            .OrderByDescending(item => item.CreatedAt)
            .Take(500)
            .ToArrayAsync(cancellationToken);
        var durableMeasurements = auditRows
            .Select(item => ParseMeasurement(item.DetailsJson, item.CreatedAt))
            .Where(item => item != null)
            .Cast<CtsMeasurement>()
            .Where(item => providers.TryGetCapability<IProviderStreamingCapability>(
                item.ProviderId, ProviderCapabilityKind.Streaming, out _))
            .GroupBy(item => new { item.ProviderAccountId, item.ProviderId })
            .Select(group => group.First())
            .ToArray();
        return Ok(new { measurements = durableMeasurements });
    }

    [HttpPost("deep-stream")]
    public async Task<IActionResult> DeepStream(
        [FromBody] DeepStreamDiagnosticRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryGetAdministrator(out var session, out var authError)) return authError!;
        if (!session.AllstarrUserId.HasValue)
            return Conflict(new { error = "The administrator session is not linked to an Allstarr user." });
        if (request.ProviderAccountId == Guid.Empty)
            return BadRequest(new { error = "A provider account is required." });

        string providerId;
        try { providerId = ProviderContractValidation.ProviderId(request.ProviderId, nameof(request.ProviderId)); }
        catch (ArgumentException exception) { return BadRequest(new { error = exception.Message }); }

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var identity = await db.Users.AsNoTracking()
            .Where(item => item.Id == session.AllstarrUserId.Value && item.Enabled && item.IsAdmin &&
                           item.BackendType == session.BackendType.ToLowerInvariant() &&
                           item.BackendInstanceId == session.BackendInstanceId && item.BackendPrincipalId == session.UserId)
            .OrderByDescending(item => item.LastSeenAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (identity == null)
            return Conflict(new { error = "No verified backend identity is available for this administrator." });

        var actor = new ProviderActorContext(
            ProviderActorKind.Administrator,
            session.AllstarrUserId.Value,
            new ProviderBackendPrincipal(identity.BackendType, identity.BackendInstanceId, identity.BackendPrincipalId));
        var correlationId = HttpContext.TraceIdentifier.Length <= 100
            ? HttpContext.TraceIdentifier
            : HttpContext.TraceIdentifier[..100];

        try
        {
            var quality = request.Quality;
            if (quality == ProviderAudioQuality.Any)
            {
                var policy = await providerPolicy.ResolveForUserAsync(session.AllstarrUserId.Value, cancellationToken);
                quality = AudioQualityPolicy.RequestedQuality(policy.AudioQuality);
            }
            var result = await diagnosticRunner.MeasureAsync(
                actor,
                providerId,
                request.ProviderAccountId,
                quality,
                correlationId,
                request.TrackId,
                cancellationToken);
            if (result.ReasonCode == LocalCapacityException.Code) LocalCapacityException.MarkResponse(Response);
            if (result.RetryAfterSeconds.HasValue)
                Response.Headers.RetryAfter = result.RetryAfterSeconds.Value.ToString(CultureInfo.InvariantCulture);
            return StatusCode(result.StatusCode, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499, new { error = "The diagnostic was canceled." });
        }
    }

    private static CtsMeasurement? ParseMeasurement(string json, DateTimeOffset measuredAt)
    {
        try
        {
            var value = JsonSerializer.Deserialize<CtsAuditPayload>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            return value == null
                ? null
                : new CtsMeasurement(
                    value.ProviderAccountId,
                    value.ProviderId ?? "provider",
                    ProviderRuntimeStatus.IsNeutralReason(value.Error) || value.Stage is "capability" or "account-resolution" or "concurrency"
                        ? "unknown" : value.Error == null ? "healthy" : "degraded",
                    value.ClickToStreamMilliseconds ?? value.FirstByteMilliseconds ?? 0,
                    value.Bars,
                    "cts",
                    measuredAt,
                    value.Error,
                    value.ProbeMode,
                    value.SelectionMode,
                    value.CorpusSize,
                    value.RequestedQuality,
                    value.ResolveMilliseconds,
                    value.HeadersMilliseconds,
                    value.FirstByteMilliseconds,
                    value.SampleBytes,
                    value.ThroughputKbps,
                    value.ContentType,
                    value.CacheState,
                    value.Quality,
                    value.SeekRung);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record CtsMeasurement(
        Guid? ProviderAccountId,
        string ProviderId,
        string Health,
        double LatencyMs,
        int Bars,
        string Metric,
        DateTimeOffset TestedAt,
        string? FailureCode,
        string? ProbeMode,
        string? SelectionMode,
        int? CorpusSize,
        string? RequestedQuality,
        double? ResolveMilliseconds,
        double? HeadersMilliseconds,
        double? FirstByteMilliseconds,
        int SampleBytes,
        double? ThroughputKbps,
        string? ContentType,
        string? CacheState,
        string? Quality,
        string? SeekRung);

    private sealed class CtsAuditPayload
    {
        public string? ProviderId { get; set; }
        public string? Stage { get; set; }
        public Guid? ProviderAccountId { get; set; }
        public string? ProbeMode { get; set; }
        public string? SelectionMode { get; set; }
        public int? CorpusSize { get; set; }
        public string? RequestedQuality { get; set; }
        public double? ResolveMilliseconds { get; set; }
        public double? HeadersMilliseconds { get; set; }
        public double? FirstByteMilliseconds { get; set; }
        public double? ClickToStreamMilliseconds { get; set; }
        public int SampleBytes { get; set; }
        public double? ThroughputKbps { get; set; }
        public string? ContentType { get; set; }
        public string? CacheState { get; set; }
        public int Bars { get; set; }
        public string? Quality { get; set; }
        public string? Error { get; set; }
        public string? SeekRung { get; set; }
    }

    private bool TryGetAdministrator(out AdminAuthSession session, out IActionResult? error)
    {
        session = null!;
        error = null;
        if (!HttpContext.Items.TryGetValue(AdminAuthSessionService.HttpContextSessionItemKey, out var value) ||
            value is not AdminAuthSession current)
        {
            error = Unauthorized(new { error = "Authentication required" });
            return false;
        }
        if (!current.IsAdministrator)
        {
            error = StatusCode(StatusCodes.Status403Forbidden, new { error = "Administrator access required" });
            return false;
        }
        session = current;
        return true;
    }
}

public sealed class DeepStreamDiagnosticRequest
{
    public string ProviderId { get; set; } = string.Empty;
    public Guid? ProviderAccountId { get; set; }
    public string? TrackId { get; set; }
    public string? TrackLabel { get; set; }
    public ProviderAudioQuality Quality { get; set; } = ProviderAudioQuality.Any;
}
