using allstarr.Providers.Contracts;
using Microsoft.Extensions.Caching.Memory;

namespace allstarr.Core.Caching;

/// <summary>
/// The covers of songs and albums just shown to a listener. Many apps load pictures without a sign-in, and such a
/// request can't read what was stored for the listener, so without this it would ask the service again.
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

    // Apps write a recording's id with or without its dashes.
    private static string SharedKey(string provider, string externalId) =>
        CacheKeyBuilder.BuildProtocolMetadataKey(provider, "public", "shared-song-artwork",
            provider == "allstarr" && Guid.TryParse(externalId, out var recording) ? recording.ToString("D") : externalId);

    public void Remember(ProviderResourceKind kind, string provider, string externalId, string? cover)
    {
        if (AddressOf(cover) != null)
            recent.Set((kind, provider, externalId), cover!, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = KeptFor });
    }

    /// <summary>A song's row can name an album of another service, whose own cover was never read. The song's is the same picture.</summary>
    public void RememberAlbumOf(string provider, string albumId, string? songCover)
    {
        if (!recent.TryGetValue((ProviderResourceKind.Album, provider, albumId), out _))
            Remember(ProviderResourceKind.Album, provider, albumId, songCover);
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

    /// <summary>
    /// Keeps the one cover of a song several services have, under each id the song goes by. It is apart from the covers
    /// above, which change with whatever album or search showed the song last.
    /// </summary>
    public async Task KeepSharedAsync(IEnumerable<(string Provider, string ExternalId)> ids, string? cover)
    {
        if (AddressOf(cover) == null) return;
        foreach (var (provider, externalId) in ids)
        {
            var key = SharedKey(provider, externalId);
            if (recent.TryGetValue(key, out string? kept) && kept == cover) continue;
            recent.Set(key, cover!, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = KeptFor });
            if (stored?.IsEnabled == true && await stored.GetStringAsync(key) != cover)
                await stored.SetStringAsync(key, cover!, SongKeptFor);
        }
    }

    public async Task<string?> ReadSharedAsync(string provider, string externalId)
    {
        var key = SharedKey(provider, externalId);
        return recent.TryGetValue(key, out string? cover) ? cover
            : stored?.IsEnabled == true ? await stored.GetStringAsync(key) : null;
    }

    private static Uri? AddressOf(string? cover) =>
        Uri.TryCreate(cover, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" ? address : null;
}
