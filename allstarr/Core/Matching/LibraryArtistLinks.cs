using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Models.Domain;
using allstarr.Providers.MusicBrainz;

namespace allstarr.Core.Matching;

/// <summary>
/// Which service artists are a library artist, proven by shared ISRCs, an album with the same songs, MusicBrainz or a
/// person's answer; never by names or album titles alone.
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

    /// <summary>The same for the whole household or for one person, as an administrator chooses.</summary>
    Task<bool> SetFixAsync(Guid owner, string name, string providerId, string artistId, bool? same, bool? household, CancellationToken token) =>
        SetFixAsync(owner, name, providerId, artistId, same, token);

    /// <summary>Whether the artist is being compared with the services right now, so open questions may still answer themselves.</summary>
    Task<bool> IsCheckingAsync(Guid owner, string name, CancellationToken token) => Task.FromResult(false);

    /// <summary>The same, and also while the comparison waits behind other work.</summary>
    Task<bool> IsCheckingOrQueuedAsync(Guid owner, string name, CancellationToken token) => Task.FromResult(false);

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
    /// Looks the name up on the listener's services and MusicBrainz, at most once every few hours, and records who answers
    /// to it for a person to decide. Albums are compared in the background.
    /// </summary>
    Task DiscoverAsync(Guid owner, string name, CancellationToken token) => Task.CompletedTask;
}

/// <param name="ServicesOnly">Only what the services and MusicBrainz say is compared; the day's first job matched the songs.</param>
public sealed record LibraryArtistLinkPayload(Guid UserId, string Name, bool ServicesOnly = false);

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
        SetFixAsync(owner, name, providerId, artistId, same, null, token);

    public async Task<bool> SetFixAsync(Guid owner, string name, string providerId, string artistId, bool? same, bool? household, CancellationToken token)
    {
        // The first service artist tied to the library's speaks for the others, so one answer can settle them all.
        var first = same == true && (await index.ReadSavedAsync(owner, [name], token)).GetValueOrDefault(name) is not { Count: > 0 };
        if (!await index.SetFixAsync(owner, name, providerId, artistId, same, household, token)) return false;
        if (first) await RequestUncomparedAsync(owner, [name], await KnownAsync(owner, name, token), token);
        return true;
    }

    public Task<bool> IsCheckingAsync(Guid owner, string name, CancellationToken token) =>
        index.HasJobAsync(owner, KeyPrefix(name), running: true, queuedSince: clock.UtcNow.AddMinutes(-1), token);

    public Task<bool> IsCheckingOrQueuedAsync(Guid owner, string name, CancellationToken token) =>
        index.HasJobAsync(owner, KeyPrefix(name), running: true, queuedSince: DateTimeOffset.MinValue, token);

    public async Task RecordCandidatesAsync(Guid owner, IReadOnlyCollection<string> names, IReadOnlyCollection<Artist> artists,
        CancellationToken token)
    {
        await index.RecordCandidatesAsync(owner, names, artists, token);
        await RequestUncomparedAsync(owner, names, artists, token);
    }

    // An artist one service already ties can still stand twice because of another, so its albums are compared too.
    private async Task RequestUncomparedAsync(Guid owner, IReadOnlyCollection<string> names, IReadOnlyCollection<Artist> artists, CancellationToken token)
    {
        foreach (var (name, left) in await index.UncomparedAsync(owner, names, artists, token))
            // One that hasn't started yet will see them all. The day's first job may have run before a slow service
            // answered, so what it missed is compared on its own instead of waiting for tomorrow.
            if (!await index.HasJobAsync(owner, KeyPrefix(name), running: false, queuedSince: DateTimeOffset.MinValue, token) && !await RequestDayAsync(owner, name, token))
                await EnqueueAsync($"{await DayKeyAsync(owner, name, token)}:{left}", new(owner, name.Trim(), ServicesOnly: true), token);
    }

    private async Task<IReadOnlyCollection<Artist>> KnownAsync(Guid owner, string name, CancellationToken token) =>
        (await ReadCandidatesAsync(owner, name, token)).Select(candidate => new Artist
        { Name = candidate.Name, ExternalProvider = candidate.ProviderId, ExternalId = candidate.ArtistId }).ToArray();

    public Task<LibraryArtistProof> ReadProofAsync(Guid owner, string name, CancellationToken token) => index.ReadProofAsync(owner, name, token);

    public Task<LibraryArtistComparison> ReadComparisonAsync(Guid owner, string name, CancellationToken token) =>
        index.ReadComparisonAsync(owner, name, token);

    public async Task<IReadOnlyList<LibraryArtistEvidence>> ReadCandidatesAsync(Guid owner, string name, CancellationToken token) =>
        (await index.ReadReviewAsync(owner, [name], token)).GetValueOrDefault(name)?.Candidates ?? [];

    public async Task DiscoverAsync(Guid owner, string name, CancellationToken token)
    {
        // MusicBrainz knows many artists' pages at once and often answers before the slower services do.
        await Task.WhenAll(index.DiscoverAsync(owner, name, token), index.ProveByMusicBrainzAsync(owner, name, token, onlyDue: true));
        // Whoever looks at an artist's open questions gets the ones its albums can answer answered.
        await RequestUncomparedAsync(owner, [name], await KnownAsync(owner, name, token), token);
    }

    public Task RequestAsync(Guid owner, string name, CancellationToken token) => RequestDayAsync(owner, name, token);

    // False when the day's job was asked for already.
    private async Task<bool> RequestDayAsync(Guid owner, string name, CancellationToken token)
    {
        var trimmed = name.Trim();
        return trimmed.Length is > 0 and <= 300 && !trimmed.Any(char.IsControl) &&
            await EnqueueAsync(await DayKeyAsync(owner, trimmed, token), new(owner, trimmed), token);
    }

    private static string KeyPrefix(string name) => CanonicalCatalogKeys.Hash(name.Trim()) + ":";

    private async Task<string> DayKeyAsync(Guid owner, string name, CancellationToken token)
    {
        // A new rule can tie artists the last one could not, also on the day of the update.
        var key = $"{KeyPrefix(name)}{clock.UtcNow:yyyy-MM-dd}:rule-{LibraryArtistIndex.SongRule}.{LibraryArtistIndex.AlbumRule}.{LibraryArtistIndex.PageRule}";
        // Only songs with an ISRC can link an artist, so one that got its first or another one is worth asking about today.
        return await index.SongsWithIsrcAsync(owner, name.Trim(), token) is > 0 and var songs ? $"{key}:{songs}" : key;
    }

    private async Task<bool> EnqueueAsync(string key, LibraryArtistLinkPayload payload, CancellationToken token) =>
        (await jobs.EnqueueAsync(new DurableJobEnqueueRequest<LibraryArtistLinkPayload>(
            JobType, key, payload, payload.UserId, Priority: -50, CorrelationId: "library-artist-link"), token)).Created;
}

public sealed class LibraryArtistLinkJobHandler(LibraryArtistIndex index) : IDurableJobHandler
{
    private static readonly TimeSpan AskAgainAfter = TimeSpan.FromMinutes(10), CompareAgainAfter = TimeSpan.FromSeconds(10);
    // A server that stays busy isn't waited for all day: the next visit to the artist asks again.
    private const int Tries = 6;

    public string JobType => LibraryArtistLinks.JobType;

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext execution, CancellationToken cancellationToken)
    {
        LibraryArtistLinkPayload? payload;
        try { payload = execution.Claim.Payload.Deserialize<LibraryArtistLinkPayload>(); }
        catch (JsonException) { payload = null; }
        if (payload?.UserId is not { } user || user == Guid.Empty || execution.Claim.OwnerUserId != user ||
            string.IsNullOrWhiteSpace(payload.Name))
            return DurableJobCompletion.Failure("library_artist_link_invalid", "The saved artist linking request is invalid.");
        if (!payload.ServicesOnly) await index.BackfillAsync(user, payload.Name, execution.Claim.JobId, cancellationToken);
        // The pages MusicBrainz lists need no albums compared, so it is asked first.
        var answered = await index.ProveByMusicBrainzAsync(user, payload.Name, cancellationToken);
        var compared = await index.ProveByAlbumsAsync(user, payload.Name, cancellationToken);
        if (execution.Claim.AttemptNumber >= Tries) return DurableJobCompletion.Success();
        if (!compared) return DurableJobCompletion.Defer("library_artist_compared", "Another check of this artist is still going.", CompareAgainAfter);
        return answered ? DurableJobCompletion.Success()
            : DurableJobCompletion.Defer(MusicBrainzService.BusyCode, "MusicBrainz is busy; Allstarr will try again later.", AskAgainAfter);
    }
}
