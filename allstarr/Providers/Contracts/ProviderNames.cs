namespace allstarr.Providers.Contracts;

/// <summary>The name a service is shown by, so the dashboard and apps don't keep lists of their own.</summary>
public static class ProviderNames
{
    /// <summary>
    /// The registered name, or for a service that isn't registered here (such as one a stored row still names) its usual
    /// one. Null when nothing names it.
    /// </summary>
    public static string? Find(IProviderRegistry? registry, string? providerId)
    {
        var id = ProviderIds.Canonical(providerId);
        if (ProviderContractValidation.IsProviderId(id) && registry?.TryGet(id, out var descriptor) == true) return descriptor!.DisplayName;
        return id switch
        {
            ProviderIds.AppleMusicKit => "Apple Music",
            ProviderIds.Deezer => "Deezer",
            ProviderIds.Qobuz => "Qobuz",
            ProviderIds.Spotify => "Spotify",
            "lastfm" or "last.fm" => "Last.fm",
            "listenbrainz" => "ListenBrainz",
            _ => null
        };
    }
}
