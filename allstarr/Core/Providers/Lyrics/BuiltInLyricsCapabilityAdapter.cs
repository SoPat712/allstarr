using allstarr.Providers.Lrclib;
using allstarr.Core.Caching;
using System.Security.Cryptography;
using System.Text;
using allstarr.Providers.Contracts;
using allstarr.Providers.Spotify;
using allstarr.Core.Settings;
using allstarr.Models.Lyrics;
using allstarr.Models.Settings;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Providers.Lyrics;

internal sealed class BuiltInLyricsCapabilityAdapter(
    string providerId,
    Func<ProviderLyricsRequest, LyricsCompletionMode, CancellationToken, Task<LyricsInfo?>> fetch,
    bool requiresArtist = false)
    : IProviderLyricsCapability, IInternalLyricsCapability
{
    public string ProviderId { get; } = ProviderContractValidation.ProviderId(providerId, nameof(providerId));
    public ProviderCapabilityKind Capability => ProviderCapabilityKind.Lyrics;

    internal LyricsSpeculationMode Speculation { get; init; } = LyricsSpeculationMode.ForegroundOnly;
    ValueTask<LyricsSourceSnapshot> IInternalLyricsCapability.CaptureSourceAsync(CancellationToken token) =>
        ValueTask.FromResult(LyricsAwait.Static(ProviderId, Speculation));
    Task<ProviderOutcome<ProviderLyricsResult>> IInternalLyricsCapability.FetchAsync(ProviderExecutionContext context,
        ProviderLyricsRequest request, LyricsExecution execution) => FetchCoreAsync(context, request, execution.Completion);
    public Task<ProviderOutcome<ProviderLyricsResult>> FetchLyricsAsync(ProviderExecutionContext context, ProviderLyricsRequest request) =>
        FetchCoreAsync(context, request, LyricsCompletionMode.RequestBound);
    private async Task<ProviderOutcome<ProviderLyricsResult>> FetchCoreAsync(ProviderExecutionContext context,
        ProviderLyricsRequest request, LyricsCompletionMode completion)
    {
        try
        {
            context.RequireResourceOwner(request.ProviderTrackId, ProviderResourceKind.Track);
            if (context.ProviderId != ProviderId || !context.Policy.AllowsProvider(ProviderId))
                return Failure(ProviderErrorKind.Forbidden);
            context.CancellationToken.ThrowIfCancellationRequested();

            if (requiresArtist && request.ArtistNames.Count == 0 &&
                (!string.IsNullOrWhiteSpace(request.TrackTitle) || !string.IsNullOrWhiteSpace(request.Isrc)))
                return ProviderOutcome<ProviderLyricsResult>.Failure(ProviderError.LyricsArtistRequired());

            var lyrics = await fetch(request, completion, context.CancellationToken);
            context.CancellationToken.ThrowIfCancellationRequested();
            if (lyrics == null)
                return ProviderOutcome<ProviderLyricsResult>.Success(new(ProviderLyricsAvailabilityState.Unavailable, ProviderId));

            return ProviderOutcome<ProviderLyricsResult>.Success(MapLyrics(lyrics, request) with
            {
                Versions = lyrics.Versions?.Select(version => MapLyrics(version, request)).ToArray()
            });
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            return Failure(ProviderErrorKind.Canceled);
        }
        catch
        {
            return Failure(ProviderErrorKind.TransientFailure);
        }
    }

    private ProviderLyricsResult MapLyrics(LyricsInfo lyrics, ProviderLyricsRequest request)
    {
        var (format, content) = SelectContent(lyrics, request.PreferredFormat);
        if (string.IsNullOrWhiteSpace(content))
            return new(ProviderLyricsAvailabilityState.Unavailable, ProviderId) { Metadata = lyrics.Metadata };

        var revision = lyrics.Revision ?? "sha256:" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
        return new(
            ProviderLyricsAvailabilityState.Available,
            lyrics.Source ?? ProviderId,
            request.AvailabilityOnly ? null : format,
            request.AvailabilityOnly ? null : content,
            revision,
            request.AvailabilityOnly || format == ProviderLyricsFormat.PlainText ? null : lyrics.TimedLines,
            request.AvailabilityOnly ? null : lyrics.Attribution)
        {
            Metadata = lyrics.Metadata
        };
    }

    private static (ProviderLyricsFormat Format, string? Content) SelectContent(
        LyricsInfo lyrics,
        ProviderLyricsFormat? preferred) =>
        preferred == ProviderLyricsFormat.PlainText && !string.IsNullOrWhiteSpace(lyrics.PlainLyrics)
            ? (ProviderLyricsFormat.PlainText, lyrics.PlainLyrics)
            : !string.IsNullOrWhiteSpace(lyrics.SyncedLyrics)
                ? (ProviderLyricsFormat.LineTimed, lyrics.SyncedLyrics)
                : (ProviderLyricsFormat.PlainText, lyrics.PlainLyrics);

    private static ProviderOutcome<ProviderLyricsResult> Failure(ProviderErrorKind kind) =>
        ProviderOutcome<ProviderLyricsResult>.Failure(new(kind));
}

public static class BuiltInLyricsCapabilityRegistration
{
    public static IServiceCollection AddBuiltInLyricsCapabilities(this IServiceCollection services)
    {
        services.AddPublicLyrics("lrcred", "lrc.red", "Public ISRC and metadata lookup with word-synced TTML.",
            LrcRedCapabilityAdapter.HttpClientName, (_, http, cache, ttl) => new LrcRedCapabilityAdapter(http, cache, ttl), logRequests: true);
        services.AddPublicLyrics("unison", "Unison", "Lyrics from Unison (https://unison.boidu.dev)",
            UnisonCapabilityAdapter.HttpClientName, (_, http, cache, ttl) => new UnisonCapabilityAdapter(http, cache, ttl), logRequests: true);
        services.AddLyricsPlus();
        services.AddLyricsClient(SpicyLyricsCapabilityAdapter.HttpClientName, ownTimeout: true);
        services.AddSingleton(provider => new SpicyLyricsCapabilityAdapter(
            Client(provider, SpicyLyricsCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IProviderAccountSecretAccessor>(),
            provider.GetRequiredService<IApplicationCache>(),
            LyricsTtl(provider)));
        services.AddSingleton<SpicyLyricsHealthCapabilityAdapter>();
        services.AddSingleton<ProviderRegistration>(provider => SpicyLyricsCapabilityAdapter.CreateRegistration(
            provider.GetRequiredService<SpicyLyricsCapabilityAdapter>()));
        services.AddLyricsClient(MusixmatchLyricsCapabilityAdapter.HttpClientName);
        services.AddSingleton(provider => new MusixmatchLyricsCapabilityAdapter(
            Client(provider, MusixmatchLyricsCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IProviderAccountSecretAccessor>(),
            provider.GetRequiredService<IApplicationCache>(),
            provider.GetRequiredService<ILogger<MusixmatchLyricsCapabilityAdapter>>(), provider.GetService<IHostApplicationLifetime>()));
        services.AddSingleton<ProviderRegistration>(provider => MusixmatchLyricsCapabilityAdapter.CreateRegistration(
            provider.GetRequiredService<MusixmatchLyricsCapabilityAdapter>()));
        services.AddSingleton<ProviderRegistration>(provider => CreateRegistration(
            "lrclib",
            "LRCLib",
            CreateLrclib(provider.GetRequiredService<LrclibService>())));
        services.AddPublicLyrics("genius", "Genius", "Public plain lyrics through the Genius worker; no account required.",
            GeniusCapabilityAdapter.HttpClientName, (provider, http, cache, ttl) => new GeniusCapabilityAdapter(http, cache, ttl,
                provider.GetRequiredService<ILogger<GeniusCapabilityAdapter>>()));
        services.AddPublicLyrics("amll", "AMLL TTML DB", "Community word-synced TTML from https://github.com/amll-dev/amll-ttml-db.",
            AmllLyricsCapabilityAdapter.HttpClientName, (_, http, cache, ttl) => new AmllLyricsCapabilityAdapter(http, cache, ttl));
        services.AddPublicLyrics("zarzlrc", "Zarz-LRC",
            "Apple Music word-synced lyrics from https://api.zarz.moe; the song is found through the public iTunes Search API.",
            ZarzLrcLyricsCapabilityAdapter.HttpClientName, (_, http, cache, ttl) => new ZarzLrcLyricsCapabilityAdapter(http, cache, ttl));
        services.AddPublicLyrics("paxsenix", "Paxsenix",
            "Apple Music word-synced lyrics from https://lyrics.paxsenix.org; the song is found through the public iTunes Search API.",
            PaxsenixLyricsCapabilityAdapter.HttpClientName, (_, http, cache, ttl) => new PaxsenixLyricsCapabilityAdapter(http, cache, ttl));
        services.AddPublicLyrics("neteaselyrics", "NetEase Lyrics", "Public NetEase word-synced YRC lyrics.",
            NetEaseWordLyricsCapabilityAdapter.HttpClientName, (_, http, cache, ttl) => new NetEaseWordLyricsCapabilityAdapter(http, cache, ttl));
        services.AddPublicLyrics("qqlyrics", "QQ Music Lyrics", "Public QQ Music word-synced QRC lyrics.",
            QqWordLyricsCapabilityAdapter.HttpClientName, (_, http, cache, ttl) => new QqWordLyricsCapabilityAdapter(http, cache, ttl));
        services.AddPublicLyrics("kugoulyrics", "Kugou Lyrics", "Public Kugou word-synced KRC lyrics.",
            KugouWordLyricsCapabilityAdapter.HttpClientName, (_, http, cache, ttl) => new KugouWordLyricsCapabilityAdapter(http, cache, ttl));
        services.AddPublicLyrics("lrcmux", "LRCMux", "Public lyrics with word timing from LRCMux.",
            LrcMuxLyricsCapabilityAdapter.HttpClientName, (_, http, cache, ttl) => new LrcMuxLyricsCapabilityAdapter(http, cache, ttl));
        return services;
    }

    private static void AddLyricsPlus(this IServiceCollection services)
    {
        services.AddLyricsClient(CloudflareChallengeSolver.HttpClientName, ownTimeout: true);
        services.AddSingleton(provider => new CloudflareChallengeSolver(
            Client(provider, CloudflareChallengeSolver.HttpClientName),
            token => CloudflareChallengeSolver.ReadOptionsAsync(provider.GetRequiredService<IDurableRuntimeSettings>(), token),
            logger: provider.GetRequiredService<ILogger<CloudflareChallengeSolver>>())
        {
            ConfigurationReader = token => CloudflareChallengeSolver.ReadConfigurationAsync(provider.GetRequiredService<IDurableRuntimeSettings>(), token),
            AdmissionTtl = TimeSpan.FromSeconds((provider.GetService<allstarr.Core.Health.ProviderHealthOptions>()?.SampleTtlSeconds ?? 300))
        });
        services.AddLyricsClient(LyricsPlusCapabilityAdapter.HttpClientName, ownTimeout: true)
            .AddHttpMessageHandler(provider => new CloudflareChallengeHandler(provider.GetRequiredService<CloudflareChallengeSolver>(), ["lyricsplus.binimum.org"]));
        services.AddSingleton(provider => new LyricsPlusCapabilityAdapter(
            Client(provider, LyricsPlusCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            async token => (string)(await provider.GetRequiredService<IDurableRuntimeSettings>().GetAsync("LyricsPlus:BaseUrl", token)).Value,
            LyricsTtl(provider),
            provider.GetRequiredService<CloudflareChallengeSolver>())
        {
            EndpointReader = token => LyricsPlusCapabilityAdapter.ReadEndpointAsync(provider.GetRequiredService<IDurableRuntimeSettings>(), token)
        });
        services.AddSingleton<ProviderRegistration>(provider => new ProviderRegistration(
            new ProviderDescriptor("lyricsplus", "LyricsPlus", "Public lyrics with instance fallback or a self-hosted endpoint.",
                ProviderOrigin.BuiltIn, "1", "lyricsplus-v2",
                [new(ProviderCapabilityKind.Lyrics, ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.None, "1", ["fetchLyrics"])],
                new ProviderPermissionDescriptor()), [provider.GetRequiredService<LyricsPlusCapabilityAdapter>()]));
    }

    private static void AddPublicLyrics<TAdapter>(this IServiceCollection services, string id, string name, string description, string clientName,
        Func<IServiceProvider, HttpClient, IApplicationCache, Func<TimeSpan>, TAdapter> create, bool logRequests = false)
        where TAdapter : class, IProviderLyricsCapability
    {
        services.AddLyricsClient(clientName, logRequests: logRequests);
        services.AddSingleton(provider => create(provider, Client(provider, clientName),
            provider.GetRequiredService<IApplicationCache>(), LyricsTtl(provider)));
        services.AddSingleton<ProviderRegistration>(provider => PublicRegistration(id, name, description, provider.GetRequiredService<TAdapter>()));
    }

    private static IHttpClientBuilder AddLyricsClient(this IServiceCollection services, string name, bool ownTimeout = false, bool logRequests = false)
    {
        var client = services.AddHttpClient(name, http => { if (ownTimeout) http.Timeout = Timeout.InfiniteTimeSpan; })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        return logRequests ? client : client.RemoveAllLoggers();
    }

    private static HttpClient Client(IServiceProvider provider, string name) =>
        provider.GetRequiredService<IHttpClientFactory>().CreateClient(name);

    private static Func<TimeSpan> LyricsTtl(IServiceProvider provider) =>
        () => provider.GetRequiredService<IOptions<CacheSettings>>().Value.LyricsTTL;

    private static ProviderRegistration PublicRegistration(string id, string name, string description, IProviderLyricsCapability adapter) => new(
        new ProviderDescriptor(id, name, description, ProviderOrigin.BuiltIn, "1", "ttml-lyrics-v1",
            [new(ProviderCapabilityKind.Lyrics, ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.None, "1", ["fetchLyrics"])],
            new ProviderPermissionDescriptor()), [adapter]);

    internal static BuiltInLyricsCapabilityAdapter CreateLrclib(LrclibService service) => new(
        "lrclib",
        async (request, completion, token) =>
        {
            var lyrics = await service.GetLyricsAsync(request.TrackTitle ?? string.Empty, request.ArtistNames.ToArray(),
                request.AlbumTitle ?? string.Empty, request.DurationSeconds ?? 0, completion, token);
            if (lyrics != null) lyrics.Source ??= "lrclib";
            return lyrics;
        }, requiresArtist: true)
    {
        Speculation = LyricsSpeculationMode.Unrestricted
    };

    internal static ProviderRegistration CreateRegistration(
        string id,
        string name,
        BuiltInLyricsCapabilityAdapter adapter) => new(
        new ProviderDescriptor(
            id,
            name,
            $"Typed {name} lyrics lookup with plain/timed content and stable revisions.",
            ProviderOrigin.BuiltIn,
            sdkVersion: "1",
            compatibilityVersion: "lyrics-v1",
            capabilities:
            [
                new ProviderCapabilityDescriptor(
                    ProviderCapabilityKind.Lyrics,
                    ProviderCapabilitySupportState.Supported,
                    ProviderAccountRequirement.None,
                    "1",
                    ["fetchLyrics"])
            ],
            new ProviderPermissionDescriptor()),
        [adapter]);
}
