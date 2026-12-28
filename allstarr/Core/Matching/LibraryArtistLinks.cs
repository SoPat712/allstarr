using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Models.Domain;

namespace allstarr.Core.Matching;

/// <summary>
/// Which service artists are the same as a library artist, proven by songs with the same ISRC in the library and on
/// the service, by an album with the same songs on both, or by a person's answer; never by names or album titles alone.
/// </summary>
public interface ILibraryArtistLinks
{
    Task<IReadOnlyList<LibraryArtistLink>> ReadAsync(Guid owner, string name, CancellationToken token);

    /// <summary>The last saved links for each name, keyed by the name as given; names never checked are absent.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<LibraryArtistLink>>> ReadSavedAsync(Guid owner,
        IReadOnlyCollection<string> names, CancellationToken token);

    /// <summary>
    /// Queues background matching of the artist's songs and albums with the services, at most once a day unless more of
    /// the artist's library songs have an ISRC by then.
    /// </summary>
    Task RequestAsync(Guid owner, string name, CancellationToken token);

    /// <summary>The links shared songs prove and the fixes people made, kept apart.</summary>
    Task<(IReadOnlyList<LibraryArtistLink> Songs, IReadOnlyList<LibraryArtistFix> Fixes)> ReadPartsAsync(Guid owner, string name,
        CancellationToken token);

    /// <summary>Saves a person's "same artist" (true) or "not the same" (false) answer; null takes it back.</summary>
    Task<bool> SetFixAsync(Guid owner, string name, string providerId, string artistId, bool? same, CancellationToken token);

    Task RecordCandidatesAsync(Guid owner, IReadOnlyCollection<string> names, IReadOnlyCollection<Artist> artists,
        CancellationToken token);

    /// <summary>Song links and people's answers, each on its own.</summary>
    async Task<LibraryArtistProof> ReadProofAsync(Guid owner, string name, CancellationToken token)
    {
        var (songs, fixes) = await ReadPartsAsync(owner, name, token);
        return new(songs, fixes);
    }

    /// <summary>
    /// The proof with what a person compares same-named artists by: the library's albums and songs of the artist and the
    /// songs each service artist shares by ISRC. Parts that are not known are null.
    /// </summary>
    async Task<LibraryArtistComparison> ReadComparisonAsync(Guid owner, string name, CancellationToken token) =>
        new(await ReadProofAsync(owner, name, token), null, null, null);

    /// <summary>Same-named service artists nothing ties to the library artist yet, for a person to decide.</summary>
    Task<IReadOnlyList<LibraryArtistEvidence>> ReadCandidatesAsync(Guid owner, string name, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<LibraryArtistEvidence>>([]);

    /// <summary>
    /// Looks the name up on the listener's services and records who answers to it, for a person to decide; at most once
    /// every few hours. Those whose albums were not compared yet are compared in the background.
    /// </summary>
    Task DiscoverAsync(Guid owner, string name, CancellationToken token) => Task.CompletedTask;
}

public sealed record LibraryArtistLinkPayload(Guid UserId, string Name);

public sealed class LibraryArtistLinks(LibraryArtistIndex index, DurableJobQueue jobs, IPlatformClock clock) : ILibraryArtistLinks
{
    public const string JobType = "library-artist.link";

    public Task<IReadOnlyList<LibraryArtistLink>> ReadAsync(Guid owner, string name, CancellationToken token) =>
        index.ReadAsync(owner, name, token);

    public Task<IReadOnlyDictionary<string, IReadOnlyList<LibraryArtistLink>>> ReadSavedAsync(Guid owner,
        IReadOnlyCollection<string> names, CancellationToken token) => index.ReadSavedAsync(owner, names, token);

    public Task<(IReadOnlyList<LibraryArtistLink> Songs, IReadOnlyList<LibraryArtistFix> Fixes)> ReadPartsAsync(Guid owner, string name,
        CancellationToken token) => index.ReadPartsAsync(owner, name, token);

    public Task<bool> SetFixAsync(Guid owner, string name, string providerId, string artistId, bool? same, CancellationToken token) =>
        index.SetFixAsync(owner, name, providerId, artistId, same, token);

    public async Task RecordCandidatesAsync(Guid owner, IReadOnlyCollection<string> names, IReadOnlyCollection<Artist> artists,
        CancellationToken token)
    {
        await index.RecordCandidatesAsync(owner, names, artists, token);
        await RequestUncomparedAsync(owner, names, artists, token);
    }

    // An artist one service already ties can still stand twice because of another, so its albums are compared too.
    private async Task RequestUncomparedAsync(Guid owner, IReadOnlyCollection<string> names, IReadOnlyCollection<Artist> artists, CancellationToken token)
    {
        foreach (var name in await index.UncomparedAsync(owner, names, artists, token)) await RequestAsync(owner, name, token);
    }

    public Task<LibraryArtistProof> ReadProofAsync(Guid owner, string name, CancellationToken token) => index.ReadProofAsync(owner, name, token);

    public Task<LibraryArtistComparison> ReadComparisonAsync(Guid owner, string name, CancellationToken token) =>
        index.ReadComparisonAsync(owner, name, token);

    public async Task<IReadOnlyList<LibraryArtistEvidence>> ReadCandidatesAsync(Guid owner, string name, CancellationToken token) =>
        (await index.ReadReviewAsync(owner, [name], token)).GetValueOrDefault(name)?.Candidates ?? [];

    public async Task DiscoverAsync(Guid owner, string name, CancellationToken token)
    {
        await index.DiscoverAsync(owner, name, token);
        // Whoever looks at an artist's open questions gets the ones its albums can answer answered.
        await RequestUncomparedAsync(owner, [name], (await ReadCandidatesAsync(owner, name, token)).Select(candidate => new Artist
        { Name = candidate.Name, ExternalProvider = candidate.ProviderId, ExternalId = candidate.ArtistId }).ToArray(), token);
    }

    public async Task RequestAsync(Guid owner, string name, CancellationToken token)
    {
        var trimmed = name.Trim();
        if (trimmed.Length is 0 or > 300 || trimmed.Any(char.IsControl)) return;
        // A new rule can tie artists the last one could not, also on the day of the update.
        var key = $"{CanonicalCatalogKeys.Hash(trimmed)}:{clock.UtcNow:yyyy-MM-dd}:rule-{LibraryArtistIndex.SongRule}.{LibraryArtistIndex.AlbumRule}";
        // Only songs with an ISRC can link an artist, so one that got its first or another one is worth asking about today.
        if (await index.SongsWithIsrcAsync(owner, trimmed, token) is > 0 and var songs) key += $":{songs}";
        await jobs.EnqueueAsync(new DurableJobEnqueueRequest<LibraryArtistLinkPayload>(
            JobType, key, new(owner, trimmed), owner, Priority: -50, CorrelationId: "library-artist-link"), token);
    }
}

public sealed class LibraryArtistLinkJobHandler(LibraryArtistIndex index) : IDurableJobHandler
{
    public string JobType => LibraryArtistLinks.JobType;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext execution, CancellationToken cancellationToken)
    {
        LibraryArtistLinkPayload? payload;
        try { payload = execution.Claim.Payload.Deserialize<LibraryArtistLinkPayload>(); }
        catch (JsonException) { payload = null; }
        if (payload?.UserId is not { } user || user == Guid.Empty || execution.Claim.OwnerUserId != user ||
            string.IsNullOrWhiteSpace(payload.Name))
            return DurableJobCompletion.Failure("library_artist_link_invalid", "The saved artist linking request is invalid.");
        await index.BackfillAsync(user, payload.Name, execution.Claim.JobId, cancellationToken);
        await index.ProveByAlbumsAsync(user, payload.Name, cancellationToken);
        return DurableJobCompletion.Success();
    }
}
