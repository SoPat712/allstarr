using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Storage;
using allstarr.Services.Common;
using allstarr.Providers.MusicBrainz;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.NewReleases;

public sealed partial class NewReleasesService
{
    private const string UpcomingKind = "release-upcoming", PreAddsKind = "release-preadds", CalendarKind = "release-calendar";
    // MusicBrainz is asked about this many followed artists at once, this far ahead, so a household's follows cost a few
    // requests a day at its one-a-second pace.
    internal const int UpcomingBatchSize = 40, UpcomingDays = 90, UpcomingPages = 5;
    private const int PreAddGiveUpDays = 30;
    private sealed record UpcomingCatalog(DateTimeOffset CheckedAt, string Status, UpcomingRelease[] Releases);
    private sealed record PreAddedRelease(string Id, string Title, string Artist, string ReleaseDate, string? ProviderId,
        string? AlbumId, string? MusicBrainzReleaseGroupId, DateTimeOffset CreatedAt);
    // The feed id is a random, read-only address for one listener's calendar, not a sign-in.
    private sealed record ReleaseCalendarToken(string FeedId);

    private DateOnly Today => DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);

    /// <summary>Reads announced release groups of followed artists from MusicBrainz once a day. The saved list is
    /// replaced only when nine in ten batches answered, so an outage does not empty it.</summary>
    public async Task RefreshUpcomingAsync(Guid owner, CancellationToken token = default)
    {
        if (musicBrainz == null) return;
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await UserAsync(db, owner, token);
        var previous = Read<UpcomingCatalog>(await LatestAsync(db, UpcomingKind, Scope(user), token));
        var today = Today;
        if (previous != null && previous.Status == "known" && DateOnly.FromDateTime(previous.CheckedAt.UtcDateTime) == today) return;
        var follows = await FollowsAsync(db, user, token);
        var ids = follows.Select(item => MusicBrainzService.NormalizeMbid(item.MusicBrainzArtistId ?? item.LibraryMusicBrainzArtistId))
            .OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var found = new List<UpcomingRelease>();
        int batches = 0, answered = 0;
        foreach (var batch in ids.Chunk(UpcomingBatchSize))
        {
            batches++;
            var query = $"arid:({string.Join(" OR ", batch)}) AND firstreleasedate:[{today.AddDays(1):yyyy-MM-dd} TO {today.AddDays(UpcomingDays):yyyy-MM-dd}]" +
                " AND (primarytype:album OR primarytype:ep OR primarytype:single)";
            try
            {
                for (var page = 0; page < UpcomingPages; page++)
                {
                    var result = await musicBrainz.SearchReleaseGroupsAsync(query, page * MusicBrainzService.SearchPageSize, token);
                    // MusicBrainz is switched off for automatic use: the saved list stays as it is.
                    if (result == null) return;
                    found.AddRange((result.ReleaseGroups ?? []).Select(group => Upcoming(group, batch, today)).OfType<UpcomingRelease>());
                    if ((page + 1) * MusicBrainzService.SearchPageSize >= result.Count) break;
                }
                answered++;
            }
            catch (MusicBrainzLookupException exception)
            {
                logger?.LogInformation("MusicBrainz did not answer an upcoming releases batch: {Code}", exception.Code);
            }
        }
        var complete = answered * 10 >= batches * 9;
        var releases = complete ? found.DistinctBy(item => item.Id).ToArray() : previous?.Releases ?? [];
        if (previous != null && previous.Status == (complete ? "known" : "partial") &&
            previous.Releases.Select(item => item.Id).SequenceEqual(releases.Select(item => item.Id)) &&
            DateOnly.FromDateTime(previous.CheckedAt.UtcDateTime) == today) return;
        await Gate.WaitAsync(token);
        try
        {
            await SaveAsync(db, user, UpcomingKind, Scope(user), new UpcomingCatalog(clock.UtcNow, complete ? "known" : "partial", releases), token);
            await db.SaveChangesAsync(token);
        }
        finally { Gate.Release(); }
    }

    private static UpcomingRelease? Upcoming(MusicBrainzReleaseGroup group, IReadOnlyCollection<string> artists, DateOnly today)
    {
        if (MusicBrainzService.NormalizeMbid(group.Id) is not { } id || string.IsNullOrWhiteSpace(group.Title)) return null;
        // A year alone cannot be placed on a calendar, and a date already past is not upcoming.
        if (!ReleaseInboxProjection.Dates(group.FirstReleaseDate, out _, out var end, out var precision) || precision == "year" || end <= today) return null;
        var credit = group.ArtistCredit?.FirstOrDefault(item => MusicBrainzService.NormalizeMbid(item.Artist?.Id) is { } artist && artists.Contains(artist));
        if (credit == null) return null;
        var name = string.Concat(group.ArtistCredit!.Select(item => (item.Name ?? item.Artist?.Name ?? "") + (item.JoinPhrase ?? ""))).Trim();
        return new(Hash("upcoming:musicbrainz:" + id), group.Title.Trim(), name.Length == 0 ? credit.Artist!.Name ?? "" : name,
            group.FirstReleaseDate!, precision, group.PrimaryType?.Trim().ToLowerInvariant() ?? "unknown", "musicbrainz",
            MusicBrainzReleaseGroupId: id)
        {
            SecondaryTypes = (group.SecondaryTypes ?? []).Select(item => item.Trim().ToLowerInvariant()).ToArray(),
            ArtistMusicBrainzId = MusicBrainzService.NormalizeMbid(credit.Artist!.Id)
        };
    }

    /// <summary>Upcoming releases from the services' own catalogues and from MusicBrainz, one per release (the service's
    /// copy when both list it), with the same live, remix and compilation switches as the inbox.</summary>
    private async Task<IReadOnlyList<UpcomingRelease>> UpcomingAsync(AllstarrDbContext db, UserRecord user, IEnumerable<ReleaseSource> sources,
        IReadOnlyCollection<FollowedReleaseArtist> follows, ReleaseFollowRule household, CancellationToken token)
    {
        var today = Today;
        var fromServices = sources.DistinctBy(item => item.Key).Where(item => item.ExclusionReason is null or "compilation" &&
                ReleaseInboxProjection.Dates(item.ReleaseDate, out _, out var end, out var precision) && precision != "year" && end > today)
            .Select(item =>
            {
                ReleaseInboxProjection.Dates(item.ReleaseDate, out _, out _, out var precision);
                return new UpcomingRelease(Hash("upcoming:" + item.Key), item.Title, item.Artist, item.ReleaseDate!, precision,
                    item.ExclusionReason == "compilation" ? "compilation" : item.Type, item.ProviderId, item.ProviderId, item.AlbumId)
                { ArtistId = item.ArtistId, ArtistProviderId = item.ArtistProviderId };
            });
        var fromMusicBrainz = Read<UpcomingCatalog>(await LatestAsync(db, UpcomingKind, Scope(user), token))?.Releases
            .Where(item => ReleaseInboxProjection.Dates(item.ReleaseDate, out _, out var end, out _) && end > today) ?? [];
        var preAdded = (Read<PreAddedRelease[]>(await LatestAsync(db, PreAddsKind, Scope(user), token)) ?? [])
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        ReleaseFollowRule RuleFor(UpcomingRelease release) => (follows.FirstOrDefault(item => release.ArtistId != null &&
                item.ProviderId == release.ArtistProviderId && item.ArtistId == release.ArtistId) ??
            follows.FirstOrDefault(item => release.ArtistMusicBrainzId != null && string.Equals(
                item.MusicBrainzArtistId ?? item.LibraryMusicBrainzArtistId, release.ArtistMusicBrainzId, StringComparison.OrdinalIgnoreCase)) ??
            follows.FirstOrDefault(item => item.DisplayName.Equals(release.Artist, StringComparison.OrdinalIgnoreCase)))?.Rule ?? household;
        bool Shown(UpcomingRelease release)
        {
            var switches = RuleFor(release).Switches;
            if (!switches.IncludeLive && (ReleaseQuieting.IsLive(release.Title, release.Type) || release.SecondaryTypes.Contains("live"))) return false;
            if (!switches.IncludeRemixes && (ReleaseQuieting.IsRemix(release.Title, release.Type) || release.SecondaryTypes.Contains("remix"))) return false;
            return switches.IncludeCompilations || release.Type != "compilation" && !release.SecondaryTypes.Contains("compilation");
        }
        return fromServices.OrderBy(item => item.Source, StringComparer.Ordinal).Concat(fromMusicBrainz)
            .GroupBy(item => (FuzzyMatcher.NormalizeForMatching(item.Artist), ReleaseQuieting.BaseTitle(item.Title)))
            .Select(group =>
            {
                var first = group.First();
                var withId = group.FirstOrDefault(item => item.MusicBrainzReleaseGroupId != null)?.MusicBrainzReleaseGroupId;
                return first with
                {
                    MusicBrainzReleaseGroupId = first.MusicBrainzReleaseGroupId ?? withId,
                    ArtistMusicBrainzId = first.ArtistMusicBrainzId ?? group.Select(item => item.ArtistMusicBrainzId).FirstOrDefault(item => item != null),
                    PreAdded = group.Any(item => preAdded.Contains(item.Id))
                };
            })
            .Where(Shown)
            .OrderBy(item => item.ReleaseDate, StringComparer.Ordinal).ThenBy(item => item.Title, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Asks for an upcoming release to be added to the library on release day (or takes the request back).
    /// Returns null when the release is not upcoming for this listener (or, when taking back, was never asked for).</summary>
    public async Task<UpcomingRelease?> PreAddAsync(Guid owner, string upcomingId, bool add, CancellationToken token = default)
    {
        var release = (await ReadAsync(owner, token)).Upcoming.FirstOrDefault(item => item.Id == upcomingId);
        await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await UserAsync(db, owner, token);
            var list = (Read<PreAddedRelease[]>(await LatestAsync(db, PreAddsKind, Scope(user), token)) ?? []).ToList();
            var existing = list.FirstOrDefault(item => item.Id == upcomingId);
            if (add)
            {
                if (release == null) return null;
                if (existing == null)
                    list.Add(new(release.Id, release.Title, release.Artist, release.ReleaseDate, release.ProviderId, release.AlbumId,
                        release.MusicBrainzReleaseGroupId, clock.UtcNow));
            }
            else
            {
                if (existing == null) return release;
                list.Remove(existing);
            }
            if (add && existing != null) return release! with { PreAdded = true };
            await SaveAsync(db, user, PreAddsKind, Scope(user), list.ToArray(), token);
            await db.SaveChangesAsync(token);
            var answer = release ?? new UpcomingRelease(existing!.Id, existing.Title, existing.Artist, existing.ReleaseDate, "day", "unknown",
                existing.ProviderId ?? "musicbrainz", existing.ProviderId, existing.AlbumId, existing.MusicBrainzReleaseGroupId);
            return answer with { PreAdded = add };
        }
        finally { Gate.Release(); }
    }

    /// <summary>Queues the addition of each asked-for release that has come out, matched by its service album or by
    /// artist and title; one that has not appeared a month after its date is let go.</summary>
    private async Task<int> QueuePreAddsAsync(AllstarrDbContext db, UserRecord user, ReleaseInbox inbox, CancellationToken token)
    {
        if (jobs == null) return 0;
        var row = await LatestAsync(db, PreAddsKind, Scope(user), token);
        var list = Read<PreAddedRelease[]>(row);
        if (list is not { Length: > 0 }) return 0;
        var released = inbox.Entries.SelectMany(item => item.Editions.Prepend(item)).ToArray();
        var keep = new List<PreAddedRelease>();
        var queued = 0;
        foreach (var wanted in list)
        {
            var match = released.FirstOrDefault(entry => wanted.ProviderId != null && wanted.AlbumId != null &&
                    entry.Sources.Any(source => source.ProviderId == wanted.ProviderId && source.AlbumId == wanted.AlbumId)) ??
                released.FirstOrDefault(entry => FuzzyMatcher.NormalizeForMatching(entry.Artist) == FuzzyMatcher.NormalizeForMatching(wanted.Artist) &&
                    ReleaseQuieting.BaseTitle(entry.Title) == ReleaseQuieting.BaseTitle(wanted.Title));
            if (match != null)
            {
                await QueueAdditionAsync(user.Id, match, token);
                queued++;
                continue;
            }
            if (!ReleaseInboxProjection.Dates(wanted.ReleaseDate, out _, out var end, out _) || end.AddDays(PreAddGiveUpDays) >= Today)
                keep.Add(wanted);
        }
        if (keep.Count != list.Length) await SaveAsync(db, user, PreAddsKind, Scope(user), keep.ToArray(), token);
        return queued;
    }

    /// <summary>The listener's private calendar token, made on first use; resetting replaces it, so the old address stops working.</summary>
    public async Task<string> CalendarTokenAsync(Guid owner, bool reset, CancellationToken token = default)
    {
        await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await UserAsync(db, owner, token);
            var current = Read<ReleaseCalendarToken>(await LatestAsync(db, CalendarKind, Scope(user), token));
            if (current != null && !reset) return current.FeedId;
            var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            await SaveAsync(db, user, CalendarKind, Scope(user), new ReleaseCalendarToken(value), token);
            await db.SaveChangesAsync(token);
            return value;
        }
        finally { Gate.Release(); }
    }

    /// <summary>The calendar's path on the music port and, when the music address is known (the public listener address
    /// setting, else the address the request came in on), its full address.</summary>
    public async Task<ReleaseCalendarAddress> CalendarAddressAsync(Guid owner, bool reset, string? requestBase, CancellationToken token = default)
    {
        var path = $"/allstarr/v1/calendar/{await CalendarTokenAsync(owner, reset, token)}.ics";
        var configured = (await settings.GetAsync(allstarr.Core.Settings.PublicListenerAddress.Key, token))?.NormalizedValue?.Trim();
        var baseAddress = string.IsNullOrEmpty(configured) ? requestBase : configured;
        return new(path, string.IsNullOrEmpty(baseAddress) ? null : baseAddress.TrimEnd('/') + path);
    }

    /// <summary>The calendar feed for a token, or null when no enabled listener's current token matches.</summary>
    public async Task<string?> CalendarAsync(string calendarToken, CancellationToken token = default)
    {
        if (calendarToken.Length is < 40 or > 64 || !calendarToken.All(item => char.IsAsciiLetterOrDigit(item) || item is '-' or '_')) return null;
        await using var db = await factory.CreateDbContextAsync(token);
        var rows = await ReleaseRows(db).Where(item => item.ResourceKind == CalendarKind)
            .Select(item => new { item.OwnerUserId, item.ExternalIdHash, item.RetrievedAt, item.SnapshotVersion, item.PayloadJson }).ToArrayAsync(token);
        var presented = Encoding.UTF8.GetBytes(calendarToken);
        var owner = rows.GroupBy(item => item.ExternalIdHash)
            .Select(group => group.OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion).First())
            .FirstOrDefault(item => System.Text.Json.JsonSerializer.Deserialize<ReleaseCalendarToken>(item.PayloadJson) is { } saved &&
                CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(saved.FeedId), presented))?.OwnerUserId;
        if (owner == null || !await db.Users.AnyAsync(item => item.Id == owner && item.Enabled, token)) return null;
        return ReleaseCalendarFeed.Write(await ReadAsync(owner.Value, token), clock.UtcNow);
    }
}
