using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Enrichment;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Jellyfin;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.AudioMuse;

public sealed record AudioMuseStatus(string? Reason, int AccessibleLibrarySongs = 0, int AnalyzedSongs = 0, bool CoverageComplete = false)
{
    public string? CoverageMessage => Reason == null ? string.Create(CultureInfo.InvariantCulture,
        $"{AnalyzedSongs:N0} of your {AccessibleLibrarySongs:N0} library songs are analyzed") : null;
}

public sealed class AudioMuseDiscovery(IDbContextFactory<AllstarrDbContext> factory, AudioMuseSettings settings,
    AudioMuseClient client, IBackendLibraryAccessResolver access, IEffectiveProviderPolicyResolver policies,
    IBackendLibraryPermissionSource permissions, IHttpClientFactory clients,
    IConfiguration configuration, SharedTagStore tags, ILogger<AudioMuseDiscovery>? logger = null)
{
    public async Task<AudioMuseStatus> StatusAsync(ProtocolExecutionContext context, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var cancellationToken = token;
        token = deadline.Token;
        try
        {
            var (_, _, coverage) = await BoundAsync(context, token);
            await using var db = await factory.CreateDbContextAsync(token);
            var allowed = await access.ResolveAsync(context, token);
            var query = LibraryTrackAccess.Query(db, context, allowed);
            var count = await query.CountAsync(token);
            return new(null, count, coverage.Analyzed!.Value, coverage.Complete);
        }
        catch (Exception error) when (Unavailable(error, cancellationToken) is not null) { return new(Unavailable(error, cancellationToken)); }
    }

    internal async Task<IReadOnlyDictionary<string, AudioMuseScores>> MixFeaturesAsync(ProtocolExecutionContext context,
        IEnumerable<string> ids, CancellationToken token)
    {
        var result = new Dictionary<string, AudioMuseScores>(StringComparer.Ordinal);
        var (asked, found, analyzed, reason) = (0, 0, 0, (string?)null);
        try
        {
            // Songs are matched 150 at a time, each batch with its own time limit, so a long list is read whole.
            foreach (var batch in ids.Distinct(StringComparer.Ordinal).Chunk(150))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                var (endpoint, server, _) = await BoundAsync(context, deadline.Token);
                var rows = await ResolveAsync(context, batch.Select(id => new AudioMuseTrack(id)).ToArray(), deadline.Token);
                (asked, found) = (asked + batch.Length, found + rows.Length);
                foreach (var row in rows)
                {
                    if (!await client.AnalyzedAsync(endpoint, server, row.BackendItemId, deadline.Token)) continue;
                    analyzed++;
                    try { result[row.BackendItemId] = await client.ScoresAsync(endpoint, server, row.BackendItemId, deadline.Token); }
                    catch (AudioMuseUnavailable error) when (error.Reason == "song_not_analyzed") { }
                }
            }
        }
        catch (Exception error) when (Unavailable(error, token) != null) { reason = Unavailable(error, token); }
        logger?.LogInformation("AudioMuse features: {Asked} asked, {Found} in the library, {Analyzed} analyzed, {Scored} scored{Reason}",
            asked, found, analyzed, result.Count, reason == null ? "" : "; stopped: " + reason);
        return result;
    }

    internal async Task<LibraryTrackRecord[]> MixSimilarAsync(ProtocolExecutionContext context, string seedId, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var seed = (await ResolveAsync(context, [new(seedId)], deadline.Token)).SingleOrDefault();
            if (seed == null) return [];
            var (endpoint, server, _) = await BoundAsync(context, deadline.Token);
            if (!await client.AnalyzedAsync(endpoint, server, seedId, deadline.Token)) return [];
            return await ResolveAsync(context, await client.SimilarAsync(endpoint, server, seedId, deadline.Token), deadline.Token);
        }
        catch (Exception error) when (Unavailable(error, token) != null) { return []; }
    }

    // Allstarr was checked against AudioMuse 3.6.4; later 3.x releases keep the same API.
    internal static bool SupportedVersion(string? version) =>
        Version.TryParse(version?.Trim().TrimStart('v', 'V'), out var parsed) && parsed.Major == 3 && parsed >= new Version(3, 6, 4);

    private async Task<(AudioMuseEndpoint Endpoint, string Server, AudioMuseCoverage Coverage)> BoundAsync(ProtocolExecutionContext context, CancellationToken token)
    {
        var endpoint = await settings.EndpointAsync(token) ?? throw new AudioMuseUnavailable("not_enabled");
        if (context.Protocol != ProtocolKind.Jellyfin ||
            configuration["Backend:Type"] is { } backendType && !backendType.Equals("Jellyfin", StringComparison.OrdinalIgnoreCase) || context.BackendInstanceId != (configuration["Identity:BackendInstanceId"] ?? "primary"))
            throw new AudioMuseUnavailable("not_set_up");
        if (!await client.HealthAsync(endpoint, token)) throw new AudioMuseUnavailable("not_reachable");
        if (!SupportedVersion(await client.VersionAsync(endpoint, token))) throw new AudioMuseUnavailable("unsupported_version");
        var servers = (await client.ServersAsync(endpoint, token)).Where(s => s.Type.Equals("jellyfin", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (servers.Length > 1)
            servers = servers.Where(s => AudioMuseSettings.TryBaseUri(s.Url, out var uri) &&
                AudioMuseSettings.TryBaseUri(configuration["Jellyfin:Url"], out var backend) && uri == backend).ToArray();
        if (servers.Length != 1 || string.IsNullOrWhiteSpace(servers[0].Id)) throw new AudioMuseUnavailable("not_linked");
        var coverage = await client.CoverageAsync(endpoint, servers[0].Id, token);
        if (coverage.ServerId != servers[0].Id || !coverage.Enabled || coverage.Analyzed == null || coverage.Total == null ||
            coverage.Analyzed > coverage.Total) throw new AudioMuseUnavailable("not_set_up");
        if (coverage.Analyzed == 0) throw new AudioMuseUnavailable("too_little_analyzed_music");
        return (endpoint, servers[0].Id, coverage);
    }

    private async Task<LibraryTrackRecord[]> ResolveAsync(ProtocolExecutionContext context, AudioMuseTrack[] candidates, CancellationToken token)
    {
        var ids = candidates.Select(c => c.Id).Where(id => id.Length is > 0 and <= 200 && !id.StartsWith("fp_", StringComparison.OrdinalIgnoreCase) &&
            !id.StartsWith("ext-", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal).Take(150).ToArray();
        await using var db = await factory.CreateDbContextAsync(token);
        var allowed = await access.ResolveAsync(context, token);
        var rows = await LibraryTrackAccess.Query(db, context, allowed).Where(r => ids.Contains(r.BackendItemId)).ToArrayAsync(token);
        if (context.Principal == null) throw new UnauthorizedAccessException();
        // The library index keeps a copy of each song for every listener. Dropping songs with several rows matched
        // nothing once a second listener existed; the viewer's own copy is the one to use.
        var viewer = context.Principal.UserId;
        var byId = rows.GroupBy(r => r.BackendItemId, StringComparer.Ordinal).ToDictionary(g => g.Key,
            g => g.OrderByDescending(r => r.OwnerUserId == viewer).ThenBy(r => r.Id).First(), StringComparer.Ordinal);
        if ((await policies.ResolveForUserAsync(context.Principal.UserId, token)).Preferences.ExplicitFilter == "CleanOnly" && byId.Count > 0)
        {
            using var request = await permissions.CreateRequestAsync(context, token);
            if (request == null) return [];
            request.RequestUri = new(new Uri(configuration["Jellyfin:Url"]!.TrimEnd('/') + "/"),
                "Items?UserId=" + Uri.EscapeDataString(context.VerifiedBackendPrincipalId) + "&IncludeItemTypes=Audio&Recursive=true&Ids=" +
                Uri.EscapeDataString(string.Join(',', byId.Keys)) + "&Fields=OfficialRating");
            request.Method = HttpMethod.Get;
            using var http = clients.CreateClient(JellyfinProxyService.HttpClientName);
            using var response = await http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return [];
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(token));
            var clean = (root?["Items"] as JsonArray ?? []).OfType<JsonObject>().Where(r =>
                CleanOnlyProtocolContent.Text(r, "Type") == "Audio" && CleanOnlyProtocolContent.Rating(r, ProtocolKind.Jellyfin) is 0 or 3)
                .Select(r => CleanOnlyProtocolContent.Text(r, "Id")).ToHashSet(StringComparer.Ordinal);
            byId = byId.Where(p => clean.Contains(p.Key)).ToDictionary();
        }
        foreach (var candidate in candidates.DistinctBy(c => c.Id))
            if (byId.TryGetValue(candidate.Id, out var row) && row.CanonicalRecordingId is { } recording &&
                (candidate.MoodVector != null || candidate.OtherFeatures != null || candidate.TopGenre != null || candidate.TopMood != null))
                await tags.CaptureAudioMuseAsync(recording, candidate.MoodVector, candidate.OtherFeatures, candidate.TopGenre, candidate.TopMood, token);
        return ids.Where(byId.ContainsKey).Select(id => byId[id]).ToArray();
    }

    private static string? Unavailable(Exception error, CancellationToken token) => error switch
    {
        AudioMuseUnavailable unavailable => unavailable.Reason,
        HttpRequestException => "not_reachable",
        OperationCanceledException when !token.IsCancellationRequested => "not_reachable",
        JsonException or InvalidOperationException => "not_set_up",
        _ => null
    };
}
