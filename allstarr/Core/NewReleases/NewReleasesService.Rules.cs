using System.Globalization;
using allstarr.Core.Capabilities;
using allstarr.Core.Jobs;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;

namespace allstarr.Core.Releases;

public sealed partial class NewReleasesService
{
    private const string NoticesKind = "release-notices", RuleAdditionsKind = "release-rule-additions";
    /// <summary>Releases are new for this many days after their date, so one that reaches a catalogue a few days late
    /// is still announced and added on the next check.</summary>
    internal const int NewReleaseOverlapDays = 14;
    private sealed record ReleaseLedger(string[] Keys);

    internal async Task<ReleaseFollowRule> HouseholdRuleAsync(CancellationToken token)
    {
        var values = await settings.GetManyAsync([ReleaseSettingKeys.NewReleaseAction, ReleaseSettingKeys.AddTypes,
            ReleaseSettingKeys.IncludeLive, ReleaseSettingKeys.IncludeRemixes, ReleaseSettingKeys.IncludeCompilations], token);
        object? Value(string key) => values != null && values.TryGetValue(key, out var setting) ? setting.Value : null;
        var types = Value(ReleaseSettingKeys.AddTypes) is string[] list ? ReleaseFollowRule.AllTypes.Where(list.Contains).ToArray() : [];
        return new(Value(ReleaseSettingKeys.NewReleaseAction) as string == ReleaseFollowRule.AddToLibrary ? ReleaseFollowRule.AddToLibrary : ReleaseFollowRule.Notify,
            types.Length == 0 ? ReleaseFollowRule.AllTypes : types, Value(ReleaseSettingKeys.IncludeLive) is true,
            Value(ReleaseSettingKeys.IncludeRemixes) is true, Value(ReleaseSettingKeys.IncludeCompilations) is true);
    }

    /// <summary>The follow a release came from: the credited service artist, else the same name.</summary>
    internal static FollowedReleaseArtist? FollowFor(ReleaseInboxEntry entry, IReadOnlyCollection<FollowedReleaseArtist> follows)
    {
        var source = ReleaseInboxProjection.PrimarySource(entry.Sources);
        return follows.FirstOrDefault(item => source.ArtistId != null && item.ProviderId == (source.ArtistProviderId ?? source.ProviderId) &&
                item.ArtistId == source.ArtistId) ??
            follows.FirstOrDefault(item => item.DisplayName.Equals(source.Artist, StringComparison.OrdinalIgnoreCase));
    }

    private static bool SameFollow(FollowedReleaseArtist item, string providerId, string artistId, string? libraryArtistId) =>
        libraryArtistId != null ? SameLibraryId(item.LibraryArtistId, libraryArtistId)
            : item.LibraryArtistId == null && item.ProviderId == providerId && item.ArtistId == artistId;

    /// <summary>Sets or clears (null: household default) the rule for one of the listener's follows.</summary>
    public async Task<FollowedReleaseArtist> SetRuleAsync(Guid owner, string providerId, string artistId, string? libraryArtistId,
        ReleaseFollowRule? rule, CancellationToken token = default)
    {
        rule = rule?.Validated();
        await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await UserAsync(db, owner, token);
            var follows = (await FollowsAsync(db, user, token)).ToList();
            var index = follows.FindIndex(item => SameFollow(item, providerId, artistId, libraryArtistId));
            if (index < 0) throw new KeyNotFoundException("The artist is not followed.");
            var current = follows[index];
            // Adding starts from the moment it is switched on; an earlier release is never pulled in by it.
            var since = rule?.Action == ReleaseFollowRule.AddToLibrary
                ? current.Rule?.Action == ReleaseFollowRule.AddToLibrary ? current.RuleSince ?? clock.UtcNow : clock.UtcNow : (DateTimeOffset?)null;
            var before = await ReadForEventAsync(owner, token);
            follows[index] = current with { Rule = rule, RuleSince = since };
            await SaveAsync(db, user, FollowsKind, Scope(user), follows.ToArray(), token);
            await db.SaveChangesAsync(token);
            await PublishInboxChangeAsync(owner, before, token);
            return follows[index];
        }
        finally { Gate.Release(); }
    }

    /// <summary>What a rule would have added from the artist's releases of the last year, read live from its service.</summary>
    public async Task<ReleaseRulePreview> PreviewRuleAsync(Guid owner, string providerId, string artistId, string? libraryArtistId,
        ReleaseFollowRule? requested, CancellationToken token = default, BackendLibraryAccessContext? library = null)
    {
        var follow = (await ListAsync(owner, token)).FirstOrDefault(item => SameFollow(item, providerId, artistId, libraryArtistId))
            ?? throw new KeyNotFoundException("The artist is not followed.");
        var rule = requested?.Validated() ?? follow.Rule ?? await HouseholdRuleAsync(token);
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await UserAsync(db, owner, token);
        var route = await RouteAsync(user, follow, token);
        if (route == null) return new(rule, [], [], "unavailable");
        var outcome = await route.Implementation.GetArtistAlbumsAsync(route.Context,
            new(new(route.Context.ProviderId, ProviderResourceKind.Artist, follow.ArtistId), new(200)));
        if (!outcome.IsSuccess) return new(rule, [], [], "unavailable");
        var sources = outcome.RequireValue().Items.Where(album => album.Id.ProviderId == route.Context.ProviderId)
            .Select(album => ReleaseInboxProjection.From(album, follow));
        var entries = ReleaseInboxProjection.Group(sources, clock.UtcNow, 366).Select(item => ReleaseQuieting.Switch(item, rule.Switches)).ToArray();
        var listed = entries.Where(item => item.ExclusionReason == null).ToArray();
        var singles = listed.Where(item => item.Type == "single").ToArray();
        var owned = await LibrarySongsAsync(db, library, singles.SelectMany(ReleaseQuieting.Songs), token);
        var covered = singles.Where(item => ReleaseQuieting.Covered(item, listed, owned)).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var shown = ReleaseQuieting.CollapseEditions(listed.Where(item => !covered.Contains(item.Id)));
        static ReleaseRulePreviewItem Item(ReleaseInboxEntry entry, string? reason = null) => new(entry.Title, entry.Type, entry.ReleaseDate, reason);
        var skipped = shown.Where(item => !rule.Adds(item.Type)).Select(item => Item(item, "type"))
            .Concat(shown.SelectMany(item => item.Editions).Select(item => Item(item, "edition")))
            .Concat(listed.Where(item => covered.Contains(item.Id)).Select(item => Item(item, "covered")))
            .Concat(entries.Where(item => item.ExclusionReason != null).Select(item => Item(item, item.ExclusionReason)));
        return new(rule, shown.Where(item => rule.Adds(item.Type)).Select(item => Item(item)).ToArray(),
            skipped.OrderByDescending(item => item.ReleaseDate, StringComparer.Ordinal).ToArray(), "known");
    }

    /// <summary>After a check: announces releases from the last two weeks that were not announced before, and queues
    /// an addition for each one a rule says to add. The first check only remembers what is there.</summary>
    public async Task ActOnNewReleasesAsync(Guid owner, CancellationToken token = default)
    {
        BackendLibraryAccessContext? library = null;
        if (libraryAccess != null)
            try { library = await libraryAccess.ResolveUserAsync(owner, token); }
            catch (Exception exception) when (exception is not OperationCanceledException) { }
        var inbox = await ReadAsync(owner, token, library);
        var follows = inbox.Coverage.Select(item => item.Artist).ToArray();
        var household = await HouseholdRuleAsync(token);
        var today = DateOnly.FromDateTime(clock.UtcNow.UtcDateTime);
        var recent = inbox.Entries.Where(item => ExactDay(item.ReleaseDate) is { } day && day <= today &&
            day >= today.AddDays(-NewReleaseOverlapDays)).ToArray();
        var present = inbox.Entries.Concat(inbox.Excluded).SelectMany(item => item.Editions.Prepend(item))
            .SelectMany(item => item.Sources).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        ReleaseInboxEntry[] fresh;
        var adding = new List<ReleaseInboxEntry>();
        bool announce;
        await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await UserAsync(db, owner, token);
            var noticesRow = await LatestAsync(db, NoticesKind, Scope(user), token);
            announce = noticesRow != null;
            var noticed = (Read<ReleaseLedger>(noticesRow)?.Keys ?? []).ToHashSet(StringComparer.Ordinal);
            var added = (Read<ReleaseLedger>(await LatestAsync(db, RuleAdditionsKind, Scope(user), token))?.Keys ?? []).ToHashSet(StringComparer.Ordinal);
            fresh = recent.Where(item => !item.Sources.Any(source => noticed.Contains(source.Key))).ToArray();
            foreach (var entry in recent)
            {
                if (jobs == null || FollowFor(entry, follows) is not { } follow || entry.Sources.Any(source => added.Contains(source.Key))) continue;
                var rule = follow.Rule ?? household;
                if (rule.Action != ReleaseFollowRule.AddToLibrary || !rule.Adds(entry.Type)) continue;
                if (follow.Rule != null && follow.RuleSince is { } since && ExactDay(entry.ReleaseDate) < DateOnly.FromDateTime(since.UtcDateTime)) continue;
                adding.Add(entry);
            }
            await QueuePreAddsAsync(db, user, inbox, token);
            if (fresh.Length > 0 || adding.Count > 0 || !announce)
            {
                foreach (var entry in adding)
                {
                    await QueueAdditionAsync(owner, entry, token);
                    added.UnionWith(entry.Sources.Select(source => source.Key));
                }
                // Only what is still in the inbox is remembered, so the lists stay as small as the inbox.
                noticed.UnionWith(recent.SelectMany(item => item.Sources).Select(source => source.Key));
                await SaveAsync(db, user, NoticesKind, Scope(user), new ReleaseLedger(noticed.Where(present.Contains).Order(StringComparer.Ordinal).ToArray()), token);
                if (adding.Count > 0)
                    await SaveAsync(db, user, RuleAdditionsKind, Scope(user), new ReleaseLedger(added.Where(present.Contains).Order(StringComparer.Ordinal).ToArray()), token);
            }
            await db.SaveChangesAsync(token);
        }
        finally { Gate.Release(); }
        if (!announce || notifications == null) return;
        foreach (var entry in fresh) await notifications.NewReleaseAsync(Notice(owner, entry), token);
    }

    internal static ReleaseNotice Notice(Guid owner, ReleaseInboxEntry entry)
    {
        var source = ReleaseInboxProjection.PrimarySource(entry.Sources);
        return new(owner, entry.Id, entry.Title, entry.Artist, entry.Type, entry.ReleaseDate, source.ProviderId, source.AlbumId);
    }

    // One job per listener and release, however often it is queued.
    private Task<DurableJobEnqueueResult> QueueAdditionAsync(Guid owner, ReleaseInboxEntry entry, CancellationToken token)
    {
        var notice = Notice(owner, entry);
        return jobs!.EnqueueAsync(new DurableJobEnqueueRequest<ReleaseNotice>(ReleaseAdditionJob.Type,
            ReleaseAdditionJob.RequestKey(owner, notice.ProviderId, notice.AlbumId), notice, owner, Priority: -10,
            CorrelationId: "releases"), token);
    }

    internal static DateOnly? ExactDay(string? value) => value is { Length: 10 } &&
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
}
