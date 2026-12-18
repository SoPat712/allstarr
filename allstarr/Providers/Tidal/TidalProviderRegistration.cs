using allstarr.Core.Capabilities;
using allstarr.Core.Providers.Spotify;
using allstarr.Core.Storage;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace allstarr.Core.Providers.Tidal;

public static class TidalProviderRegistration
{
    /// <summary>
    /// The built-in Tidal source is frozen for 3.0: the code stays, but it isn't registered, so Sources and Connect don't
    /// offer it, routing never picks it and its sign-in route answers 404. Tidal accounts already stored stay stored and
    /// come back into use when this is set to true. Community extensions that reach Tidal are separate sources and are
    /// unaffected.
    /// </summary>
    public static readonly bool Offered = false;

    public static IServiceCollection AddTidalProvider(this IServiceCollection services)
    {
        services.TryAddSingleton<IProviderAccountSecretAccessor, EncryptedProviderAccountSecretAccessor>();
        // Request logging is removed: catalog addresses carry account context and media addresses are signed.
        services.AddHttpClient(TidalAuthClient.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
            })
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            });
        services.AddHttpClient(TidalStreamingCapabilityAdapter.MediaClientName, client => client.Timeout = TimeSpan.FromMinutes(30))
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            });
        services.TryAddSingleton(provider => new TidalAuthClient(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(TidalAuthClient.HttpClientName)));
        services.TryAddSingleton(provider => new TidalSignIn(provider.GetRequiredService<TidalAuthClient>()));
        services.TryAddSingleton(provider => new TidalProvider(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(TidalAuthClient.HttpClientName),
            provider.GetRequiredService<TidalAuthClient>(),
            provider.GetRequiredService<IProviderAccountSecretAccessor>(),
            provider.GetRequiredService<ILogger<TidalProvider>>()));
        services.TryAddSingleton(provider => new TidalStreamingCapabilityAdapter(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(TidalAuthClient.HttpClientName),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(TidalStreamingCapabilityAdapter.MediaClientName),
            provider.GetRequiredService<TidalAuthClient>(),
            provider.GetRequiredService<IProviderAccountSecretAccessor>(),
            provider.GetRequiredService<ILogger<TidalStreamingCapabilityAdapter>>()));
        services.AddSingleton<ProviderRegistration>(provider => CreateRegistration(
            provider.GetRequiredService<TidalProvider>(),
            provider.GetRequiredService<TidalStreamingCapabilityAdapter>()));
        return services;
    }

    public static ProviderRegistration CreateRegistration(IProviderMetadataCapability metadata, IProviderStreamingCapability streaming) => new(
        new ProviderDescriptor(
            TidalProvider.StableProviderId,
            "Tidal",
            "Tidal catalog and lossless or hi-res streaming with a listener's own Tidal account.",
            ProviderOrigin.BuiltIn,
            sdkVersion: "1",
            compatibilityVersion: "tidal-v1",
            capabilities:
            [
                new ProviderCapabilityDescriptor(
                    ProviderCapabilityKind.Metadata,
                    ProviderCapabilitySupportState.Supported,
                    ProviderAccountRequirement.Required,
                    compatibilityVersion: "1",
                    hooks:
                    [
                        "searchTracks", "getTrack", "lookupByIsrc", "searchAlbums", "getAlbum",
                        "searchArtists", "getArtist", "getArtistAlbums", "getArtistTracks"
                    ],
                    allowedAccountScopes: [ProviderAccountScope.Shared, ProviderAccountScope.Personal]),
                new ProviderCapabilityDescriptor(
                    ProviderCapabilityKind.Streaming,
                    ProviderCapabilitySupportState.Supported,
                    ProviderAccountRequirement.Required,
                    compatibilityVersion: "1",
                    hooks: ["getStreamLease", "probeStream"],
                    allowedAccountScopes: [ProviderAccountScope.Shared, ProviderAccountScope.Personal])
            ],
            permissions: new ProviderPermissionDescriptor(
                networkOrigins:
                [
                    new Uri("https://api.tidal.com/"),
                    new Uri("https://auth.tidal.com/"),
                    new Uri("https://login.tidal.com/"),
                    new Uri("https://resources.tidal.com/")
                ],
                cache: true,
                secretSettingKeys: [TidalSignIn.SettingKey]),
            settings:
            [
                new ProviderSettingDescriptor(
                    TidalSignIn.SettingKey,
                    ProviderSettingValueKind.Secret,
                    ProviderSettingScope.ProviderAccount,
                    "Tidal sign-in",
                    required: true,
                    helpText: "Choose Sign in with Tidal and sign in there. Then paste the address Tidal sends you to " +
                              "(it starts with https://tidal.com/login/auth?code=) within ten minutes. " +
                              "A Tidal refresh token also works. It is checked once and stored encrypted."),
                new ProviderSettingDescriptor(
                    TidalSignIn.ClientSettingKey,
                    ProviderSettingValueKind.Text,
                    ProviderSettingScope.ProviderAccount,
                    "Client ID (optional)",
                    helpText: "Leave blank to sign in as Tidal's web player. Set it only for a refresh token issued to another Tidal client.")
            ],
            branding: new ProviderBrandingDescriptor("tidal")),
        [metadata, streaming]);
}
