using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using allstarr.Services.Common;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Intelligence;

/// <summary>A listener's correction of one play: the song it was, and when. Fields left out stay as recorded.</summary>
public sealed record ListeningPlayEdit(string? Title = null, string? Artist = null, string? Album = null, DateTimeOffset? PlayedAt = null);

public sealed record ListeningPlayRow(Guid Id, string? Title, string? Artist, string? Album, DateTimeOffset PlayedAt,
    string Source, bool Matched);

public sealed record ListeningPlayPage(IReadOnlyList<ListeningPlayRow> Plays, DateTimeOffset? Next);

/// <summary>
/// One play at a time: list a listener's plays, correct one, or remove one. Stats, taste and mixes read the plays again
/// afterwards; a corrected song is matched again by the history matcher.
/// </summary>
public sealed class ListeningHistoryEdits(IDbContextFactory<AllstarrDbContext> factory, DurableJobQueue jobs, IPlatformClock clock,
    ListeningStatsService? stats = null)
{
    /// <summary>A play another app reports within this long of one Allstarr heard itself is the same play.</summary>
    public static readonly TimeSpan OwnPlayWindow = TimeSpan.FromMinutes(10);
    private static readonly DateTimeOffset Earliest = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task<ListeningPlayPage> ListAsync(IntelligenceScope scope, int limit, DateTimeOffset? before, CancellationToken token)
    {
        if (limit is < 1 or > 200) throw new ArgumentException("Invalid play limit.");
        await using var db = await factory.CreateDbContextAsync(token);
        var query = ListeningStatsService.CountedPlays(db, scope);
        if (before is { } cursor) query = query.Where(item => (item.ListenedAt ?? item.StartedAt) < cursor);
        var rows = await query.OrderByDescending(item => item.ListenedAt ?? item.StartedAt).Take(limit + 1)
            .Select(item => new ListeningPlayRow(item.Id, item.Title, item.Artist, item.Album, (item.ListenedAt ?? item.StartedAt)!.Value,
                item.SourceKind, item.CanonicalRecordingId != null))
            .ToListAsync(token);
        var more = rows.Count > limit;
        if (more) rows.RemoveAt(rows.Count - 1);
        return new(rows, more ? rows[^1].PlayedAt : null);
    }

    public async Task<bool> RemoveAsync(IntelligenceScope scope, Guid playId, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var play = await Scoped(db, scope).SingleOrDefaultAsync(item => item.Id == playId, token);
        if (play == null) return false;
        await db.Set<PlaybackDeliveryCheckpointEntity>().Where(item => item.OwnerUserId == scope.OwnerUserId &&
            item.OccurrenceKey == play.OccurrenceKey).ExecuteDeleteAsync(token);
        db.ListeningEvents.Remove(play);
        await RefreshMixesAsync(db, scope, $"play-removed:{playId:N}", token);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        stats?.HistoryEdited(scope.OwnerUserId);
        return true;
    }

    public async Task<ListeningPlayRow?> EditAsync(IntelligenceScope scope, Guid playId, ListeningPlayEdit edit, CancellationToken token)
    {
        var title = Text(edit.Title, true);
        var artist = Text(edit.Artist, true);
        var album = Text(edit.Album, false);
        if (title == null && artist == null && edit.Album == null && edit.PlayedAt == null)
            throw new ArgumentException("Name what changed.");
        if (edit.PlayedAt is { } at && (at < Earliest || at > clock.UtcNow.AddMinutes(5)))
            throw new ArgumentException("The play time is out of range.");
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var play = await Scoped(db, scope).SingleOrDefaultAsync(item => item.Id == playId, token);
        if (play == null) return null;
        var song = title != null && title != play.Title || artist != null && artist != play.Artist ||
            edit.Album != null && album != play.Album;
        if (song)
        {
            play.Title = title ?? play.Title;
            play.Artist = artist ?? play.Artist;
            if (edit.Album != null) play.Album = album;
            // The recorded song was wrong, so nothing tied to it still holds; the history matcher matches the corrected words.
            play.TrackReference = "edited:" + ListeningHistoryImportService.Hash($"{play.Title}\u001f{play.Artist}\u001f{play.Album}");
            play.CanonicalRecordingId = null;
            play.LibraryTrackId = null;
            play.ProviderId = null;
            play.ProviderAccountId = null;
            play.ProviderTrackIdentityId = null;
            play.ProviderTrackReference = null;
            play.RecordingMusicBrainzId = null;
            play.Isrc = null;
            play.AlbumArtist = null;
            play.TrackNumber = null;
            play.MusicBrainzEnrichmentState = default;
            play.MusicBrainzFactsJson = null;
            play.MusicBrainzEnrichedAt = null;
            play.MusicBrainzEnrichmentConfidence = null;
            play.MusicBrainzSourceRevision = null;
        }
        if (edit.PlayedAt is { } playedAt)
        {
            var shift = playedAt - (play.ListenedAt ?? play.StartedAt ?? playedAt);
            if (play.ListenedAt != null) play.ListenedAt = playedAt;
            if (play.StartedAt != null) play.StartedAt += shift;
        }
        play.UpdatedAt = clock.UtcNow;
        play.Revision++;
        await RefreshMixesAsync(db, scope, $"play-edited:{playId:N}:{play.Revision}", token);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        if (song) await ListeningHistoryResolution.EnqueueAsync(factory, jobs, scope, clock.UtcNow, token);
        stats?.HistoryEdited(scope.OwnerUserId);
        return new(play.Id, play.Title, play.Artist, play.Album, (play.ListenedAt ?? play.StartedAt)!.Value, play.SourceKind,
            play.CanonicalRecordingId != null);
    }

    /// <summary>Whether Allstarr itself heard this song within <see cref="OwnPlayWindow"/> of the given time.</summary>
    public async Task<bool> HeardHereAsync(IntelligenceScope scope, string title, string artist, string? isrc, string? recordingMbid,
        DateTimeOffset at, CancellationToken token)
    {
        var from = at - OwnPlayWindow;
        var to = at + OwnPlayWindow;
        await using var db = await factory.CreateDbContextAsync(token);
        var nearby = await Scoped(db, scope).AsNoTracking().Where(item => item.SourceKind == "protocol" &&
                (item.StartedAt >= from && item.StartedAt <= to || item.ListenedAt >= from && item.ListenedAt <= to))
            .Select(item => new { item.Title, item.Artist, item.Isrc, item.RecordingMusicBrainzId })
            .Take(200).ToListAsync(token);
        var name = Key(title);
        var main = Key(FuzzyMatcher.SplitCredits(artist).FirstOrDefault());
        return nearby.Any(play =>
            isrc != null && string.Equals(play.Isrc, isrc, StringComparison.OrdinalIgnoreCase) ||
            recordingMbid != null && string.Equals(play.RecordingMusicBrainzId, recordingMbid, StringComparison.OrdinalIgnoreCase) ||
            name.Length > 0 && main.Length > 0 && Key(play.Title) == name && Key(FuzzyMatcher.SplitCredits(play.Artist).FirstOrDefault()) == main);
    }

    private static string Key(string? value) => FuzzyMatcher.NormalizeForMatching(FuzzyMatcher.StripDecorators(value ?? ""));

    private static IQueryable<ListeningEventRecord> Scoped(AllstarrDbContext db, IntelligenceScope scope) =>
        db.ListeningEvents.Where(item => item.OwnerUserId == scope.OwnerUserId && item.Protocol == scope.Protocol &&
            item.BackendInstanceId == scope.BackendInstanceId);

    private async Task RefreshMixesAsync(AllstarrDbContext db, IntelligenceScope scope, string key, CancellationToken token)
    {
        if (await db.ExternalMetadataSnapshots.AnyAsync(item => item.OwnerUserId == scope.OwnerUserId && item.Protocol == scope.Protocol &&
                item.BackendInstanceId == scope.BackendInstanceId && item.ResourceKind == "personal-mixes", token))
            await jobs.EnqueueInExistingTransactionAsync(db, new DurableJobEnqueueRequest<Guid>(Music.PersonalMixService.JobType,
                key, Guid.Empty, scope.OwnerUserId, Priority: -100), token);
    }

    private static string? Text(string? value, bool required)
    {
        if (value == null) return null;
        var trimmed = value.Trim();
        if (trimmed.Length == 0) return required ? throw new ArgumentException("A title and artist cannot be empty.") : null;
        if (trimmed.Length > 500 || trimmed.Any(char.IsControl)) throw new ArgumentException("The text is too long or invalid.");
        return trimmed;
    }
}
