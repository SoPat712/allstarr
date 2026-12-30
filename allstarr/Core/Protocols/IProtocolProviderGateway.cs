using allstarr.Core.Health;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;

namespace allstarr.Core.Protocols;

public sealed record MatchingSongSearchResult(
    IReadOnlyList<Song> Songs,
    IReadOnlyList<string> IncompleteProviderIds);

/// <summary>
/// The provider boundary used by protocol adapters for synthesized resources.
/// Native backend resources never enter this gateway and remain transparent relays.
/// </summary>
public interface IProtocolProviderGateway
{
    IReadOnlyList<string> GetProviderOrder(ProviderCapabilityKind capability);

    Task<IReadOnlyList<string>> GetPlayableProviderOrderAsync(
        ProviderActorContext actor,
        CancellationToken cancellationToken = default);

    Task<SearchResult> SearchAsync(
        ProtocolExecutionContext protocol,
        string query,
        int songLimit,
        int albumLimit,
        int artistLimit,
        string? providerId = null);

    Task<IReadOnlyList<string>> StreamSearchAsync(ProtocolExecutionContext protocol, string query, int limit,
        bool songs, bool albums, bool artists, bool playlists,
        Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> writeBatch,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Song>> SearchPlayableSongsAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit);

    /// <summary>Playable songs from the services that answer within the budget; slower services are left out.</summary>
    Task<IReadOnlyList<Song>> SearchPlayableSongsWithinAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit,
        TimeSpan budget) => SearchPlayableSongsAsync(protocol, query, limit);

    Task<IReadOnlyList<Song>> SearchAutomaticSongsAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit);

    Task<MatchingSongSearchResult> SearchMatchingSongsAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit);

    Task<ProviderOutcome<IReadOnlyList<Song>>> SearchAutomaticProviderSongsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string query,
        int limit);

    Task<Song?> GetSongAsync(ProtocolExecutionContext protocol, string providerId, string externalId);

    Task<Song?> GetExactSongAsync(ProtocolExecutionContext protocol, string providerId, string externalId);

    Task<bool> CanPlaySongAsync(ProtocolExecutionContext protocol, Song song);

    /// <summary>
    /// The songs search would list for this listener: library songs, and service songs from a source that can stream
    /// to them now. Lists built from a service's catalog use it so they never offer a song nothing available can play.
    /// </summary>
    Task<IReadOnlyList<Song>> ListPlayableSongsAsync(ProtocolExecutionContext protocol, IReadOnlyList<Song> songs) =>
        Task.FromResult(songs);

    /// <summary>Gives album songs read earlier the ids they go by now, as a read of their album would. They keep their place on it.</summary>
    Task UseKnownSongIdsAsync(ProtocolExecutionContext protocol, IReadOnlyList<Song> songs) => Task.CompletedTask;

    Task<Song?> GetStoredSongAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<Song?>(null);

    Task<string?> GetStoredSongArtworkAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<string?>(null);

    Task<string?> GetStoredAlbumArtworkAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<string?>(null);

    Task<Album?> GetStoredAlbumAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<Album?>(null);

    Task<Artist?> GetStoredArtistAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<Artist?>(null);

    Task RememberTrackAsync(ProtocolExecutionContext protocol, string itemId);

    /// <summary>
    /// Remembers what a song is, from what its listing showed or from its source's own page, so a song that never played can
    /// be named and matched. False when neither says.
    /// </summary>
    Task<bool> NameSongAsync(ProtocolExecutionContext protocol, string itemId) => Task.FromResult(false);

    /// <summary>Remembers a song a mix lists, as <see cref="RememberTrackAsync"/> does, without the mix waiting for it.</summary>
    void RememberListedTrack(ProtocolExecutionContext protocol, string itemId) { }

    /// <summary>
    /// Joins the services' copies of an album's songs, each list being one song's, so every copy names the same recording
    /// before anyone plays it. The album's page doesn't wait for it.
    /// </summary>
    void RememberAlbumCopies(ProtocolExecutionContext protocol, IReadOnlyList<IReadOnlyList<Song>> songs) { }

    Task<CanonicalRecordingIdentity?> ResolveRecordingOnlySongAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<CanonicalRecordingIdentity?>(null);

    Task<Song?> GetPublicSongAsync(string providerId, string externalId, CancellationToken cancellationToken = default);

    Task<Album?> GetAlbumAsync(ProtocolExecutionContext protocol, string providerId, string externalId);

    /// <summary>
    /// The sources service albums are read from automatically, in the listener's search order, including those that are
    /// cooling down after failures.
    /// </summary>
    Task<IReadOnlyList<ProtocolAlbumSource>> GetAlbumSourcesAsync(ProtocolExecutionContext protocol) =>
        Task.FromResult<IReadOnlyList<ProtocolAlbumSource>>([]);

    Task<Artist?> GetArtistAsync(ProtocolExecutionContext protocol, string providerId, string externalId);

    // storedOnly answers from stored covers alone, for any source; storedRecordingOnly does so only for recordings.
    Task<Uri?> GetPublicArtworkUriAsync(
        string providerId,
        ProviderResourceKind resourceKind,
        string externalId,
        CancellationToken cancellationToken = default,
        bool storedRecordingOnly = false,
        bool storedOnly = false);

    Task<List<Album>> GetArtistAlbumsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId);

    async Task<List<Album>> GetArtistAlbumsAsync(
        ProtocolExecutionContext protocol, string providerId, string externalId, int limit) =>
        (await GetArtistAlbumsAsync(protocol, providerId, externalId)).Take(Math.Clamp(limit, 1, 200)).ToList();

    Task<List<Song>> GetArtistTracksAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId);

    async Task<List<Song>> GetArtistTracksAsync(
        ProtocolExecutionContext protocol, string providerId, string externalId, int limit) =>
        (await GetArtistTracksAsync(protocol, providerId, externalId)).Take(limit).ToList();

    Task<List<Song>> GetSimilarSongsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        int limit) => Task.FromResult(new List<Song>());

    Task<List<Artist>> GetSimilarArtistsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        int limit) => Task.FromResult(new List<Artist>());

    Task<List<ExternalPlaylist>> SearchPlaylistsAsync(
        ProtocolExecutionContext protocol,
        string query,
        int limit);

    Task<ExternalPlaylist?> GetPlaylistAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId);

    Task<ProviderPlaylistArtwork?> ResolvePlaylistArtworkAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        int maximumBytes) => Task.FromResult<ProviderPlaylistArtwork?>(null);

    /// <summary>The cover in a service song's own file, for a song that has no other cover to show.</summary>
    Task<ProviderTrackCover?> ReadSongFileCoverAsync(
        string providerId,
        string externalId,
        int maximumBytes,
        CancellationToken cancellationToken = default) => Task.FromResult<ProviderTrackCover?>(null);

    Task<List<Song>> GetPlaylistTracksAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId);

    Task<string?> GetStreamingProviderAsync(ProtocolExecutionContext protocol, string providerId, string externalId) =>
        Task.FromResult<string?>(null);

    Task<ProtocolProviderStream?> OpenStreamAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        ProviderAudioQuality quality,
        string? rangeHeader,
        bool headOnly = false);

    Task<ProviderLyricsResult?> GetRecordingLyricsAsync(
        ProtocolExecutionContext protocol, string providerId, Guid recordingId,
        ProviderLyricsFormat? preferredFormat = null, string? trackTitle = null,
        IReadOnlyList<string>? artistNames = null, string? albumTitle = null, int? durationSeconds = null,
        bool householdOnly = false, string? isrc = null);

    Task<ProviderLyricsResult?> GetHouseholdLyricsAsync(
        ProtocolExecutionContext protocol, string providerId, string externalId,
        ProviderLyricsFormat? preferredFormat = null, string? trackTitle = null,
        IReadOnlyList<string>? artistNames = null, string? albumTitle = null, int? durationSeconds = null, string? isrc = null);

    Task<ProviderLyricsResult?> GetLyricsAsync(
        ProtocolExecutionContext protocol,
        string providerId,
        string externalId,
        ProviderLyricsFormat? preferredFormat = null,
        string? trackTitle = null,
        IReadOnlyList<string>? artistNames = null,
        string? albumTitle = null,
        int? durationSeconds = null,
        string? isrc = null);
}
