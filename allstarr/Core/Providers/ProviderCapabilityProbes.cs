using allstarr.Providers.Qobuz;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using allstarr.Core.Operations;
using allstarr.Providers.Apple;
using allstarr.Providers.Deezer;
using allstarr.Providers.LastFm;
using allstarr.Core.Providers.Lyrics;
using allstarr.Providers.Spotify;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Providers.ListenBrainz;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Providers;

internal readonly record struct ProviderProbeOutcome(
    bool Success,
    string? ReasonCode = null,
    bool MeasuresLatency = true, bool IsNeutral = false, TimeSpan? RetryAfter = null);

/// <summary>The requests that test whether a service works; <see cref="ProviderStatusManager"/> records what they find.</summary>
internal sealed class ProviderCapabilityProbes(
    IConfiguration configuration,
    IHttpClientFactory httpClients,
    ILogger logger,
    SpotifyApiSettings spotifySettings,
    DeezerSettings deezerSettings,
    QobuzSettings qobuzSettings,
    ProviderRuntimeHealth health,
    IAppleDownloadEndpointDiscovery? appleDownloads,
    IServiceProvider? services,
    IPlatformClock clock)
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly ProviderDiagnosticSamples samples = new();
    private readonly Lazy<MusixmatchTokenProvider> musixmatchTokens = new(() =>
        new(httpClients.CreateClient(MusixmatchLyricsCapabilityAdapter.HttpClientName)));

    public async Task<ProviderProbeOutcome> RunAsync(
        string provider,
        string capability,
        ProviderCapabilityDescriptor? extensionCapability,
        Guid? providerAccountId,
        IReadOnlyDictionary<string, string>? accountSecrets,
        CancellationToken cancellationToken)
    {
        if (provider == "spicylyrics" && capability == ProviderCapabilities.Lyrics)
            return await ProbeDiagnosticAsync(provider, ProviderCapabilityKind.Lyrics, providerAccountId, cancellationToken);
        if (extensionCapability != null)
        {
            if (!extensionCapability.HasUsableImplementation) return new(false, "probe_not_available");
            if (services!.GetRequiredService<IProviderRegistry>().GetRequired(provider).UsesSignedSession &&
                await ProviderCheckSignIn.BlockedAsync(services!.GetService<IProviderCheckSessions>(), provider,
                    providerAccountId, cancellationToken) is { } blocked)
                return new(false, blocked);
            var result = await ProbeDiagnosticAsync(provider, extensionCapability.Capability, providerAccountId, cancellationToken);
            return result.ReasonCode == "sign_in_needed" ? result with { ReasonCode = ProviderCheckSignIn.NeedsSignIn } : result;
        }
        return (provider, capability) switch
        {
            ("spotify", ProviderCapabilities.Playlist) => await TestSpotifyPlaylistAsync(
                ProviderAccountSecretValues.Find(accountSecrets, "sessioncookie", "spdc", "cookie") ?? spotifySettings.SessionCookie,
                cancellationToken),
            ("spotify", ProviderCapabilities.Lyrics) => await TestSpotifyLyricsAsync(
                ProviderAccountSecretValues.Find(accountSecrets, "sessioncookie", "spdc", "cookie") ?? spotifySettings.SessionCookie, cancellationToken),
            (ProviderIds.AppleMusicKit, ProviderCapabilities.Metadata or ProviderCapabilities.Playlist) => await TestAppleMusicAsync(capability, accountSecrets, cancellationToken),
            (ProviderIds.AppleMusicKit, ProviderCapabilities.Streaming or ProviderCapabilities.Download or ProviderCapabilities.Lyrics) => new(await TestAppleDownloadAsync(capability, cancellationToken)),
            ("deezer", ProviderCapabilities.Metadata) => await TestDeezerMetadataAsync(cancellationToken),
            ("deezer", ProviderCapabilities.Playlist or ProviderCapabilities.Streaming or ProviderCapabilities.Download) => await TestDeezerAccountAsync(
                ProviderAccountSecretValues.Find(accountSecrets, "arl") ?? deezerSettings.Arl,
                capability == ProviderCapabilities.Download, cancellationToken),
            ("qobuz", ProviderCapabilities.Metadata) => await TestQobuzMetadataAsync(
                ProviderAccountSecretValues.Find(accountSecrets, "userauthtoken", "token"), ProviderAccountSecretValues.Find(accountSecrets, "userid"), cancellationToken),
            ("qobuz", ProviderCapabilities.Playlist or ProviderCapabilities.Streaming or ProviderCapabilities.Download) => await TestQobuzAccountAsync(
                ProviderAccountSecretValues.Find(accountSecrets, "userauthtoken", "token") ?? qobuzSettings.UserAuthToken,
                ProviderAccountSecretValues.Find(accountSecrets, "userid") ?? qobuzSettings.UserId,
                cancellationToken),
            ("tidal", ProviderCapabilities.Metadata) => await ProbeDiagnosticAsync(provider, ProviderCapabilityKind.Metadata, providerAccountId, cancellationToken),
            ("tidal", ProviderCapabilities.Streaming) => await ProbeDiagnosticAsync(provider, ProviderCapabilityKind.Streaming, providerAccountId, cancellationToken),
            ("lrclib", ProviderCapabilities.Lyrics) => await TestLrclibAsync(cancellationToken),
            ("lrcred" or "amll" or "zarzlrc" or "paxsenix" or "neteaselyrics" or "qqlyrics" or "kugoulyrics" or "lrcmux" or "unison" or "genius" or "lyricsplus" or "musixmatch", ProviderCapabilities.Lyrics) => await TestMetadataLyricsAsync(provider, accountSecrets, cancellationToken),
            ("lastfm", ProviderCapabilities.Scrobbling) => await TestLastFmAsync(accountSecrets, cancellationToken),
            ("listenbrainz" or "multi-scrobbler" or "koito", ProviderCapabilities.Scrobbling) => await TestListenBrainzAsync(provider, accountSecrets, cancellationToken),
            _ => new(false, "probe_not_available")
        };
    }

    private async Task<ProviderProbeOutcome> ProbeDiagnosticAsync(string provider, ProviderCapabilityKind kind,
        Guid? providerAccountId, CancellationToken cancellationToken)
    {
        var factory = services?.GetService<ProviderDiagnosticExecutionFactory>();
        var operations = services?.GetService<ProviderTryOperations>();
        if (factory == null || operations == null) return new(false, "probe_not_available");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var actor = new ProviderActorContext(ProviderActorKind.SystemJob, null, durableJobId: Guid.NewGuid());
        if (providerAccountId.HasValue)
        {
            var database = services?.GetService<IDbContextFactory<AllstarrDbContext>>();
            if (database == null) return new(false, "administrator_required");
            await using var db = await database.CreateDbContextAsync(linked.Token);
            var administrator = await db.Users.AsNoTracking().Where(item => item.Enabled && item.IsAdmin)
                .OrderBy(item => item.Id).FirstOrDefaultAsync(linked.Token);
            if (administrator == null) return new(false, "administrator_required");
            actor = new(ProviderActorKind.Administrator, administrator.Id,
                new ProviderBackendPrincipal(administrator.BackendType, administrator.BackendInstanceId, administrator.BackendPrincipalId));
        }
        var prepared = await factory.CreateAsync(actor, provider, kind, providerAccountId,
            Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.AddSeconds(30), linked.Token);
        if (prepared.Context == null) return new(false, prepared.ReasonCode);
        var outcome = await operations.ProbeAsync(prepared.Context, services!.GetRequiredService<IProviderRegistry>().GetRequired(provider), kind);
        cancellationToken.ThrowIfCancellationRequested();
        return linked.IsCancellationRequested ? new(false, "timeout")
            : new(outcome.Succeeded, outcome.ReasonCode, RetryAfter: outcome.RetryAfter);
    }

    [SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "Last.fm defines api_sig as an MD5 digest.")]
    private async Task<ProviderProbeOutcome> TestLastFmAsync(
        IReadOnlyDictionary<string, string>? secrets,
        CancellationToken cancellationToken)
    {
        var apiKey = ProviderAccountSecretValues.Find(secrets, "apikey");
        var sharedSecret = ProviderAccountSecretValues.Find(secrets, "sharedsecret");
        var sessionKey = ProviderAccountSecretValues.Find(secrets, "sessionkey");
        if (!ProviderAccountSecretValues.IsConfigured(apiKey) || !ProviderAccountSecretValues.IsConfigured(sharedSecret) || !ProviderAccountSecretValues.IsConfigured(sessionKey))
        {
            return new(false);
        }

        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["api_key"] = apiKey!,
            ["method"] = "user.getInfo",
            ["sk"] = sessionKey!
        };
        var signatureText = string.Concat(parameters.Select(item => item.Key + item.Value)) + sharedSecret;
        parameters["api_sig"] = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(signatureText)));
        parameters["format"] = "json";
        using var client = httpClients.CreateClient("LastFm");
        using var response = await SendWithProbeTimeoutAsync(
            client,
            new HttpRequestMessage(HttpMethod.Post, "https://ws.audioscrobbler.com/2.0/")
            {
                Content = new FormUrlEncodedContent(parameters)
            },
            cancellationToken);
        if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests) return new(false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var readAccess = services?.GetService<LastFmReadAccess>();
        // A key without Last.fm Pro is refused this read, but scrobbling with it still works: not a failure.
        if (LastFmReadAccess.IsProRequired(document.RootElement))
        {
            readAccess?.Refused(apiKey!);
            return new(false, ProviderError.LastFmProRequiredCode, IsNeutral: true);
        }
        if (document.RootElement.TryGetProperty("error", out var error) && error.TryGetInt32(out var code))
            return new(false, code is 4 or 9 or 14 ? "account-needs-reauthentication" : "probe_failed");
        if (response.IsSuccessStatusCode && readAccess?.IsRefused(apiKey!) == true)
            return new(false, ProviderError.LastFmProRequiredCode, IsNeutral: true);
        return new(response.IsSuccessStatusCode);
    }

    private async Task<ProviderProbeOutcome> TestListenBrainzAsync(
        string provider,
        IReadOnlyDictionary<string, string>? secrets,
        CancellationToken cancellationToken)
    {
        var token = ProviderAccountSecretValues.Find(secrets, "token", "usertoken");
        if (!ProviderAccountSecretValues.IsConfigured(token))
        {
            return new(false);
        }

        var baseUri = ListenBrainzServiceEndpoint.FromSecret(secrets, provider);
        using var client = httpClients.CreateClient("LastFm");
        using var request = new HttpRequestMessage(HttpMethod.Get,
            ListenBrainzServiceEndpoint.Route(baseUri, "validate-token"));
        request.Headers.Authorization = new("Token", token);
        using var response = await SendWithProbeTimeoutAsync(client, request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new(false, "account-needs-reauthentication");
        if (!response.IsSuccessStatusCode)
        {
            return new(false);
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.TryGetProperty("valid", out var valid)
            ? new(valid.ValueKind == JsonValueKind.True, valid.ValueKind == JsonValueKind.False ? "account-needs-reauthentication" : null)
            : new(false);
    }

    private async Task<ProviderProbeOutcome> TestMetadataLyricsAsync(string provider,
        IReadOnlyDictionary<string, string>? secrets, CancellationToken cancellationToken)
    {
        var result = await samples.CheckAsync($"{provider}:lyrics",
            ProviderDiagnosticSamples.Recordings(provider), async (sample, token) =>
            {
                var outcome = await TestMetadataLyricsSampleAsync(provider, secrets, sample, token);
                return new ProviderSampleCheck(outcome.Success, outcome.ReasonCode,
                    outcome.ReasonCode is "sample-unavailable" or "not-found");
            }, ct => DiscoverLyricsSamplesAsync(provider, ct), cancellationToken,
            timeoutReason: "timeout",
            attemptTimeout: provider == "genius" ? MetadataLyricsCapabilityAdapter.OverallLookupBudget : null);
        // Genius has the lyrics of every well-known song, so finding none of them means the public service that reads it is broken.
        if (provider == "genius" && result.SampleUnavailable) return new(false, "service_unavailable");
        // A lyrics service that asks the check to slow down was not tested; that is no failure of the service.
        return new(result.Success, result.ReasonCode, IsNeutral: result.SampleUnavailable || result.ReasonCode == "rate-limited");
    }

    private async IAsyncEnumerable<ProviderDiagnosticSample> DiscoverLyricsSamplesAsync(string provider,
        [EnumeratorCancellation] CancellationToken token)
    {
        var selector = services?.GetService<ProviderCtsTrackSelector>();
        var recordings = selector == null ? [] : await selector.SelectRecordingSamplesAsync(token);
        foreach (var recording in recordings.Take(8))
            yield return new(recording.Title, string.Join(", ", recording.ArtistNames), recording.Isrc,
                (int?)(recording.DurationMilliseconds / 1000) ?? 200,
                recording.ProviderIds.TryGetValue(provider, out var id) ? id : null);
        if (provider != "lrclib") yield break;
        using var client = httpClients.CreateClient();
        foreach (var query in ProviderDiagnosticSamples.DiscoveryQueries(provider).Take(4))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://lrclib.net/api/search?q={Uri.EscapeDataString(query)}");
            using var response = await SendWithProbeTimeoutAsync(client, request, token);
            if (!response.IsSuccessStatusCode) continue;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            if (document.RootElement.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in document.RootElement.EnumerateArray().Take(2))
                if (item.TryGetProperty("trackName", out var title) && title.ValueKind == JsonValueKind.String &&
                    item.TryGetProperty("artistName", out var artist) && artist.ValueKind == JsonValueKind.String)
                    yield return new(title.GetString()!, artist.GetString()!, null,
                        item.TryGetProperty("duration", out var duration) && duration.TryGetDouble(out var seconds) &&
                        double.IsFinite(seconds) && seconds is > 0 and < 86400 ? (int)seconds : 200);
        }
    }

    private async Task<ProviderProbeOutcome> TestMetadataLyricsSampleAsync(string provider,
        IReadOnlyDictionary<string, string>? secrets, ProviderDiagnosticSample sample, CancellationToken cancellationToken)
    {
        var probeTimeout = provider == "genius" ? MetadataLyricsCapabilityAdapter.OverallLookupBudget : ProbeTimeout;
        var solver = provider == "lyricsplus" ? services?.GetService<CloudflareChallengeSolver>() : null;
        if (solver != null && await solver.ConfiguredTimeoutAsync(cancellationToken) is { } solveTimeout)
            probeTimeout += solveTimeout;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(probeTimeout);
        var request = new ProviderLyricsRequest(Guid.NewGuid(), new(provider, ProviderResourceKind.Track, "connection-probe"),
            availabilityOnly: true, trackTitle: sample.Title, artistNames: [sample.Artist], durationSeconds: sample.DurationSeconds,
            isrc: sample.Isrc);
        ProviderOutcome<ProviderLyricsResult> result;
        if (provider == "musixmatch")
        {
            var adapter = services?.GetService<MusixmatchLyricsCapabilityAdapter>();
            if (secrets == null && adapter != null)
                result = await adapter.ReadAutomaticLyricsAsync(request, timeout.Token);
            else
            {
                using var client = httpClients.CreateClient(MusixmatchLyricsCapabilityAdapter.HttpClientName);
                if (secrets == null)
                    result = await MusixmatchLyricsCapabilityAdapter.ReadAutomaticLyricsAsync(
                        client, musixmatchTokens.Value, request, timeout.Token, logger);
                else if (MusixmatchCredential.TryRead(JsonSerializer.SerializeToUtf8Bytes(secrets), out var credential))
                    result = await MusixmatchLyricsCapabilityAdapter.ReadLyricsFromCredentialAsync(
                        client, credential, request, timeout.Token, logger);
                else return new(false, "account_needs_configuration");
            }
        }
        else
        {
            using var client = httpClients.CreateClient(LyricsClientName(provider));
            var adapter = LyricsAdapter(provider, client, solver);
            var context = new ProviderExecutionContext(new(ProviderActorKind.PublicRead, null), provider, null,
                new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true), ProviderExplicitContentPolicy.Allow,
                    true, true, false, [provider]), "connection-probe", "connection-probe", clock.UtcNow.Add(probeTimeout), timeout.Token);
            result = await adapter.FetchLyricsAsync(context, request);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result.IsSuccess
            ? new(result.RequireValue().Availability == ProviderLyricsAvailabilityState.Available,
                result.RequireValue().Availability == ProviderLyricsAvailabilityState.Available ? null : "sample-unavailable")
            : new(false, ProviderDiagnosticSamples.FromError(result.Error!).ReasonCode);
    }

    private static string LyricsClientName(string provider) => provider switch
    {
        "amll" => AmllLyricsCapabilityAdapter.HttpClientName,
        "zarzlrc" => ZarzLrcLyricsCapabilityAdapter.HttpClientName,
        "paxsenix" => PaxsenixLyricsCapabilityAdapter.HttpClientName,
        "neteaselyrics" => NetEaseWordLyricsCapabilityAdapter.HttpClientName,
        "qqlyrics" => QqWordLyricsCapabilityAdapter.HttpClientName,
        "kugoulyrics" => KugouWordLyricsCapabilityAdapter.HttpClientName,
        "lrcmux" => LrcMuxLyricsCapabilityAdapter.HttpClientName,
        "lrcred" => LrcRedCapabilityAdapter.HttpClientName,
        "unison" => UnisonCapabilityAdapter.HttpClientName,
        "genius" => GeniusCapabilityAdapter.HttpClientName,
        _ => LyricsPlusCapabilityAdapter.HttpClientName
    };

    // lrcred and unison are always built without a cache here: a stored answer would hide an outage.
    private IProviderLyricsCapability LyricsAdapter(string provider, HttpClient client, CloudflareChallengeSolver? solver) => provider switch
    {
        "amll" => services?.GetService<AmllLyricsCapabilityAdapter>() ?? new(client, null),
        "zarzlrc" => services?.GetService<ZarzLrcLyricsCapabilityAdapter>() ?? new(client, null),
        "paxsenix" => services?.GetService<PaxsenixLyricsCapabilityAdapter>() ?? new(client, null),
        "neteaselyrics" => services?.GetService<NetEaseWordLyricsCapabilityAdapter>() ?? new(client, null),
        "qqlyrics" => services?.GetService<QqWordLyricsCapabilityAdapter>() ?? new(client, null),
        "kugoulyrics" => services?.GetService<KugouWordLyricsCapabilityAdapter>() ?? new(client, null),
        "lrcmux" => services?.GetService<LrcMuxLyricsCapabilityAdapter>() ?? new(client, null),
        "lrcred" => new LrcRedCapabilityAdapter(client, null),
        "unison" => new UnisonCapabilityAdapter(client, null),
        "genius" => services?.GetService<GeniusCapabilityAdapter>() ?? new(client, null),
        _ => services?.GetService<LyricsPlusCapabilityAdapter>() ?? new(client, null,
            async token => services?.GetService<IDurableRuntimeSettings>() is { } settings
                ? (string)(await settings.GetAsync("LyricsPlus:BaseUrl", token)).Value
                : configuration["LyricsPlus:BaseUrl"] ?? string.Empty, solver: solver)
    };

    private async Task<ProviderProbeOutcome> TestLrclibAsync(CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient();
        var result = await samples.CheckAsync("lrclib:lyrics",
            ProviderDiagnosticSamples.Recordings("lrclib"), async (sample, token) =>
            {
                var url = $"https://lrclib.net/api/get?artist_name={Uri.EscapeDataString(sample.Artist)}&track_name={Uri.EscapeDataString(sample.Title)}&duration={sample.DurationSeconds}";
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await SendWithProbeTimeoutAsync(client, request, token);
                var check = HttpSampleCheck(response);
                if (!check.Success) return check;
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                var root = document.RootElement;
                return root.TryGetProperty("plainLyrics", out var plain) && plain.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(plain.GetString()) ||
                    root.TryGetProperty("syncedLyrics", out var synced) && synced.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(synced.GetString()) ||
                    root.TryGetProperty("instrumental", out var instrumental) && instrumental.ValueKind == JsonValueKind.True
                    ? new(true) : ProviderSampleCheck.Missing;
            }, ct => DiscoverLyricsSamplesAsync("lrclib", ct), cancellationToken);
        return new(result.Success, result.ReasonCode, IsNeutral: result.SampleUnavailable);
    }

    private static ProviderSampleCheck HttpSampleCheck(HttpResponseMessage response) => response.StatusCode switch
    {
        HttpStatusCode.NotFound or HttpStatusCode.Gone => ProviderSampleCheck.Missing,
        HttpStatusCode.TooManyRequests => new(false, "rate-limited"),
        HttpStatusCode.Unauthorized => new(false, "authentication-required"),
        HttpStatusCode.Forbidden => new(false, "access-denied"),
        _ => response.IsSuccessStatusCode ? new(true) : new(false, "service_unavailable")
    };

    private async Task<ProviderProbeOutcome> TestSpotifyPlaylistAsync(
        string? sessionCookie,
        CancellationToken cancellationToken)
    {
        sessionCookie = SpotifySessionCookie.Normalize(sessionCookie);
        if (sessionCookie == null)
        {
            return new(false, "account_needs_configuration");
        }
        using var client = httpClients.CreateClient(SpotifyPlaylistCapabilityAdapter.HttpClientName);
        var result = await SpotifyWebTokenExchange.ExchangeAsync(client, sessionCookie, cancellationToken);
        return new(result.Success, SpotifySignInReason(result.ReasonCode));
    }

    private async Task<ProviderProbeOutcome> TestSpotifyLyricsAsync(string? cookie, CancellationToken cancellationToken)
    {
        cookie = SpotifySessionCookie.Normalize(cookie);
        if (cookie == null) return new(false, "account_needs_configuration");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        using var client = httpClients.CreateClient(SpotifyPlaylistCapabilityAdapter.HttpClientName);
        var token = await SpotifyWebTokenExchange.ExchangeAsync(
            client, cookie, timeout.Token, spotifySettings);
        if (!token.Success) return new(false, SpotifySignInReason(token.ReasonCode));
        var result = await samples.CheckAsync("spotify:lyrics", ProviderDiagnosticSamples.Recordings("spotify"),
            async (sample, ct) =>
            {
                var lyrics = await SpotifyLyricsCapabilityAdapter.ReadLyricsFromTokenAsync(
                    client, token.AccessToken!, new ProviderLyricsRequest(Guid.NewGuid(),
                        new("spotify", ProviderResourceKind.Track, sample.TrackId ?? "connection-probe"), availabilityOnly: true,
                        trackTitle: sample.Title, artistNames: [sample.Artist], isrc: sample.Isrc), ct);
                return !lyrics.IsSuccess ? ProviderDiagnosticSamples.FromError(lyrics.Error!) :
                    lyrics.RequireValue().Availability == ProviderLyricsAvailabilityState.Available ? new(true) : ProviderSampleCheck.Missing;
            }, ct => DiscoverSpotifyLyricsSamplesAsync(client, token.AccessToken!, ct), cancellationToken);
        return new(result.Success, result.ReasonCode, IsNeutral: result.SampleUnavailable);
    }

    private static string? SpotifySignInReason(string? reason) =>
        reason is "provider_unauthorized" or "expired_session" or "anonymous_session" ? "account-needs-reauthentication" : reason;

    private async IAsyncEnumerable<ProviderDiagnosticSample> DiscoverSpotifyLyricsSamplesAsync(HttpClient client, string accessToken,
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var sample in DiscoverLyricsSamplesAsync("spotify", token))
            if (sample.TrackId != null) yield return sample;
        foreach (var query in ProviderDiagnosticSamples.DiscoveryQueries("spotify").Take(4))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.spotify.com/v1/search?type=track&limit=2&q={Uri.EscapeDataString(query)}");
            request.Headers.Authorization = new("Bearer", accessToken);
            using var response = await SendWithProbeTimeoutAsync(client, request, token);
            if (!response.IsSuccessStatusCode) continue;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            if (!document.RootElement.TryGetProperty("tracks", out var tracks) ||
                !tracks.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in items.EnumerateArray().Take(2))
            {
                if (!item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) continue;
                yield return new(name.GetString()!, query, null, 200, id.GetString());
            }
        }
    }

    private async Task<ProviderProbeOutcome> TestAppleMusicAsync(string capability,
        IReadOnlyDictionary<string, string>? accountSecrets, CancellationToken cancellationToken)
    {
        var client = services?.GetService<AppleMusicClient>();
        if (client == null) return new(false, "probe_not_available");
        var token = ProviderAccountSecretValues.Find(accountSecrets, "musicusertoken", "mediausertoken");
        var configuredStorefront = ProviderAccountSecretValues.Find(accountSecrets, "storefront") ?? AppleMusicCredential.DefaultStorefront;
        var credential = token == null ? null : AppleMusicCredential.Read(JsonSerializer.SerializeToUtf8Bytes(new { MusicUserToken = token, Storefront = configuredStorefront }));
        if (accountSecrets != null && credential == null) return new(false, "missing_provider_account_secret");
        var storefront = credential?.Storefront ?? AppleMusicCredential.NormalizeStorefront(configuredStorefront) ??
                         AppleMusicCredential.DefaultStorefront;
        var personal = capability == ProviderCapabilities.Playlist && credential != null;
        var types = capability == ProviderCapabilities.Playlist ? "playlists" : "songs";
        try
        {
            var response = await client.SendAsync(personal ? credential : null,
                personal ? "v1/me/library/playlists?limit=1" : $"v1/catalog/{storefront}/search?term=music&types={types}&limit=1",
                cancellationToken);
            return new(response.Outcome.IsSuccess, response.Error?.Code);
        }
        catch (AppleWebTokenUnavailableException) { return new(false, "apple-web-token-unavailable"); }
    }

    private async Task<bool> TestAppleDownloadAsync(string capability, CancellationToken cancellationToken)
    {
        if (appleDownloads == null) return false;
        var snapshot = await appleDownloads.DiscoverAsync(cancellationToken);
        health.AppleDownloadSnapshot = snapshot;
        return snapshot.State == AppleDownloadEndpointState.Available &&
               snapshot.Capability(capability).State == AppleDownloadCapabilityState.Available;
    }

    private async Task<ProviderProbeOutcome> TestDeezerMetadataAsync(CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient();
        var result = await samples.CheckAsync("deezer:metadata", ProviderDiagnosticSamples.Recordings("deezer"),
            async (sample, token) =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"https://api.deezer.com/search?q={Uri.EscapeDataString(sample.Query)}&limit=1");
                using var response = await SendWithProbeTimeoutAsync(client, request, token);
                var check = HttpSampleCheck(response);
                if (!check.Success) return check;
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                return document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array &&
                    data.EnumerateArray().Any(item => item.TryGetProperty("id", out _)) ? new(true) : ProviderSampleCheck.Missing;
            }, token => DiscoverQueriesAsync("deezer", token), cancellationToken);
        return new(result.Success, result.ReasonCode, IsNeutral: result.SampleUnavailable);
    }

    private static async IAsyncEnumerable<ProviderDiagnosticSample> DiscoverQueriesAsync(string provider,
        [EnumeratorCancellation] CancellationToken token)
    {
        await Task.CompletedTask;
        foreach (var query in ProviderDiagnosticSamples.DiscoveryQueries(provider))
        {
            token.ThrowIfCancellationRequested();
            yield return new(query, "", null, 200);
        }
    }

    private async Task<ProviderProbeOutcome> TestDeezerAccountAsync(string? arl, bool download, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var result = await TestDeezerAccountOnceAsync(arl, download, cancellationToken);
                if (result.Success || attempt > 0 ||
                    result.ReasonCode is "account-needs-reauthentication" or ProviderError.AccountLowerQualityCode) return result;
            }
            catch (HttpRequestException) when (attempt == 0 && !cancellationToken.IsCancellationRequested) { }
            catch (OperationCanceledException) when (attempt == 0 && !cancellationToken.IsCancellationRequested) { }
            catch (JsonException) when (attempt == 0 && !cancellationToken.IsCancellationRequested) { }
            await Task.Delay(TimeSpan.FromSeconds(1), services?.GetService<TimeProvider>() ?? TimeProvider.System, cancellationToken);
        }
    }

    private async Task<ProviderProbeOutcome> TestDeezerAccountOnceAsync(
        string? arl,
        bool download,
        CancellationToken cancellationToken)
    {
        using var client = httpClients.CreateClient("DeezerApi");
        using var request = new HttpRequestMessage(HttpMethod.Post,
            "https://www.deezer.com/ajax/gw-light.php?method=deezer.getUserData&input=3&api_version=1.0&api_token=null");
        request.Headers.Add("Cookie", $"arl={arl}");
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        using var response = await SendWithProbeTimeoutAsync(client, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new(false, response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? "account-needs-reauthentication" : "probe_failed");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.TryGetProperty("results", out var results) &&
            results.TryGetProperty("USER", out var user) &&
            user.TryGetProperty("USER_ID", out var userId))
        {
            var id = userId.ValueKind switch
            {
                JsonValueKind.Number when userId.TryGetInt64(out var numericId) => (long?)numericId,
                JsonValueKind.String when long.TryParse(userId.GetString(), out var stringId) => stringId,
                _ => null
            };
            if (download && id > 0 && user.TryGetProperty("OPTIONS", out var options) && options.ValueKind == JsonValueKind.Object &&
                DeezerMediaClient.AccountDowngrade(ProviderAudioQuality.Any, deezerSettings.Quality, options) is { } downgrade)
                return new(false, downgrade.Code);
            return new(id > 0, id == 0 ? "account-needs-reauthentication" : null);
        }

        return new(false);
    }

    private async Task<ProviderProbeOutcome> TestQobuzMetadataAsync(string? userAuthToken, string? userId, CancellationToken cancellationToken)
    {
        var authentication = await TestQobuzAccountAsync(userAuthToken, userId, cancellationToken);
        if (!authentication.Success) return authentication;
        const string appId = "798273057";
        using var client = httpClients.CreateClient("QobuzApi");
        var result = await samples.CheckAsync("qobuz:metadata", ProviderDiagnosticSamples.Recordings("qobuz"),
            async (sample, token) =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"https://www.qobuz.com/api.json/0.2/track/search?query={Uri.EscapeDataString(sample.Query)}&limit=1&app_id={appId}");
                request.Headers.Add("X-App-Id", appId);
                request.Headers.Add("X-User-Auth-Token", userAuthToken);
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:83.0) Gecko/20100101 Firefox/83.0");
                using var response = await SendWithProbeTimeoutAsync(client, request, token);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    return new ProviderSampleCheck(false, "account-needs-reauthentication");
                var check = HttpSampleCheck(response);
                if (!check.Success) return check;
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                return document.RootElement.TryGetProperty("tracks", out var tracks) &&
                    tracks.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array && items.GetArrayLength() > 0
                    ? new(true) : ProviderSampleCheck.Missing;
            }, token => DiscoverQueriesAsync("qobuz", token), cancellationToken);
        return new(result.Success, result.ReasonCode, IsNeutral: result.SampleUnavailable);
    }

    private async Task<ProviderProbeOutcome> TestQobuzAccountAsync(
        string? userAuthToken,
        string? userId,
        CancellationToken cancellationToken)
    {
        const string appId = "798273057";
        var apiUrl = $"https://www.qobuz.com/api.json/0.2/favorite/getUserFavorites?user_id={Uri.EscapeDataString(userId!)}&app_id={appId}";

        using var client = httpClients.CreateClient("QobuzApi");
        using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
        request.Headers.Add("X-App-Id", appId);
        request.Headers.Add("X-User-Auth-Token", userAuthToken);
        request.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:83.0) Gecko/20100101 Firefox/83.0");

        using var response = await SendWithProbeTimeoutAsync(client, request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return new(false, "account-needs-reauthentication");
        if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests) return new(false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (document.RootElement.TryGetProperty("status", out var status) && status.GetString() == "error")
        {
            var message = document.RootElement.TryGetProperty("message", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()!.Replace("_", " ", StringComparison.Ordinal) : "";
            return new(false, message.Contains("token", StringComparison.OrdinalIgnoreCase) &&
                (message.Contains("invalid", StringComparison.OrdinalIgnoreCase) || message.Contains("expired", StringComparison.OrdinalIgnoreCase))
                ? "account-needs-reauthentication" : "probe_failed");
        }
        return new(response.IsSuccessStatusCode);
    }

    private static async Task<HttpResponseMessage> SendWithProbeTimeoutAsync(
        HttpClient client,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        return await client.SendAsync(request, timeout.Token);
    }
}
