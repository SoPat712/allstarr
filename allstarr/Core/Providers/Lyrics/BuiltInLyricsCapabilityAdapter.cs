using allstarr.Core.Caching;
using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Capabilities;
using allstarr.Models.Lyrics;
using allstarr.Services.Lyrics;

namespace allstarr.Core.Providers.Lyrics;

public sealed class BuiltInLyricsCapabilityAdapter(
    string providerId,
    Func<ProviderLyricsRequest, CancellationToken, Task<LyricsInfo?>> fetch,
    bool requiresArtist = false)
    : IProviderLyricsCapability, IInternalLyricsCapability
{
    public string ProviderId { get; } = ProviderContractValidation.ProviderId(providerId, nameof(providerId));
    public ProviderCapabilityKind Capability => ProviderCapabilityKind.Lyrics;

    internal Func<ProviderLyricsRequest, LyricsCompletionMode, CancellationToken, Task<LyricsInfo?>>? CompletionFetch { get; init; }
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

            if (completion == LyricsCompletionMode.CacheOnly && CompletionFetch == null)
                return Available(ProviderLyricsAvailabilityState.Unavailable);

            var lyrics = CompletionFetch != null ? await CompletionFetch(request, completion, context.CancellationToken) : await fetch(request, context.CancellationToken);
            context.CancellationToken.ThrowIfCancellationRequested();
            if (lyrics == null)
                return Available(ProviderLyricsAvailabilityState.Unavailable);

            return ProviderOutcome<ProviderLyricsResult>.Success(MapLyrics(lyrics, request) with
            {
                Versions = lyrics.Versions?.Select(version => MapLyrics(version, request)).ToArray()
            });
        }
        catch (OperationCanceledException)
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

    private ProviderOutcome<ProviderLyricsResult> Available(
        ProviderLyricsAvailabilityState state,
        ProviderLyricsFormat? format = null,
        string? content = null,
        string? revision = null,
        string? source = null) =>
        ProviderOutcome<ProviderLyricsResult>.Success(new(
            state, source ?? ProviderId, format, content, revision));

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
        services.AddHttpClient(LrcRedCapabilityAdapter.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new LrcRedCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(LrcRedCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL));
        services.AddSingleton<ProviderRegistration>(provider => PublicRegistration(
            "lrcred", "lrc.red", "Public ISRC and metadata lookup with word-synced TTML.",
            provider.GetRequiredService<LrcRedCapabilityAdapter>()));
        services.AddHttpClient(UnisonCapabilityAdapter.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new UnisonCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(UnisonCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL));
        services.AddSingleton<ProviderRegistration>(provider => PublicRegistration(
            "unison", "Unison", "Lyrics from Unison (https://unison.boidu.dev)",
            provider.GetRequiredService<UnisonCapabilityAdapter>()));
        services.AddHttpClient(CloudflareChallengeSolver.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            { UseCookies = false, AllowAutoRedirect = false, UseDefaultCredentials = false });
        services.AddSingleton(provider => new CloudflareChallengeSolver(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(CloudflareChallengeSolver.HttpClientName),
            token => CloudflareChallengeSolver.ReadOptionsAsync(provider.GetRequiredService<allstarr.Core.Settings.IDurableRuntimeSettings>(), token),
            logger: provider.GetRequiredService<ILogger<CloudflareChallengeSolver>>())
        {
            ConfigurationReader = token => CloudflareChallengeSolver.ReadConfigurationAsync(provider.GetRequiredService<allstarr.Core.Settings.IDurableRuntimeSettings>(), token),
            AdmissionTtl = TimeSpan.FromSeconds((provider.GetService<allstarr.Core.Health.ProviderHealthOptions>()?.SampleTtlSeconds ?? 300))
        });
        services.AddHttpClient(LyricsPlusCapabilityAdapter.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .AddHttpMessageHandler(provider => new CloudflareChallengeHandler(provider.GetRequiredService<CloudflareChallengeSolver>(), ["lyricsplus.binimum.org"]))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new LyricsPlusCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(LyricsPlusCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            async token => (string)(await provider.GetRequiredService<allstarr.Core.Settings.IDurableRuntimeSettings>()
                .GetAsync("LyricsPlus:BaseUrl", token)).Value,
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL,
            provider.GetRequiredService<CloudflareChallengeSolver>())
        {
            EndpointReader = token => LyricsPlusCapabilityAdapter.ReadEndpointAsync(provider.GetRequiredService<allstarr.Core.Settings.IDurableRuntimeSettings>(), token)
        });
        services.AddSingleton<ProviderRegistration>(provider => new ProviderRegistration(
            new ProviderDescriptor("lyricsplus", "LyricsPlus", "Public lyrics with instance fallback or a self-hosted endpoint.",
                ProviderOrigin.BuiltIn, "1", "lyricsplus-v2",
                [new(ProviderCapabilityKind.Lyrics, ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.None, "1", ["fetchLyrics"])],
                new ProviderPermissionDescriptor()), [provider.GetRequiredService<LyricsPlusCapabilityAdapter>()]));
        services.AddHttpClient(SpicyLyricsCapabilityAdapter.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            { UseCookies = false, AllowAutoRedirect = false, UseDefaultCredentials = false });
        services.AddSingleton(provider => new SpicyLyricsCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(SpicyLyricsCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<allstarr.Core.Providers.Spotify.IProviderAccountSecretAccessor>(),
            provider.GetRequiredService<IApplicationCache>(),
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL));
        services.AddSingleton<SpicyLyricsHealthCapabilityAdapter>();
        services.AddSingleton<ProviderRegistration>(provider => SpicyLyricsCapabilityAdapter.CreateRegistration(
            provider.GetRequiredService<SpicyLyricsCapabilityAdapter>()));
        services.AddHttpClient(MusixmatchLyricsCapabilityAdapter.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new MusixmatchLyricsCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(MusixmatchLyricsCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<allstarr.Core.Providers.Spotify.IProviderAccountSecretAccessor>(),
            provider.GetRequiredService<IApplicationCache>(),
            provider.GetRequiredService<ILogger<MusixmatchLyricsCapabilityAdapter>>(), provider.GetService<IHostApplicationLifetime>()));
        services.AddSingleton<ProviderRegistration>(provider => MusixmatchLyricsCapabilityAdapter.CreateRegistration(
            provider.GetRequiredService<MusixmatchLyricsCapabilityAdapter>()));
        services.AddSingleton<ProviderRegistration>(provider => CreateRegistration(
            "lrclib",
            "LRCLib",
            CreateLrclib(provider.GetRequiredService<LrclibService>())));
        services.AddHttpClient(GeniusCapabilityAdapter.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new GeniusCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(GeniusCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL,
            provider.GetRequiredService<ILogger<GeniusCapabilityAdapter>>()));
        services.AddSingleton<ProviderRegistration>(provider => PublicRegistration(
            "genius", "Genius", "Public plain lyrics through the Genius worker; no account required.",
            provider.GetRequiredService<GeniusCapabilityAdapter>()));
        services.AddHttpClient(AmllLyricsCapabilityAdapter.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new AmllLyricsCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(AmllLyricsCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL));
        services.AddSingleton<ProviderRegistration>(provider => PublicRegistration(
            "amll", "AMLL TTML DB", "Community word-synced TTML from https://github.com/amll-dev/amll-ttml-db.", provider.GetRequiredService<AmllLyricsCapabilityAdapter>()));
        services.AddHttpClient(ZarzLrcLyricsCapabilityAdapter.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new ZarzLrcLyricsCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(ZarzLrcLyricsCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL));
        services.AddSingleton<ProviderRegistration>(provider => PublicRegistration(
            "zarzlrc", "Zarz-LRC", "Apple Music word-synced lyrics from https://api.zarz.moe; the song is found through the public iTunes Search API.",
            provider.GetRequiredService<ZarzLrcLyricsCapabilityAdapter>()));
        services.AddHttpClient(PaxsenixLyricsCapabilityAdapter.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new PaxsenixLyricsCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(PaxsenixLyricsCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL));
        services.AddSingleton<ProviderRegistration>(provider => PublicRegistration(
            "paxsenix", "Paxsenix", "Apple Music word-synced lyrics from https://lyrics.paxsenix.org; the song is found through the public iTunes Search API.",
            provider.GetRequiredService<PaxsenixLyricsCapabilityAdapter>()));
        services.AddHttpClient(NetEaseWordLyricsCapabilityAdapter.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new NetEaseWordLyricsCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(NetEaseWordLyricsCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL));
        services.AddSingleton<ProviderRegistration>(provider => PublicRegistration(
            "neteaselyrics", "NetEase Lyrics", "Public NetEase word-synced YRC lyrics.", provider.GetRequiredService<NetEaseWordLyricsCapabilityAdapter>()));
        services.AddHttpClient(QqWordLyricsCapabilityAdapter.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new QqWordLyricsCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(QqWordLyricsCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL));
        services.AddSingleton<ProviderRegistration>(provider => PublicRegistration(
            "qqlyrics", "QQ Music Lyrics", "Public QQ Music word-synced QRC lyrics.", provider.GetRequiredService<QqWordLyricsCapabilityAdapter>()));
        services.AddHttpClient(KugouWordLyricsCapabilityAdapter.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new KugouWordLyricsCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(KugouWordLyricsCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL));
        services.AddSingleton<ProviderRegistration>(provider => PublicRegistration(
            "kugoulyrics", "Kugou Lyrics", "Public Kugou word-synced KRC lyrics.", provider.GetRequiredService<KugouWordLyricsCapabilityAdapter>()));
        services.AddHttpClient(LrcMuxLyricsCapabilityAdapter.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
        services.AddSingleton(provider => new LrcMuxLyricsCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(LrcMuxLyricsCapabilityAdapter.HttpClientName),
            provider.GetRequiredService<IApplicationCache>(),
            () => provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<allstarr.Models.Settings.CacheSettings>>().Value.LyricsTTL));
        services.AddSingleton<ProviderRegistration>(provider => PublicRegistration(
            "lrcmux", "LRCMux", "Public lyrics with word timing from LRCMux.", provider.GetRequiredService<LrcMuxLyricsCapabilityAdapter>()));
        return services;
    }

    private static ProviderRegistration PublicRegistration(string id, string name, string description, IProviderLyricsCapability adapter) => new(
        new ProviderDescriptor(id, name, description, ProviderOrigin.BuiltIn, "1", "ttml-lyrics-v1",
            [new(ProviderCapabilityKind.Lyrics, ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.None, "1", ["fetchLyrics"])],
            new ProviderPermissionDescriptor()), [adapter]);

    public static BuiltInLyricsCapabilityAdapter CreateLrclib(LrclibService service) => new(
        "lrclib",
        async (request, cancellationToken) =>
        {
            var lyrics = await service.GetLyricsAsync(
                request.TrackTitle ?? string.Empty,
                request.ArtistNames.ToArray(),
                request.AlbumTitle ?? string.Empty,
                request.DurationSeconds ?? 0, cancellationToken);
            if (lyrics != null) lyrics.Source ??= "lrclib";
            return lyrics;
        }, requiresArtist: true)
    {
        Speculation = LyricsSpeculationMode.Unrestricted,
        CompletionFetch = async (request, mode, token) =>
        {
            var lyrics = await service.GetLyricsAsync(request.TrackTitle ?? string.Empty, request.ArtistNames.ToArray(),
                request.AlbumTitle ?? string.Empty, request.DurationSeconds ?? 0, mode, token);
            if (lyrics != null) lyrics.Source ??= "lrclib";
            return lyrics;
        }
    };

    public static ProviderRegistration CreateRegistration(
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
