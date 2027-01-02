using allstarr.Core.Caching;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using allstarr.Core.Identity;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    private static readonly TimeSpan InferredStopDedupeWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PlaybackSignalDedupeWindow = TimeSpan.FromSeconds(8);

    /// <summary>One start, progress or stop report. <c>Session</c> is null when the app named no device.</summary>
    private sealed record PlaybackReport(JsonElement Payload, JellyfinSessionManager.PlaybackReportReceipt Receipt,
        string? ItemId, long? PositionTicks, string? PlaySessionId, string? DeviceId, JellyfinSessionKey? Session)
    {
        public bool IsPaused => IsTrue("IsPaused");

        public bool IsTrue(string property) =>
            Payload.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
    }

    // Jellyfin creates and keeps client sessions only after capabilities are reported.
    [HttpPost("Sessions/Capabilities")]
    [HttpPost("Sessions/Capabilities/Full")]
    [HttpGet("Sessions/Capabilities")]
    [HttpGet("Sessions/Capabilities/Full")]
    [RequestSizeLimit(allstarr.Middleware.RequestBodyLimits.PlaybackReport)]
    public async Task<IActionResult> ReportCapabilities()
    {
        try
        {
            var queryString = Request.QueryString.HasValue ? Request.QueryString.Value : "";

            _logger.LogDebug("📡 Session capabilities reported - Method: {Method}, QueryLength: {QueryLength}",
                Request.Method, MaskSensitiveQueryString(queryString).Length);
            _logger.LogDebug("Capabilities header keys: {HeaderKeys}",
                string.Join(", ", Request.Headers.Keys.Where(k =>
                    k.Contains("Auth", StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("Device", StringComparison.OrdinalIgnoreCase) ||
                    k.Contains("Client", StringComparison.OrdinalIgnoreCase))));

            var body = "{}";
            if (Request.Method == "POST" && Request.ContentLength > 0)
            {
                body = await ReadRequestBodyAsync();
                _logger.LogDebug("Capabilities body length: {BodyLength} bytes", body.Length);
            }

            var (_, statusCode) = await _proxyService.PostJsonAsync($"Sessions/Capabilities{queryString}", body, Request.Headers);

            var responseStatus = _interactionProtocolAdapter.ShapeCapabilitiesStatus(statusCode);
            _logger.LogDebug(
                "Session capabilities forwarded to Jellyfin ({UpstreamStatusCode} -> {ResponseStatusCode})",
                statusCode,
                responseStatus);
            return StatusCode(responseStatus);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to report session capabilities");
            return StatusCode(500);
        }
    }

    // A failed report is still answered 204: it must not interrupt playback in the app.
    [HttpPost("Sessions/Playing")]
    [HttpPost("PlayingItems/{itemId}")]
    [HttpPost("Users/{userId}/PlayingItems/{itemId}")]
    [RequestSizeLimit(allstarr.Middleware.RequestBodyLimits.PlaybackReport)]
    public async Task<IActionResult> ReportPlaybackStart()
    {
        var receipt = _sessionManager.CapturePlaybackReport();
        try
        {
            var body = await ReadPlaybackReportAsync();
            _logger.LogDebug("📻 Playback START reported");

            using var doc = JsonDocument.Parse(body);
            var report = ParsePlaybackReport(doc.RootElement, receipt);
            if (await SuppressSyntheticProviderPlaybackAsync(report.ItemId, report.Session)) return NoContent();
            ObserveUpcomingSongs(report, PlaybackTransition.Start);

            if (IsExternalSong(report.ItemId, out var provider, out var externalId))
                await ReportExternalStartAsync(report, report.ItemId, provider, externalId);
            else
                await ReportLibraryStartAsync(report, body);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to report playback start");
        }

        return NoContent();
    }

    private async Task ReportExternalStartAsync(PlaybackReport report, string itemId, string provider, string externalId)
    {
        var sessionReady = false;
        if (report.Session is { } session)
        {
            sessionReady = await EnsurePlaybackSessionAsync(session);
            if (!sessionReady)
                _logger.LogWarning(
                    "⚠️ SESSION: Could not ensure session from external playback start for device {DeviceId}",
                    report.DeviceId);

            var (previousItemId, previousPositionTicks) = _sessionManager.GetLastPlayingState(session);
            if (sessionReady && !string.IsNullOrWhiteSpace(previousItemId) &&
                (previousItemId != itemId || IsNewExternalOccurrence(session, report.Payload)))
                await ReportInferredStopAsync(session, previousItemId, previousPositionTicks, report.Receipt);
        }

        if (await IsDuplicateExternalSignalAsync("start", report.DeviceId, itemId, report.Payload))
        {
            _logger.LogDebug(
                "Skipping duplicate external playback start signal for {ItemId} on {DeviceId} (PlaySessionId: {PlaySessionId})",
                itemId,
                report.DeviceId ?? "unknown",
                report.PlaySessionId ?? "none");

            if (sessionReady)
            {
                if (await GetProviderSongAsync(provider, externalId) != null) ObservePlaybackActivity(report);
                _sessionManager.UpdateActivity(report.Session!.Value);
            }

            return;
        }

        var song = await GetProviderSongAsync(provider, externalId);
        _logger.LogInformation("▶️ External track playback started: {TrackName} ({Provider}/{ExternalId})",
            LoggedName(song), provider, externalId);

        var externalReport = BuildExternalReport(report.Payload, itemId, song, report.DeviceId);
        ObservePlaybackActivity(report);
        var (accepted, statusCode) = await SendPlaybackReportAsync("Sessions/Playing",
            JellyfinExternalPlaybackReport.SerializeUpstream(externalReport));
        if (accepted)
        {
            _logger.LogDebug(
                "✓ Ghost playback start forwarded to Jellyfin for external track ({StatusCode})",
                statusCode);
            await ObserveExternalReportAsync(externalReport, PlaybackTransition.Start, report.DeviceId, report.Receipt);
        }
        else
        {
            _logger.LogWarning("⚠️ Ghost playback start returned status {StatusCode} for external track", statusCode);
        }

        if (sessionReady) _sessionManager.UpdateActivity(report.Session!.Value);
    }

    private async Task ReportLibraryStartAsync(PlaybackReport report, string body)
    {
        var (itemId, session) = (report.ItemId, report.Session);
        // Tracked before Jellyfin is asked, so a transition the app never reports can be inferred.
        if (session != null && itemId != null) TrackPlayingItem(session.Value, report);

        if (itemId != null && await ShouldSuppressPlaybackSignalAsync("start", report.DeviceId, itemId))
        {
            _logger.LogDebug(
                "Skipping duplicate local playback start signal for {ItemId} on {DeviceId} (PlaySessionId: {PlaySessionId})",
                itemId,
                report.DeviceId ?? "unknown",
                report.PlaySessionId ?? "none");

            if (session != null)
            {
                _sessionManager.UpdateActivity(session.Value);
                TrackPlayingItem(session.Value, report);
            }

            return;
        }

        _logger.LogDebug("Forwarding playback start to Jellyfin...");
        if (await ForwardLibraryStartAsync(report, body))
        {
            // Most clients report only the item's id, so the name is logged only when one was sent.
            if (ParsePlaybackItemName(report.Payload) is { } name)
                _logger.LogInformation("🎵 Local track playback started: {Name} (ID: {ItemId})", name, itemId);
            else
                _logger.LogInformation("🎵 Local track playback started: {ItemId}", itemId);
            await QueuePlaybackSignalAsync(PlaybackTransition.Start, itemId, report.DeviceId, report.PlaySessionId, report.PositionTicks);
        }

        if (session == null)
        {
            _logger.LogWarning("⚠️ SESSION: No device ID found in headers for playback start");
        }
        else if (itemId != null)
        {
            if (await CreatePlaybackSessionAsync(session.Value))
            {
                _sessionManager.UpdateActivity(session.Value);
                TrackPlayingItem(session.Value, report);
                _logger.LogDebug("✓ SESSION: Session ensured for device {DeviceId} after playback start", report.DeviceId);
            }
            else
            {
                _logger.LogError("⚠️ SESSION: Failed to ensure session for device {DeviceId}", report.DeviceId);
            }
        }
    }

    // Sends the bare start first, then the app's own report when Jellyfin refuses that.
    private async Task<bool> ForwardLibraryStartAsync(PlaybackReport report, string body)
    {
        try
        {
            var (accepted, statusCode) = await SendPlaybackReportAsync("Sessions/Playing", JsonSerializer.Serialize(new
            {
                report.ItemId,
                PositionTicks = report.PositionTicks ?? 0
            }));
            if (accepted) return true;
            _logger.LogWarning("⚠️ Playback start returned status {StatusCode}, trying original body", statusCode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send playback start, trying basic");
        }

        return (await SendPlaybackReportAsync("Sessions/Playing", JellyfinExternalPlaybackReport.ForLibrarySong(body))).Accepted;
    }

    [HttpPost("Sessions/Playing/Progress")]
    [HttpPost("PlayingItems/{itemId}/Progress")]
    [HttpPost("Users/{userId}/PlayingItems/{itemId}/Progress")]
    [RequestSizeLimit(allstarr.Middleware.RequestBodyLimits.PlaybackReport)]
    public async Task<IActionResult> ReportPlaybackProgress()
    {
        var receipt = _sessionManager.CapturePlaybackReport();
        try
        {
            var body = await ReadPlaybackReportAsync();
            using var doc = JsonDocument.Parse(body);
            var report = ParsePlaybackReport(doc.RootElement, receipt);
            if (await SuppressSyntheticProviderPlaybackAsync(report.ItemId, report.Session)) return NoContent();
            ObserveUpcomingSongs(report, PlaybackTransition.Progress);

            if (report.ItemId == null)
                _logger.LogWarning(
                    "⚠️ Playback progress missing item id after parsing. Payload keys: {Keys}",
                    string.Join(", ", doc.RootElement.EnumerateObject().Select(p => p.Name)));

            if (IsExternalSong(report.ItemId, out var provider, out var externalId))
                await ReportExternalProgressAsync(report, report.ItemId, provider, externalId);
            else
                await ReportLibraryProgressAsync(report, body);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to report playback progress");
        }

        return NoContent();
    }

    private async Task ReportExternalProgressAsync(PlaybackReport report, string itemId, string provider, string externalId)
    {
        Song? song = null;
        var songRead = false;

        if (report.Session is { } session)
        {
            var sessionReady = await EnsurePlaybackSessionAsync(session);
            if (!sessionReady)
                _logger.LogWarning(
                    "⚠️ SESSION: Could not ensure session from external progress for device {DeviceId}",
                    report.DeviceId);

            var (previousItemId, previousPositionTicks) = _sessionManager.GetLastPlayingState(session);
            var songChanged = sessionReady && (previousItemId != itemId || IsNewExternalOccurrence(session, report.Payload));
            if (songChanged && !string.IsNullOrWhiteSpace(previousItemId))
                await ReportInferredStopAsync(session, previousItemId, previousPositionTicks, report.Receipt);
            if (sessionReady) _sessionManager.UpdateActivity(session);

            if (songChanged && !await IsDuplicateExternalSignalAsync("start", report.DeviceId, itemId, report.Payload))
            {
                song = await GetProviderSongAsync(provider, externalId);
                songRead = true;
                _logger.LogInformation(
                    "▶️ External track playback started (inferred from progress): {TrackName} ({Provider}/{ExternalId})",
                    LoggedName(song),
                    provider,
                    externalId);

                var startReport = BuildExternalReport(report.Payload, itemId, song, report.DeviceId);
                ObservePlaybackActivity(report);
                var (startAccepted, startStatusCode) = await SendPlaybackReportAsync("Sessions/Playing",
                    JellyfinExternalPlaybackReport.SerializeUpstream(startReport));
                if (startAccepted)
                {
                    await ObserveExternalReportAsync(startReport, PlaybackTransition.InferredStart, report.DeviceId, report.Receipt);
                    _logger.LogDebug("✓ Inferred external playback start forwarded to Jellyfin ({StatusCode})", startStatusCode);
                }
            }
            else if (songChanged)
            {
                _logger.LogDebug(
                    "Skipping duplicate inferred external playback start signal for {ItemId} on {DeviceId} (PlaySessionId: {PlaySessionId})",
                    itemId,
                    report.DeviceId,
                    report.PlaySessionId ?? "none");
            }
            else if (!sessionReady)
            {
                _logger.LogDebug(
                    "Skipping inferred external playback start/stop from progress for {DeviceId} because session is unavailable",
                    report.DeviceId);
            }
        }

        if (!songRead) song = await GetProviderSongAsync(provider, externalId);

        var externalReport = BuildExternalReport(report.Payload, itemId, song, report.DeviceId);
        ObservePlaybackActivity(report);
        var (accepted, statusCode) = await SendPlaybackReportAsync("Sessions/Playing/Progress",
            JellyfinExternalPlaybackReport.SerializeUpstream(externalReport));
        if (accepted) await ObserveExternalReportAsync(externalReport, PlaybackTransition.Progress, report.DeviceId, report.Receipt);

        if (report.PositionTicks is { } ticks && TimeSpan.FromTicks(ticks) is var position &&
            position.Seconds % 30 == 0 && position.Milliseconds < 500)
            _logger.LogDebug(
                "▶️ External track progress: {Position:mm\\:ss} ({Provider}/{ExternalId}) - Status: {StatusCode}",
                position, provider, externalId, statusCode);
    }

    private async Task ReportLibraryProgressAsync(PlaybackReport report, string body)
    {
        if (report.ItemId is { } itemId)
        {
            if (report.Session is { } session) await InferLibraryTransitionAsync(session, report, itemId);

            if (report.PositionTicks is { } ticks && TimeSpan.FromTicks(ticks) is var position &&
                position.Seconds % 10 == 0 && position.Milliseconds < 500)
                _logger.LogDebug("▶️ Progress: {Position:mm\\:ss} for item {ItemId}", position, itemId);
        }

        _logger.LogDebug("📤 Sending playback progress body ({BodyLength} bytes)", body.Length);
        var (accepted, statusCode) = await SendPlaybackReportAsync("Sessions/Playing/Progress",
            JellyfinExternalPlaybackReport.ForLibrarySong(body));
        if (accepted)
            await QueuePlaybackSignalAsync(PlaybackTransition.Progress, report.ItemId, report.DeviceId, report.PlaySessionId,
                report.PositionTicks, paused: report.IsPaused);
        else
            _logger.LogWarning("⚠️ Progress report returned {StatusCode} for item {ItemId}", statusCode, report.ItemId);
    }

    // Mobile clients may never report a start or a stop, so a song change seen in progress stands in for both.
    private async Task InferLibraryTransitionAsync(JellyfinSessionKey session, PlaybackReport report, string itemId)
    {
        var sessionReady = await EnsurePlaybackSessionAsync(session);
        if (!sessionReady)
            _logger.LogWarning(
                "⚠️ SESSION: Could not ensure session from progress for device {DeviceId}",
                report.DeviceId);

        var (previousItemId, previousPositionTicks) = _sessionManager.GetLastPlayingState(session);
        var songChanged = sessionReady && previousItemId != itemId;
        if (songChanged && !string.IsNullOrWhiteSpace(previousItemId))
            await ReportInferredStopAsync(session, previousItemId, previousPositionTicks, report.Receipt);

        if (sessionReady)
        {
            _sessionManager.UpdateActivity(session);
            TrackPlayingItem(session, report);
        }

        if (songChanged && !await ShouldSuppressPlaybackSignalAsync("start", report.DeviceId, itemId))
        {
            _logger.LogDebug("🎵 Local track playback started (inferred from progress): {ItemId}", itemId);
            var (accepted, statusCode) = await SendPlaybackReportAsync("Sessions/Playing", JsonSerializer.Serialize(new
            {
                ItemId = itemId,
                PositionTicks = report.PositionTicks ?? 0
            }));
            if (accepted)
            {
                await QueuePlaybackSignalAsync(PlaybackTransition.InferredStart, itemId, report.DeviceId, report.PlaySessionId, report.PositionTicks);
                _logger.LogDebug("✓ Inferred playback start forwarded to Jellyfin ({StatusCode})", statusCode);
            }
            else
            {
                _logger.LogDebug("Inferred playback start returned {StatusCode}", statusCode);
            }
        }
        else if (songChanged)
        {
            _logger.LogDebug(
                "Skipping duplicate inferred local playback start signal for {ItemId} on {DeviceId} (PlaySessionId: {PlaySessionId})",
                itemId,
                report.DeviceId,
                report.PlaySessionId ?? "none");
        }
        else if (!sessionReady)
        {
            _logger.LogDebug(
                "Skipping inferred local playback start/stop from progress for {DeviceId} because session is unavailable",
                report.DeviceId);
        }

        await MarkLibrarySongPlayedAsync(session, report, itemId);
    }

    private async Task ReportInferredStopAsync(JellyfinSessionKey session, string itemId, long? positionTicks,
        JellyfinSessionManager.PlaybackReportReceipt receipt)
    {
        var deviceId = session.DeviceId;
        if (await SuppressSyntheticProviderPlaybackAsync(itemId, session)) return;
        if (_sessionManager.WasRecentlyExplicitlyStopped(session, itemId, InferredStopDedupeWindow))
        {
            _logger.LogDebug(
                "Skipping inferred stop for {ItemId} on {DeviceId} (explicit stop already recorded within {Window}s)",
                itemId,
                deviceId,
                InferredStopDedupeWindow.TotalSeconds);
            return;
        }

        var isExternal = IsExternalSong(itemId, out var provider, out var externalId);
        var duplicate = isExternal
            ? await IsDuplicateExternalSignalAsync("stop", deviceId, itemId, JsonSerializer.SerializeToElement(new { ItemId = itemId }))
            : await ShouldSuppressPlaybackSignalAsync("stop", deviceId, itemId);
        if (duplicate)
        {
            _logger.LogDebug(
                "Skipping duplicate inferred playback stop signal for {ItemId} on {DeviceId}",
                itemId,
                deviceId);
            return;
        }

        if (isExternal)
        {
            var song = await GetProviderSongAsync(provider!, externalId!);
            _logger.LogInformation(
                "🎵 External track playback stopped (inferred from progress): {TrackName} ({Provider}/{ExternalId})",
                LoggedName(song),
                provider,
                externalId);

            var stopPayload = JsonSerializer.SerializeToElement(new { ItemId = itemId, PositionTicks = positionTicks ?? 0 });
            var externalReport = BuildExternalReport(stopPayload, itemId, song, deviceId);
            var (externalAccepted, externalStatusCode) = await SendPlaybackReportAsync("Sessions/Playing/Stopped",
                JellyfinExternalPlaybackReport.SerializeUpstream(externalReport));
            if (externalAccepted)
            {
                await ObserveExternalReportAsync(externalReport, PlaybackTransition.InferredStop, deviceId, receipt, stopped: true);
                _logger.LogDebug("✓ Inferred external playback stop forwarded to Jellyfin ({StatusCode})", externalStatusCode);
            }

            return;
        }

        _logger.LogDebug("🎵 Local track playback stopped (inferred from progress): {ItemId}", itemId);
        var (accepted, statusCode) = await SendPlaybackReportAsync("Sessions/Playing/Stopped", JsonSerializer.Serialize(new
        {
            ItemId = itemId,
            PositionTicks = positionTicks ?? 0,
            IsPaused = false
        }));
        if (accepted)
        {
            await QueuePlaybackSignalAsync(PlaybackTransition.InferredStop, itemId, deviceId, null, positionTicks);
            _logger.LogDebug("✓ Inferred playback stop forwarded to Jellyfin ({StatusCode})", statusCode);
        }
        else
        {
            _logger.LogDebug("Inferred playback stop returned {StatusCode}", statusCode);
        }
    }

    // Keeps Jellyfin's play events for its plugins when Allstarr doesn't scrobble library songs and the app never sends a stop.
    private async Task MarkLibrarySongPlayedAsync(JellyfinSessionKey session, PlaybackReport report, string itemId)
    {
        if (!CanRunOptionalUserScopedWork() ||
            !_scrobblingSettings.Enabled ||
            _scrobblingSettings.LocalTracksEnabled ||
            !_scrobblingSettings.SyntheticLocalPlayedSignalEnabled ||
            _scrobblingHelper == null ||
            report.PositionTicks is not { } positionTicks ||
            _sessionManager.HasSentLocalPlayedSignal(session, itemId))
            return;

        if (_sessionManager.PlayingSince(session, itemId) is { } since)
            positionTicks = PlaybackSignalJobHandler.Heard(positionTicks, since, DateTimeOffset.UtcNow);
        var playedSeconds = (int)(positionTicks / TimeSpan.TicksPerSecond);
        if (playedSeconds < 25) return;

        var track = await _scrobblingHelper.GetScrobbleTrackFromItemIdAsync(itemId, Request.Headers);
        if (track?.DurationSeconds is not int durationSeconds || durationSeconds < 30) return;

        // Ten seconds after the usual scrobble point: half the song, at most four minutes.
        var triggerAtSeconds = (int)Math.Ceiling(Math.Min(durationSeconds / 2.0, 240.0) + 10.0);
        if (playedSeconds < triggerAtSeconds) return;

        var userId = ResolvePlaybackUserId(report.Payload);
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogDebug("Skipping local played signal for {ItemId} - no user id available", itemId);
            return;
        }

        var endpoint = $"UserPlayedItems/{Uri.EscapeDataString(itemId)}?userId={Uri.EscapeDataString(userId)}";
        var (accepted, statusCode) = await SendPlaybackReportAsync(endpoint, "{}");
        if (accepted)
        {
            _sessionManager.MarkLocalPlayedSignalSent(session, itemId);
            _logger.LogInformation(
                "🎧 Local played signal sent via PlayedItems for {ItemId} at {Position}s (trigger={Trigger}s)",
                itemId,
                playedSeconds,
                triggerAtSeconds);
        }
        else
        {
            _logger.LogDebug(
                "Local played signal returned {StatusCode} for {ItemId} (position={Position}s, trigger={Trigger}s)",
                statusCode,
                itemId,
                playedSeconds,
                triggerAtSeconds);
        }
    }

    [HttpPost("Sessions/Playing/Stopped")]
    [HttpDelete("PlayingItems/{itemId}")]
    [HttpDelete("Users/{userId}/PlayingItems/{itemId}")]
    [RequestSizeLimit(allstarr.Middleware.RequestBodyLimits.PlaybackReport)]
    public async Task<IActionResult> ReportPlaybackStopped()
    {
        var receipt = _sessionManager.CapturePlaybackReport();
        try
        {
            var body = await ReadPlaybackReportAsync();
            _logger.LogInformation("⏹️ Playback STOPPED reported");
            _logger.LogDebug("📤 Sending playback stop body ({BodyLength} bytes)", body.Length);

            using var doc = JsonDocument.Parse(body);
            var report = ParsePlaybackReport(doc.RootElement, receipt);
            var sessionEnded = report.Session is { } session && !_sessionManager.HasSession(session);
            report = RecoverStoppedItem(report);
            if (await SuppressSyntheticProviderPlaybackAsync(report.ItemId, report.Session)) return NoContent();
            ObserveUpcomingSongs(report, PlaybackTransition.Stop);

            if (IsExternalSong(report.ItemId, out var provider, out var externalId))
                await ReportExternalStopAsync(report, report.ItemId, provider, externalId, sessionEnded);
            else
                await ReportLibraryStopAsync(report, sessionEnded);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to report playback stopped");
        }

        return NoContent();
    }

    // Some clients send a stop without an item id; it is then the song their session was playing.
    private PlaybackReport RecoverStoppedItem(PlaybackReport report)
    {
        if (report.ItemId != null || report.Session is not { } session) return report;

        var (itemId, positionTicks) = _sessionManager.GetLastPlayingState(session);
        if (string.IsNullOrWhiteSpace(itemId) &&
            _sessionManager.GetExternalReport(session, includeStopped: true) is { } stoppedReport)
        {
            itemId = JellyfinExternalPlaybackReport.Text(stoppedReport, "ItemId");
            positionTicks = stoppedReport["PositionTicks"]?.GetValue<long>();
        }
        if (string.IsNullOrWhiteSpace(itemId)) return report;

        _logger.LogInformation("⏹️ Playback stop missing ItemId - recovered from session state: {ItemId}", itemId);
        return report with { ItemId = itemId, PositionTicks = report.PositionTicks ?? positionTicks };
    }

    private async Task ReportExternalStopAsync(PlaybackReport report, string itemId, string provider, string externalId, bool sessionEnded)
    {
        if (report.Session is { } current && IsStaleExternalStop(current, itemId, report.Payload)) return;
        if (await IsDuplicateExternalSignalAsync("stop", report.DeviceId, itemId, report.Payload))
        {
            _logger.LogDebug(
                "Skipping duplicate external playback stop signal for {ItemId} on {DeviceId} (PlaySessionId: {PlaySessionId})",
                itemId,
                report.DeviceId ?? "unknown",
                report.PlaySessionId ?? "none");
            if (ObservePlaybackActivity(report, stopped: true)) EndPlayingItem(report);
            return;
        }

        var name = ParsePlaybackItemName(report.Payload);
        var position = report.PositionTicks is { } reported
            ? TimeSpan.FromTicks(reported).ToString(@"mm\:ss", CultureInfo.InvariantCulture)
            : "unknown";
        Song? song = null;
        try
        {
            song = await GetProviderSongAsync(provider, externalId);
            if (song != null)
            {
                name = LoggedName(song);
                if (report.PositionTicks is { } ticks && song.Duration is > 0 and var seconds)
                    position = $"{TimeSpan.FromTicks(WithinSong(ticks, song)):mm\\:ss}/{TimeSpan.FromSeconds((double)seconds):mm\\:ss}";
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not fetch track metadata for external track on stop");
        }

        _logger.LogInformation(
            "🎵 External track playback stopped: {Name} at {Position} ({Provider}/{ExternalId})",
            name ?? "Unknown", position, provider, externalId);

        var externalReport = BuildExternalReport(report.Payload, itemId, song, report.DeviceId);
        ObservePlaybackActivity(report, stopped: true);
        var (accepted, statusCode) = await SendPlaybackReportAsync("Sessions/Playing/Stopped",
            JellyfinExternalPlaybackReport.SerializeUpstream(externalReport));
        if (!accepted) return;

        var acknowledged = await ObserveExternalReportAsync(externalReport, PlaybackTransition.Stop, report.DeviceId, report.Receipt,
            stopped: true, failed: sessionEnded);
        _logger.LogDebug("✓ Ghost playback stop forwarded to Jellyfin ({StatusCode})", statusCode);
        if (acknowledged) EndPlayingItem(report);
    }

    private async Task ReportLibraryStopAsync(PlaybackReport report, bool sessionEnded)
    {
        if (report.ItemId is { } itemId)
        {
            ObservePlaybackActivity(report, stopped: true);

            if (ParsePlaybackItemName(report.Payload) is { } name)
                _logger.LogInformation("🎵 Local track playback stopped: {Name} (ID: {ItemId})", name, itemId);
            else
                _logger.LogInformation("🎵 Local track playback stopped: {ItemId}", itemId);

            if (await ShouldSuppressPlaybackSignalAsync("stop", report.DeviceId, itemId))
            {
                _logger.LogDebug(
                    "Skipping duplicate local playback stop signal for {ItemId} on {DeviceId} (PlaySessionId: {PlaySessionId})",
                    itemId,
                    report.DeviceId ?? "unknown",
                    report.PlaySessionId ?? "none");
                EndPlayingItem(report);
                return;
            }
        }

        _logger.LogDebug("Forwarding playback stop to Jellyfin...");
        var body = JsonSerializer.Serialize(LibraryStopReport(report));
        _logger.LogDebug("📤 Sending playback stop body (IsPaused=false, {BodyLength} bytes)", body.Length);
        var (accepted, statusCode) = await SendPlaybackReportAsync("Sessions/Playing/Stopped",
            JellyfinExternalPlaybackReport.ForLibrarySong(body));
        if (accepted)
        {
            await QueuePlaybackSignalAsync(PlaybackTransition.Stop, report.ItemId, report.DeviceId, report.PlaySessionId,
                report.PositionTicks, paused: report.IsPaused, failed: sessionEnded || report.IsTrue("Failed"));
            _logger.LogDebug("✓ Playback stop forwarded to Jellyfin ({StatusCode})", statusCode);
            if (report is { Session: { } session, ItemId: { } stopped } &&
                _sessionManager.TakeFavoriteChangeDuringPlayback(session, stopped) is { } favorite)
                await ReapplyFavoriteAsync(stopped, favorite);
            EndPlayingItem(report);
        }
        else if (statusCode == 401)
        {
            _logger.LogWarning("Playback stop returned 401 (token expired)");
        }
        else
        {
            _logger.LogWarning("Playback stop forward failed with status {StatusCode}", statusCode);
        }
    }

    // The app's own fields as sent, except that Jellyfin takes IsPaused=true as a pause even on its stopped route.
    private static Dictionary<string, object?> LibraryStopReport(PlaybackReport report)
    {
        var fields = new Dictionary<string, object?>();
        foreach (var property in report.Payload.EnumerateObject())
            fields[property.Name] = property.Name == "IsPaused" ? false : property.Value;
        if (!string.IsNullOrEmpty(report.ItemId)) fields.TryAdd("ItemId", report.ItemId);
        if (report.PositionTicks is { } positionTicks) fields.TryAdd("PositionTicks", positionTicks);
        return fields;
    }

    // Jellyfin's stop saves the play with the favorite flag it read when the song started, undoing a heart given
    // during the song, so that heart is sent again once the stop is saved.
    private async Task ReapplyFavoriteAsync(string itemId, bool favorite)
    {
        var endpoint = $"UserFavoriteItems/{Uri.EscapeDataString(itemId)}";
        var (body, status) = favorite ? await _proxyService.PostJsonAsync(endpoint, "{}", Request.Headers)
            : await _proxyService.DeleteAsync(endpoint, Request.Headers);
        body?.Dispose();
        if (status is >= 200 and < 300) _logger.LogInformation("Sent the favorite change made during playback of {ItemId} again", itemId);
        else _logger.LogWarning("Sending the favorite change made during playback of {ItemId} again failed with {StatusCode}", itemId, status);
    }

    [HttpPost("Sessions/Playing/Ping")]
    public async Task<IActionResult> PingPlaybackSession([FromQuery] string playSessionId)
    {
        try
        {
            _logger.LogDebug("Playback session ping: {SessionId}", playSessionId);
            await _proxyService.PostJsonAsync($"Sessions/Playing/Ping?playSessionId={Uri.EscapeDataString(playSessionId)}", "{}", Request.Headers);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to ping playback session");
        }

        return NoContent();
    }

    [HttpGet("Sessions")]
    [HttpPost("Sessions")]
    [HttpGet("Sessions/{**path}")]
    [HttpPost("Sessions/{**path}")]
    [HttpPut("Sessions/{**path}")]
    [HttpDelete("Sessions/{**path}")]
    public async Task<IActionResult> ProxySessionRequest(string? path = null)
    {
        if (string.IsNullOrEmpty(path) && HttpMethods.IsGet(Request.Method))
            return await ReadPlaybackSessionsAsync();
        // Jellyfin fails on an item it doesn't have, and nobody reads what an app has open.
        if ("Viewing".Equals(path, StringComparison.OrdinalIgnoreCase) &&
            JellyfinMusicEndpointPolicy.IsSynthesizedMusicItemId(Request.Query["itemId"].ToString())) return NoContent();
        return await RelayCurrentRequestAsync(string.IsNullOrEmpty(path) ? "Sessions" : $"Sessions/{path}");
    }

    private JellyfinSessionKey PlaybackSessionKey(string deviceId)
    {
        var context = HttpContext.RequireProtocolExecutionContext();
        return new(context.BackendInstanceId, context.VerifiedBackendPrincipalId, deviceId);
    }

    private async Task<bool> EnsurePlaybackSessionAsync(JellyfinSessionKey session) =>
        _sessionManager.HasSession(session) || await CreatePlaybackSessionAsync(session) || _sessionManager.HasSession(session);

    private Task<bool> CreatePlaybackSessionAsync(JellyfinSessionKey session)
    {
        var (_, client, device, version) = ExtractDeviceInfo(Request.Headers);
        var principal = HttpContext.Items.TryGetValue(BackendIdentityResolver.HttpContextPrincipalItemKey, out var value)
            ? value as AllstarrPrincipal
            : null;
        return _sessionManager.EnsureSessionAsync(session, client ?? "Unknown", device ?? "Unknown", version ?? "1.0",
            Request.Headers, principal);
    }

    private void TrackPlayingItem(JellyfinSessionKey session, PlaybackReport report)
    {
        ObservePlaybackActivity(report);
        _sessionManager.UpdatePlayingItem(session, report.ItemId, report.PositionTicks, report.Receipt);
    }

    private void EndPlayingItem(PlaybackReport report)
    {
        if (report.Session is not { } session) return;
        if (!string.IsNullOrWhiteSpace(report.ItemId)) _sessionManager.MarkExplicitStop(session, report.ItemId, report.Receipt);
        _sessionManager.UpdatePlayingItem(session, null, null, report.Receipt);
    }

    private async Task<(bool Accepted, int StatusCode)> SendPlaybackReportAsync(string endpoint, string body)
    {
        var (result, statusCode) = await _proxyService.PostJsonAsync(endpoint, body, Request.Headers);
        result?.Dispose();
        return (statusCode is 200 or 204, statusCode);
    }

    private async Task<string> ReadRequestBodyAsync()
    {
        Request.EnableBuffering();
        using var reader = new StreamReader(Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 1024, leaveOpen: true);
        var body = await reader.ReadToEndAsync();
        Request.Body.Position = 0;
        return body;
    }

    // Older apps name the song in the address (PlayingItems/{itemId}) and send the rest in the query.
    private async Task<string> ReadPlaybackReportAsync()
    {
        if (RouteData.Values["itemId"] is not string itemId) return await ReadRequestBodyAsync();
        var report = new JsonObject { ["ItemId"] = itemId };
        foreach (var name in new[] { "MediaSourceId", "PlaySessionId", "PlayMethod", "RepeatMode" })
            if (Request.Query[name].ToString() is { Length: > 0 } text) report[name] = text;
        foreach (var name in new[] { "PositionTicks", "VolumeLevel" })
            if (long.TryParse(Request.Query[name], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) report[name] = number;
        foreach (var name in new[] { "CanSeek", "IsPaused", "IsMuted" })
            if (bool.TryParse(Request.Query[name], out var flag)) report[name] = flag;
        return report.ToJsonString();
    }

    private PlaybackReport ParsePlaybackReport(JsonElement payload, JellyfinSessionManager.PlaybackReportReceipt receipt)
    {
        var deviceId = ResolveDeviceId(payload);
        return new(payload, receipt, ParsePlaybackItemId(payload), ParsePlaybackPositionTicks(payload), ParsePlaybackSessionId(payload),
            deviceId, deviceId == null ? null : PlaybackSessionKey(deviceId));
    }

    private bool IsExternalSong([NotNullWhen(true)] string? itemId, [NotNullWhen(true)] out string? provider,
        [NotNullWhen(true)] out string? externalId)
    {
        (provider, externalId) = (null, null);
        if (itemId == null) return false;
        (var isExternal, provider, externalId) = _localLibraryService.ParseSongId(itemId);
        return isExternal && provider != null && externalId != null;
    }

    private static string LoggedName(Song? song) => song == null ? "Unknown" : $"{song.Artist} - {song.Title}";

    private string? ResolvePlaybackUserId(JsonElement payload)
    {
        if (TryReadStringProperty(payload, "UserId") is { } payloadUserId) return payloadUserId;
        var queryUserId = Request.Query["userId"].ToString();
        return string.IsNullOrWhiteSpace(queryUserId) ? _settings.UserId : queryUserId;
    }

    private string? ResolveDeviceId(JsonElement payload) =>
        new[]
        {
            ExtractDeviceInfo(Request.Headers).deviceId,
            TryReadStringProperty(payload, "DeviceId"),
            Request.Headers["X-Emby-Device-Id"].FirstOrDefault(),
            Request.Query["DeviceId"].ToString()
        }.FirstOrDefault(deviceId => !string.IsNullOrWhiteSpace(deviceId));

    private async Task<bool> ShouldSuppressPlaybackSignalAsync(string signalType, string? deviceId, string itemId)
    {
        var cacheKey = PlaybackSignalCacheKey(signalType, deviceId, itemId);
        if (await _cache.ExistsAsync(cacheKey)) return true;
        await _cache.SetStringAsync(cacheKey, "1", PlaybackSignalDedupeWindow);
        return false;
    }

    private string PlaybackSignalCacheKey(string signalType, string? deviceId, string identity)
    {
        var context = HttpContext.RequireProtocolExecutionContext();
        return CacheKeyBuilder.BuildPlaybackSignalDedupeKey(context.BackendInstanceId, context.VerifiedBackendPrincipalId,
            signalType, string.IsNullOrWhiteSpace(deviceId) ? "unknown-device" : deviceId, identity);
    }

    private void ObserveUpcomingSongs(PlaybackReport report, PlaybackTransition transition)
    {
        if (_upcomingSongs == null || !CanRunOptionalUserScopedWork()) return;
        var itemId = report.ItemId ?? "";
        _upcomingSongs.Observe(HttpContext.RequireProtocolExecutionContext(), transition, itemId, report.DeviceId,
            report.PlaySessionId, report.PositionTicks, UpcomingPlaybackQueue.ParseJellyfin(report.Payload, itemId), report.IsPaused);
    }

    private async Task QueuePlaybackSignalAsync(PlaybackTransition transition, string? itemId,
        string? deviceId, string? playSessionId, long? positionTicks, bool paused = false, bool failed = false)
    {
        if (itemId == null || !CanRunOptionalUserScopedWork()) return;
        await _playbackObservations.RecordAsync(new(HttpContext.RequireProtocolExecutionContext(), transition,
            itemId, deviceId, playSessionId, positionTicks, DateTimeOffset.UtcNow, Paused: paused, Failed: failed), HttpContext.RequestAborted);
    }

    private async Task<bool> SuppressSyntheticProviderPlaybackAsync(string? itemId, JellyfinSessionKey? session)
    {
        if (!await SyntheticActivityPolicy.IsExcludedAsync(HttpContext, itemId)) return false;
        if (session is { } key && SyntheticActivityPolicy.IsProviderItem(_sessionManager.GetLastPlayingItemId(key)))
            _sessionManager.UpdatePlayingItem(key, null, null);
        return true;
    }

    private static string? ParsePlaybackItemId(JsonElement payload) =>
        TryReadStringProperty(payload, "ItemId") ??
        (payload.TryGetProperty("Item", out var item) ? TryReadStringProperty(item, "Id") : null);

    private static string? ParsePlaybackItemName(JsonElement payload) =>
        TryReadStringProperty(payload, "ItemName") ?? TryReadStringProperty(payload, "Name") ??
        (payload.TryGetProperty("Item", out var item) ? TryReadStringProperty(item, "Name") : null);

    private static string? ParsePlaybackSessionId(JsonElement payload) =>
        TryReadStringProperty(payload, "PlaySessionId") ??
        (payload.TryGetProperty("PlaySession", out var playSession) ? TryReadStringProperty(playSession, "Id") : null);

    // Apps send the position as a whole number, a fraction or text, and some send one below zero while a song starts.
    private static long? ParsePlaybackPositionTicks(JsonElement payload)
    {
        if (!payload.TryGetProperty("PositionTicks", out var value)) return null;
        var text = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)) return Math.Max(0, ticks);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction) ? (long)Math.Max(0, fraction) : null;
    }

    private static string? TryReadStringProperty(JsonElement element, string propertyName) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String && value.GetString() is var text && !string.IsNullOrWhiteSpace(text)
            ? text : null;
}
