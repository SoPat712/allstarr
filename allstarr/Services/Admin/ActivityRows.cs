using System.Globalization;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Configuration;
using allstarr.Providers.Extensions;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using allstarr.Providers.Spotify;

namespace allstarr.Services.Admin;

// Turns stored match decisions and audit events into the rows of the event log.
internal static class ActivityRows
{
    public static AdminUiActivityItem FromMatch(
        TrackMatchRecord match,
        ExternalMetadataSnapshotRecord? snapshot,
        ProviderTrackIdentityRecord? sourceIdentity,
        IReadOnlyCollection<ProviderTrackIdentityRecord> providerIdentities,
        TrackRouteLibrary library,
        IReadOnlyCollection<string>? providerPriority = null)
    {
        var route = snapshot == null
            ? null
            : TrackRouteProjector.Project(
                snapshot,
                match,
                manual: null,
                sourceIdentity,
                library,
                providerIdentities,
                providerPriority);
        var libraryTrack = route?.LibraryTrack;
        var providerRoute = route?.PrimaryProviderRoute;
        var providerCandidate = providerRoute == null
            ? null
            : MatchCandidateForRoute(match.CandidateResultsJson, providerRoute);
        var providerId = sourceIdentity?.ProviderId ?? snapshot?.ProviderId ?? "matching";
        var sourceTitle = snapshot == null ? null : AuditDetail(snapshot.PayloadJson, "title");
        var sourceArtist = snapshot == null ? null : AuditDetail(snapshot.PayloadJson, "artist");
        var sourceAlbum = snapshot == null ? null : AuditDetail(snapshot.PayloadJson, "album");
        var sourceIsrc = snapshot == null ? null : AuditDetail(snapshot.PayloadJson, "isrc");
        var targetTitle = libraryTrack?.Title ?? providerCandidate?.Title ??
            (providerRoute == null ? null : sourceTitle);
        var targetArtist = libraryTrack?.Artist ?? providerCandidate?.Artist ??
            (providerRoute == null ? null : sourceArtist);
        var artworkUrl = sourceIdentity != null
            ? ExternalArtworkUrl(providerId, sourceIdentity.ExternalId)
            : libraryTrack?.CoverArtReference == null
                ? null
                : LocalArtworkUrl(libraryTrack.BackendItemId);
        var technicalDetails = new Dictionary<string, string>
        {
            ["decisionId"] = match.Id.ToString("N"),
            ["decisionVersion"] = match.DecisionVersion.ToString(CultureInfo.InvariantCulture),
            ["policyVersion"] = match.PolicyVersion
        };
        foreach (var component in MatchScoreComponents(match.CandidateResultsJson, match.LibraryTrackId))
            technicalDetails[$"score.{component.Key}"] = component.Value.ToString(
                "0.###",
                CultureInfo.InvariantCulture);
        return new AdminUiActivityItem(
            match.Id.ToString("N"),
            "matching",
            providerId,
            MatchLabel(match.State),
            match.State.ToString().ToLowerInvariant(),
            MatchDetail(
                TrackLabel(sourceTitle, sourceArtist) ?? (sourceIdentity == null ? "External track" : $"{sourceIdentity.ProviderId}:{sourceIdentity.ExternalId}"),
                TrackLabel(targetTitle, targetArtist) ?? libraryTrack?.BackendItemId ?? providerRoute?.ExternalId ?? "no playable match",
                sourceIsrc,
                match.Confidence),
            match.DecidedAt,
            match.CorrelationId,
            Severity(match.State.ToString()),
            ProviderId: providerId,
            ArtworkUrl: artworkUrl,
            SourceTitle: sourceTitle,
            SourceArtist: sourceArtist,
            SourceAlbum: sourceAlbum,
            TargetProviderId: libraryTrack != null ? "library" : providerRoute?.ProviderId,
            TargetTitle: targetTitle,
            TargetArtist: targetArtist,
            ConfidenceLabel: $"{Math.Round(match.Confidence * 100, 1)}%",
            DurationMilliseconds: libraryTrack?.DurationMilliseconds ??
                (snapshot == null ? null : AuditDurationMilliseconds(snapshot.PayloadJson)),
            Isrc: sourceIsrc ?? libraryTrack?.Isrc,
            SourceProviderTrackId: sourceIdentity?.ExternalId,
            TargetProviderTrackId: providerRoute?.ExternalId,
            BackendItemId: libraryTrack?.BackendItemId,
            ActorUserId: match.OwnerUserId.ToString("N"),
            Action: match.PolicyVersion is TrackRematchAllService.RolloutPolicyVersion or TrackRematchAllService.RolloutFallbackPolicyVersion
                ? "automatic.review" : "track-match.evaluate",
            TechnicalDetails: technicalDetails);
    }

    private static IReadOnlyDictionary<string, double> MatchScoreComponents(
        string json,
        Guid? selectedLibraryTrackId)
    {
        try
        {
            var candidates = JsonSerializer.Deserialize<TrackMatchCandidateScore[]>(json);
            return candidates?.FirstOrDefault(item =>
                item.LibraryTrackId == selectedLibraryTrackId)?.Components ??
                candidates?.FirstOrDefault()?.Components ??
                new Dictionary<string, double>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, double>();
        }
    }

    private static TrackMatchCandidateScore? MatchCandidateForRoute(
        string json,
        DurableProviderRoute route)
    {
        try
        {
            return JsonSerializer.Deserialize<TrackMatchCandidateScore[]>(json)?
                .FirstOrDefault(candidate => candidate.ProviderTrackIds?.Any(item =>
                    ExternalTrackPlaybackPolicy.Normalize(item.Key) ==
                        ExternalTrackPlaybackPolicy.Normalize(route.ProviderId) &&
                    item.Value == route.ExternalId) == true);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static AdminUiActivityItem FromAudit(AuditEventRecord item)
    {
        var category = item.Category.Trim().ToLowerInvariant();
        var kind = category switch
        {
            "lyrics" when item.Action == "automatic.upgraded" => "job",
            "health-check" => "health",
            "background-task" => "job",
            "scrobble" => "scrobble",
            "provider-route" => "streaming",
            "track-identity" or "track-match" or "matching-rollout" => "matching",
            "library-index" or "library-promotion" or "library-file-check" => "library",
            ExtensionControlPlaneService.UpdateActivityCategory => "extension",
            _ => "administration"
        };
        var providerId = ActivityPresentation.SafeText(AuditDetail(item.DetailsJson, "providerId") ?? AuditDetail(item.DetailsJson, "selectedProviderId"), 200);
        var source = providerId ?? (category == "health-check" ? "Health" : category == "background-task" ? "Maintenance" :
            category == "lyrics" ? "Lyrics" : category == "matching-rollout" || MatchingUpkeepCategories.Contains(category) ? "Matching" :
            category == "onboarding" ? "Setup" : category == "library-file-check" ? "Library" : item.Category);
        (string Label, string Detail) setup = category == "onboarding" ? SetupActivity(item.Action, item.DetailsJson) : ("", "");
        var upkeep = MatchingUpkeepActivity(category, item.Action, item.DetailsJson);
        var detail = category switch
        {
            "onboarding" => setup.Detail,
            _ when upkeep.HasValue => upkeep.Value.Detail,
            "provider-cts" => PlaybackTestDetail(item.DetailsJson),
            "background-task" => item.Outcome is "success" or "succeeded" ? "Completed as scheduled."
                : "The task failed. A detailed reason was not retained; the next automatic check will try again.",
            "health-check" when item.Action == "configured" => "Health monitoring settings were saved.",
            "health-check" when item.Action == "started" => "The Health check started.",
            "library-index" when item.Action == "scan.completed" => LibraryScanDetail(item.DetailsJson),
            "configuration-migration" when item.Action == "legacy-env.apply" => LegacyImportDetail(item.DetailsJson),
            "scrobble" => AuditDetail(item.DetailsJson, "message") ?? TrackDetail(item.DetailsJson),
            "provider-route" => RouteDetail(item.DetailsJson),
            _ => AuditDetail(item.DetailsJson, "message") ?? Humanize(item.Category)
        };
        detail = ActivityPresentation.SafeText(detail) ?? Humanize(item.Action);
        var label = category switch
        {
            "onboarding" => setup.Label,
            _ when upkeep.HasValue => upkeep.Value.Label,
            "provider-cts" => item.Action == "scheduled.measure" ? "Scheduled playback test" : "Playback test",
            "matching-rollout" when item.Action == "checking-matches" => "Checking matches",
            "lyrics" when item.Action == "automatic.upgraded" => LyricsUpgradeLabel(item.DetailsJson),
            "background-task" => ActivityPresentation.SafeText(AuditDetail(item.DetailsJson, "name"), 200) ?? "Background maintenance",
            "health-check" when item.Action == "configured" => "Health monitoring updated",
            "health-check" => "Health check",
            "library-file-check" => "Damaged library file",
            ExtensionControlPlaneService.UpdateActivityCategory => item.Action switch
            {
                ExtensionControlPlaneService.UpdateInstalled => "Extension updated itself",
                ExtensionControlPlaneService.UpdateNeedsReview => "Extension update needs your review",
                _ => "Extension update didn't work"
            },
            "scrobble" => "Scrobble recorded",
            "configuration-migration" when item.Action == "legacy-env.apply" => "Allstarr 2 settings imported",
            "library-index" when item.Action == LibraryIndexDiagnostics.WaitingForSubsonicAccessAction =>
                "Library index waiting for Subsonic access",
            "provider-route" when item.Action == "plan" => "Playback route selected",
            "provider-route" => "Provider request completed",
            "library-promotion" => item.Action switch
            {
                "request-approved" => "Library request approved",
                "request-declined" => "Library request declined",
                "request-added" => "Added to your library",
                "request-waiting" => "Waiting for your allowance",
                "request-started" => "Library addition started",
                "request-pending" => "Library request sent",
                _ => "Library request failed"
            },
            _ => Humanize(item.Action)
        };
        var details = SafeAuditDetails(item.DetailsJson);
        var sourceTrackId = Detail(details, "sourceProviderTrackId", "sourceExternalId", "externalId");
        var backendItemId = Detail(details, "backendItemId", "targetBackendItemId");
        var activityJobId = JobReference(item)?.ToString("N");
        return new AdminUiActivityItem(
            item.Id.ToString("N"), kind, source, label, item.Outcome, detail, item.CreatedAt,
            item.CorrelationId, item.Outcome == ExtensionControlPlaneService.UpdateNeedsReview ? "warning" : Severity(item.Outcome), providerId,
            AuditDetail(item.DetailsJson, "playlistLinkId"),
            AuditDetail(item.DetailsJson, "playlistName"),
            ArtworkUrl: sourceTrackId == null
                ? backendItemId == null ? null : LocalArtworkUrl(backendItemId)
                : ExternalArtworkUrl(source, sourceTrackId),
            Isrc: Detail(details, "isrc"),
            SourceProviderTrackId: sourceTrackId,
            TargetProviderTrackId: Detail(details, "targetProviderTrackId", "targetExternalId"),
            BackendItemId: backendItemId,
            RouteDecisionId: Detail(details, "routeDecisionId"),
            ActorUserId: item.ActorUserId?.ToString("N"),
            Action: item.Action,
            DurationMilliseconds: LongDetail(details, "durationMilliseconds", "durationMs"),
            TechnicalDetails: details,
            JobId: activityJobId,
            ActionHref: category switch
            {
                "background-task" => "#/activity?view=tasks",
                "configuration-migration" when item.Action == "legacy-env.apply" => LegacyImportReportHref,
                "library-index" when item.Action == LibraryIndexDiagnostics.WaitingForSubsonicAccessAction =>
                    LibraryIndexDiagnostics.SubsonicAccessHref,
                _ => null
            },
            ActionLabel: category switch
            {
                "background-task" => "Open Tasks",
                "configuration-migration" when item.Action == "legacy-env.apply" => "Open the import report",
                "library-index" when item.Action == LibraryIndexDiagnostics.WaitingForSubsonicAccessAction =>
                    "Allow Subsonic access",
                _ => null
            });
    }

    public static Guid? JobReference(AuditEventRecord item)
    {
        if (item.Category == "health-check" && item.Action == "configured") return null;
        if ((item.SubjectType == "job" || item.Category == "health-check" && item.SubjectType == "health-run" && item.Action is "started" or "completed" or "artifacts") &&
            Guid.TryParse(item.SubjectId, out var subject)) return subject;
        return Guid.TryParse(AuditDetail(item.DetailsJson, "jobId"), out var id) ? id : null;
    }

    private static string LibraryScanDetail(string json)
    {
        long? Count(string key) => long.TryParse(AuditDetail(json, key), out var value) && value >= 0 ? value : null;
        var indexed = Count("indexed"); var seen = Count("seen");
        if (!indexed.HasValue || !seen.HasValue) return "Library scan completed; item counts were not retained.";
        var skippedPathless = Count("skippedPathless"); var skippedMalformed = Count("skippedMalformed");
        var withoutArtist = Count("indexedWithoutArtist") is > 0 and var none ? $" ({none:N0} without an artist tag)" : string.Empty;
        var skipped = string.Empty;
        if (skippedPathless.HasValue && skippedMalformed.HasValue && skippedPathless <= long.MaxValue - skippedMalformed &&
            skippedPathless + skippedMalformed is > 0 and var total)
        {
            var reasons = new[]
            {
                skippedPathless > 0 ? $"{skippedPathless:N0} with no file path" : null,
                skippedMalformed > 0 ? $"{skippedMalformed:N0} with no title, id or date from the media server" : null
            }.OfType<string>();
            skipped = $", {total:N0} skipped ({string.Join(", ", reasons)}); the next refresh checks them again";
        }
        return $"{indexed:N0} indexed{withoutArtist}, {seen:N0} seen{skipped}.";
    }

    internal const string LegacyImportReportHref = "#/settings/setup?step=" + OnboardingStateService.LegacyEnvironmentStep;

    private static string LegacyImportDetail(string json)
    {
        int Count(string key) => int.TryParse(AuditDetail(json, key), out var value) && value > 0 ? value : 0;
        string Counted(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";
        var parts = new List<string>();
        var settings = Count("settingsImported");
        if (settings > 0) parts.Add(Counted(settings, "setting", "settings"));
        var on = Count("accountsSwitchedOn");
        var off = Count("accountsLeftOff");
        if (on + off > 0) parts.Add($"{Counted(on + off, "service account", "service accounts")} ({on} switched on, {off} left off)");
        var linked = Count("playlistLinksCreated");
        var paused = Count("playlistLinksPaused");
        if (linked > 0) parts.Add(paused > 0 ? $"{Counted(linked, "playlist", "playlists")} linked ({paused} paused)" : $"{Counted(linked, "playlist", "playlists")} linked");
        var text = parts.Count == 0 ? "Nothing new was imported." : string.Join(", ", parts) + ".";
        if (string.Equals(AuditDetail(json, "automatic"), "true", StringComparison.OrdinalIgnoreCase))
            text = "Imported by itself on the first start of version 3: " + text;
        if (Count("waitingForAdministrator") > 0)
            text += " Some of the old settings belong to one listener and wait for an administrator to import them.";
        return text;
    }

    private static readonly HashSet<string> MatchingUpkeepCategories = new(StringComparer.Ordinal)
    {
        "track-identity", CatalogIdentityMaintenance.Category, IsrcRecordingMergeQueue.Category,
        "library-recording-link"
    };

    private static (string Label, string Detail)? MatchingUpkeepActivity(string category, string action, string json)
    {
        if (!MatchingUpkeepCategories.Contains(category)) return null;
        string? Count(string key) => long.TryParse(AuditDetail(json, key), out var value) && value >= 0 ? value.ToString(CultureInfo.InvariantCulture) : null;
        return action switch
        {
            "canonical-recording.create" => ("Recording added", "A song was recorded under its own recording."),
            "canonical-recording.enrich" => ("Recording details added", "A recording got another identifier, such as an ISRC."),
            "canonical-recording.merge" => ("Recordings joined", "Two entries for the same recording became one."),
            "canonical-recording.library-link" => ("Library song linked", "A library song was linked to its recording."),
            "track-identity.link" => ("Song linked to a recording", "A service's song was linked to its recording."),
            CatalogIdentityMaintenance.CompletionAction or CatalogIdentityMaintenance.LegacyCompletionAction =>
                ("Duplicate recordings checked", "Recordings that are the same song were joined."),
            IsrcRecordingMergeQueue.CompletionAction => ("Recordings with the same ISRC joined",
                Count("recordingsMerged") is { } merged ? $"{merged} recordings joined." : "Recordings that share an ISRC were joined."),
            LibraryRecordingLinkQueue.CompletionAction or LibraryRecordingLinkQueue.LegacyCompletionAction => ("Library songs linked to their recordings",
                Count("linked") is { } linked && Count("scanned") is { } scanned ? $"{linked} of {scanned} songs linked." :
                    "Library songs were linked to their recordings."),
            _ => ("Matching updated", Humanize(action))
        };
    }

    private static string PlaybackTestDetail(string json)
    {
        if (!bool.TryParse(AuditDetail(json, "succeeded"), out var succeeded))
            return "A test song was played from this service.";
        if (!succeeded)
        {
            var reason = AuditDetail(json, "reasonCode") ?? AuditDetail(json, "stage");
            return reason == null ? "The test song did not start." : $"The test song did not start ({reason}).";
        }
        return double.TryParse(AuditDetail(json, "clickToStreamMilliseconds"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var milliseconds) && milliseconds > 0
            ? $"The test song started in {milliseconds / 1000:0.0} s."
            : "The test song started.";
    }

    private static (string Label, string Detail) SetupActivity(string action, string json) => action switch
    {
        "onboarding.step" => ("Setup progress saved", "A step of the setup guide was reviewed or skipped."),
        "onboarding.complete" => ("Setup finished", "The setup guide was finished. It can be opened again from Settings."),
        "onboarding.reopen" => ("Setup guide reopened", "Nothing was reset; setup continues where it was left."),
        "backend.configure" => ("Media server connected", "An administrator was verified and the media-server connection was saved."),
        "backend.service-access" when string.Equals(AuditDetail(json, "enabled"), "true", StringComparison.OrdinalIgnoreCase) =>
            ("Media-server access turned on", "Playlist sync and library scans can use the saved access."),
        "backend.service-access" => ("Media-server access turned off", "Playlist sync and library scans stop until access is restored."),
        _ => ("Setup changed", Humanize(action))
    };

    private static string LyricsUpgradeLabel(string json)
    {
        var wordSynced = AuditDetail(json, "wordSynced");
        var changed = AuditDetail(json, "changed");
        return int.TryParse(wordSynced, out var words) && words > 0
            ? $"Found word-synced lyrics for {words} {(words == 1 ? "song" : "songs")}"
            : $"Found better lyrics for {changed ?? "0"} {(changed == "1" ? "song" : "songs")}";
    }

    private static long? AuditDurationMilliseconds(string json)
    {
        var milliseconds = AuditDetail(json, "durationMilliseconds") ?? AuditDetail(json, "durationMs");
        if (long.TryParse(milliseconds, out var value) && value > 0) return value;
        return double.TryParse(AuditDetail(json, "durationSeconds"), out var seconds) && seconds > 0
            ? checked((long)Math.Round(seconds * 1000d))
            : null;
    }

    private static long? LongDetail(IReadOnlyDictionary<string, string> details, params string[] names)
    {
        var value = Detail(details, names);
        return long.TryParse(value, out var parsed) && parsed > 0 ? parsed : null;
    }

    private static string LocalArtworkUrl(string backendItemId) =>
        $"/api/admin/downloads/artwork/{Uri.EscapeDataString(backendItemId)}";

    private static string ExternalArtworkUrl(string providerId, string externalId) =>
        LocalArtworkUrl($"ext-{providerId}-song-{externalId}");

    private static IReadOnlyDictionary<string, string> SafeAuditDetails(string json)
    {
        var result = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (result.Count >= 24) break;
                var key = property.Name.Trim();
                if (key.Length == 0 || IsSensitiveAuditKey(key)) continue;
                var value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False =>
                        property.Value.GetRawText(),
                    _ => null
                };
                if (string.IsNullOrWhiteSpace(value)) continue;
                var safe = SafeOperationalText.Sanitize(value, 500);
                if (!string.IsNullOrWhiteSpace(safe)) result[key] = safe;
            }
        }
        catch (JsonException)
        {
            // Old events can hold malformed details; the row still shows its readable text.
        }
        return result;
    }

    private static bool IsSensitiveAuditKey(string key)
    {
        var normalized = key.ToLowerInvariant();
        return normalized is "rawpayload" or "rawresponse" or "body" or "requestbody" or "responsebody" or "headers" or "stacktrace" or "exception" ||
               normalized.Contains("secret", StringComparison.Ordinal) ||
               normalized.Contains("token", StringComparison.Ordinal) ||
               normalized.Contains("password", StringComparison.Ordinal) ||
               normalized.Contains("cookie", StringComparison.Ordinal) ||
               normalized.Contains("credential", StringComparison.Ordinal) ||
               normalized.Contains("authorization", StringComparison.Ordinal);
    }

    private static string? Detail(IReadOnlyDictionary<string, string> details, params string[] keys)
    {
        foreach (var key in keys)
            if (details.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value;
        return null;
    }

    public static string Severity(string? state)
    {
        var normalized = state?.Trim().ToLowerInvariant() ?? string.Empty;
        if (normalized.Contains("fail", StringComparison.Ordinal) || normalized.Contains("error", StringComparison.Ordinal) ||
            normalized.Contains("reject", StringComparison.Ordinal) || normalized.Contains("unhealthy", StringComparison.Ordinal)) return "error";
        if (normalized.Contains("warn", StringComparison.Ordinal) || normalized.Contains("degrad", StringComparison.Ordinal) ||
            normalized.Contains("conflict", StringComparison.Ordinal) || normalized.Contains("retry", StringComparison.Ordinal) ||
            normalized.Contains("ambiguous", StringComparison.Ordinal) || normalized.Contains("partial", StringComparison.Ordinal)) return "warning";
        return "info";
    }

    private static string MatchLabel(TrackMatchState state) => state switch
    {
        TrackMatchState.Accepted or TrackMatchState.Pinned => "Track matched",
        TrackMatchState.Suggested => "Track match suggested",
        TrackMatchState.Ambiguous => "Track match needs review",
        TrackMatchState.Rejected => "Track match rejected",
        _ => "Track remains unmatched"
    };

    private static string MatchDetail(string source, string target, string? isrc, double confidence)
    {
        var parts = new List<string> { $"{source} matched to {target}" };
        if (!string.IsNullOrWhiteSpace(isrc)) parts.Add($"ISRC {isrc}");
        parts.Add($"{Math.Round(confidence * 100, 1)}% confidence");
        return string.Join(" · ", parts);
    }

    private static string? TrackLabel(string? title, string? artist)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        return string.IsNullOrWhiteSpace(artist) ? title.Trim() : $"{artist.Trim()} - {title.Trim()}";
    }

    private static string TrackDetail(string json)
    {
        var title = AuditDetail(json, "Title") ?? "Unknown track";
        var artist = AuditDetail(json, "Artist");
        return string.IsNullOrWhiteSpace(artist) ? title : $"{title} · {artist}";
    }

    private static string RouteDetail(string json)
    {
        var capability = AuditDetail(json, "capability");
        var stage = AuditDetail(json, "Stage");
        var reason = AuditDetail(json, "ReasonCode");
        return string.Join(" · ", new[] { capability, stage, reason }.Where(value => !string.IsNullOrWhiteSpace(value))) is { Length: > 0 } detail
            ? detail
            : "Provider route evaluated";
    }

    private static string? AuditDetail(string json, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            foreach (var candidate in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase)) continue;
                return candidate.Value.ValueKind == JsonValueKind.String
                    ? candidate.Value.GetString()
                    : candidate.Value.ToString();
            }
        }
        catch (JsonException)
        {
            // Old events can hold malformed details; the event stays visible without them.
        }
        return null;
    }

    public static string Humanize(string value) =>
        string.Join(' ', value.Split(['-', '_', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Select(part => char.ToUpperInvariant(part[0]) + part[1..]));
}
