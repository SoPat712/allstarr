using allstarr.Core.Storage;
using allstarr.Providers.MusicBrainz;

namespace allstarr.Core.NewReleases;

/// <summary>A record label the listener follows; its new releases come from MusicBrainz into the same inbox.</summary>
public sealed record FollowedReleaseLabel(string MusicBrainzLabelId, string Name, string? Country = null, string? Disambiguation = null);
public sealed record FollowedReleaseLabelStatus(FollowedReleaseLabel Label, string Status, DateTimeOffset? CheckedAt, int Releases);

public sealed partial class NewReleasesService
{
    private const string LabelFollowsKind = "release-label-follows", LabelCatalogKind = "release-label-catalog";
    private const int MaximumLabels = 200;
    private sealed record LabelCatalog(DateTimeOffset CheckedAt, string Status, ReleaseSource[] Releases);

    public async Task<IReadOnlyList<FollowedReleaseLabel>> SearchLabelsAsync(string query, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 200) throw new ArgumentException("A search is required.");
        if (musicBrainz == null) return [];
        try
        {
            return (await musicBrainz.SearchLabelsAsync(query.Trim(), token) ?? [])
                .Where(item => MusicBrainzService.NormalizeMbid(item.Id) != null && !string.IsNullOrWhiteSpace(item.Name))
                .Select(item => new FollowedReleaseLabel(MusicBrainzService.NormalizeMbid(item.Id)!, item.Name!.Trim(), item.Country, item.Disambiguation))
                .ToArray();
        }
        catch (MusicBrainzLookupException) { throw new HttpRequestException("MusicBrainz is unavailable."); }
    }

    public async Task<IReadOnlyList<FollowedReleaseLabelStatus>> ListLabelsAsync(Guid owner, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await UserAsync(db, owner, token);
        var catalog = Read<LabelCatalog>(await LatestAsync(db, LabelCatalogKind, Scope(user), token));
        return (Read<FollowedReleaseLabel[]>(await LatestAsync(db, LabelFollowsKind, Scope(user), token)) ?? [])
            .Select(label => new FollowedReleaseLabelStatus(label, catalog?.Status ?? "unknown", catalog?.CheckedAt,
                catalog?.Releases.Count(item => item.Label == label.Name) ?? 0)).ToArray();
    }

    /// <summary>Follows or unfollows a label. Returns the label as followed, or the one removed; null when an unfollowed
    /// label was not followed.</summary>
    public async Task<FollowedReleaseLabel?> FollowLabelAsync(Guid owner, FollowedReleaseLabel label, bool followed, CancellationToken token = default)
    {
        var id = MusicBrainzService.NormalizeMbid(label.MusicBrainzLabelId) ?? throw new ArgumentException("A MusicBrainz label id is required.");
        if (followed && (string.IsNullOrWhiteSpace(label.Name) || label.Name.Length > 300 || label.Name.Any(char.IsControl)))
            throw new ArgumentException("A label name is required.");
        await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await UserAsync(db, owner, token);
            var labels = (Read<FollowedReleaseLabel[]>(await LatestAsync(db, LabelFollowsKind, Scope(user), token)) ?? []).ToList();
            var removed = labels.FirstOrDefault(item => item.MusicBrainzLabelId == id);
            var had = labels.RemoveAll(item => item.MusicBrainzLabelId == id) > 0;
            var result = removed;
            if (followed)
            {
                if (labels.Count >= MaximumLabels) throw new ArgumentException($"You can follow up to {MaximumLabels} labels. Unfollow one first.");
                labels.Add(result = label with { MusicBrainzLabelId = id, Name = label.Name.Trim() });
            }
            else if (!had) return null;
            await SaveAsync(db, user, LabelFollowsKind, Scope(user), labels.ToArray(), token);
            // A changed list is read again on the next check rather than waiting for tomorrow.
            var catalog = Read<LabelCatalog>(await LatestAsync(db, LabelCatalogKind, Scope(user), token));
            if (catalog != null)
                await SaveAsync(db, user, LabelCatalogKind, Scope(user), catalog with
                {
                    Status = "unknown",
                    Releases = followed ? catalog.Releases : catalog.Releases.Where(item => item.Label != removed?.Name).ToArray()
                }, token);
            if (followed) await EnsureScheduleAsync(db, user, token);
            await db.SaveChangesAsync(token);
            return result;
        }
        finally { Gate.Release(); }
    }

    /// <summary>Reads the last 60 days of official releases on the followed labels once a day, one MusicBrainz search per
    /// 40 labels. A failed check keeps the releases it had.</summary>
    public async Task RefreshLabelReleasesAsync(Guid owner, CancellationToken token = default)
    {
        if (musicBrainz == null) return;
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await UserAsync(db, owner, token);
        var labels = Read<FollowedReleaseLabel[]>(await LatestAsync(db, LabelFollowsKind, Scope(user), token)) ?? [];
        var previous = Read<LabelCatalog>(await LatestAsync(db, LabelCatalogKind, Scope(user), token));
        var today = Today;
        if (labels.Length == 0 || previous is { Status: "known" } && DateOnly.FromDateTime(previous.CheckedAt.UtcDateTime) == today) return;
        var byId = labels.ToDictionary(item => item.MusicBrainzLabelId, StringComparer.Ordinal);
        var found = new List<ReleaseSource>();
        int batches = 0, answered = 0;
        foreach (var batch in labels.Select(item => item.MusicBrainzLabelId).Chunk(UpcomingBatchSize))
        {
            batches++;
            var query = $"laid:({string.Join(" OR ", batch)}) AND date:[{today.AddDays(-60):yyyy-MM-dd} TO {today:yyyy-MM-dd}] AND status:official";
            try
            {
                for (var page = 0; page < UpcomingPages; page++)
                {
                    var result = await musicBrainz.SearchReleasesAsync(query, page * MusicBrainzService.SearchPageSize, token);
                    if (result == null) return;
                    found.AddRange((result.Releases ?? []).Select(release => LabelSource(release, byId)).OfType<ReleaseSource>());
                    if ((page + 1) * MusicBrainzService.SearchPageSize >= result.Count) break;
                }
                answered++;
            }
            catch (MusicBrainzLookupException exception)
            {
                logger?.LogInformation("MusicBrainz did not answer a label releases batch: {Code}", exception.Code);
            }
        }
        var complete = answered * 10 >= batches * 9;
        // One entry per release group: its earliest release, which is the one that came out first.
        var releases = complete ? found.GroupBy(item => item.Key).Select(group => group.OrderBy(item => item.ReleaseDate, StringComparer.Ordinal).First()).ToArray()
            : previous?.Releases ?? [];
        await Gate.WaitAsync(token);
        try
        {
            await SaveAsync(db, user, LabelCatalogKind, Scope(user), new LabelCatalog(clock.UtcNow, complete ? "known" : "partial", releases), token);
            await db.SaveChangesAsync(token);
        }
        finally { Gate.Release(); }
    }

    private static ReleaseSource? LabelSource(MusicBrainzRelease release, IReadOnlyDictionary<string, FollowedReleaseLabel> labels)
    {
        var group = release.ReleaseGroup;
        if (MusicBrainzService.NormalizeMbid(group?.Id) is not { } groupId || string.IsNullOrWhiteSpace(release.Title) ||
            !ReleaseInboxProjection.Dates(release.Date, out _, out _, out var precision)) return null;
        var label = release.LabelInfo?.Select(item => MusicBrainzService.NormalizeMbid(item.Label?.Id)).OfType<string>()
            .Select(id => labels.GetValueOrDefault(id)).FirstOrDefault(item => item != null);
        if (label == null) return null;
        var artist = string.Concat((release.ArtistCredit ?? []).Select(item => (item.Name ?? item.Artist?.Name ?? "") + (item.JoinPhrase ?? ""))).Trim();
        var secondary = (group!.SecondaryTypes ?? []).Select(item => item.Trim().ToLowerInvariant()).ToArray();
        var type = group.PrimaryType?.Trim().ToLowerInvariant() ?? "unknown";
        return new("musicbrainz", groupId, release.Title.Trim(), artist.Length == 0 ? label.Name : artist, release.Date, precision,
            type, null, "", allstarr.Core.Music.MusicAlbumReleases.NormalizeUpc(release.Barcode), [], ["musicbrainzalbum:" + groupId],
            secondary.Contains("compilation") ? "compilation" : null)
        { Label = label.Name };
    }

    private async Task<IEnumerable<ReleaseSource>> LabelSourcesAsync(AllstarrDbContext db, UserRecord user, CancellationToken token) =>
        Read<LabelCatalog>(await LatestAsync(db, LabelCatalogKind, Scope(user), token))?.Releases ?? [];
}
