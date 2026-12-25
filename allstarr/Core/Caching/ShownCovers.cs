using allstarr.Core.Capabilities;
using Microsoft.Extensions.Caching.Memory;

namespace allstarr.Core.Caching;

/// <summary>
/// The covers of songs and albums that were just shown to a listener. Many apps load pictures without a sign-in, as
/// Jellyfin lets them. Such a request can't read what was stored for a listener, so it had to ask the service about every
/// song again to learn an address Allstarr had handed out a moment before.
/// </summary>
internal sealed class ShownCovers(IApplicationCache? stored)
{
    // An address is about a hundred characters, so this stays below ten megabytes.
    private const int Kept = 10_000;
    private static readonly TimeSpan KeptFor = TimeSpan.FromHours(12);
    // A recording has no source to ask for its cover, and a service whose catalog needs an account can't be asked without
    // one, so the covers of songs that were read in full outlast a restart.
    private static readonly TimeSpan SongKeptFor = TimeSpan.FromDays(7);
    private readonly MemoryCache recent = new(new MemoryCacheOptions { SizeLimit = Kept });

    private static string SongKey(string provider, string externalId) =>
        CacheKeyBuilder.BuildProtocolMetadataKey(provider, "public", "song-artwork", externalId);

    public void Remember(ProviderResourceKind kind, string provider, string externalId, string? cover)
    {
        if (AddressOf(cover) != null)
            recent.Set((kind, provider, externalId), cover!, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = KeptFor });
    }

    public async Task KeepSongAsync(string provider, string externalId, string? cover)
    {
        if (AddressOf(cover) == null) return;
        Remember(ProviderResourceKind.Track, provider, externalId, cover);
        if (stored?.IsEnabled == true && await stored.GetStringAsync(SongKey(provider, externalId)) != cover)
            await stored.SetStringAsync(SongKey(provider, externalId), cover!, SongKeptFor);
    }

    public async Task<Uri?> ReadAsync(ProviderResourceKind kind, string provider, string externalId)
    {
        if (recent.TryGetValue((kind, provider, externalId), out string? cover)) return AddressOf(cover);
        return kind == ProviderResourceKind.Track && (provider != "allstarr" || Guid.TryParse(externalId, out _)) && stored?.IsEnabled == true
            ? AddressOf(await stored.GetStringAsync(SongKey(provider, externalId))) : null;
    }

    private static Uri? AddressOf(string? cover) =>
        Uri.TryCreate(cover, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" ? address : null;
}
