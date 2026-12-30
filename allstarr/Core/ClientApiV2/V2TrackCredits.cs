using System.ComponentModel;
using System.Text.Json.Serialization;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Providers.MusicBrainz;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ClientApiV2;

/// <summary>Songs this track samples or covers, and the songs that sample or cover it, from MusicBrainz.</summary>
public sealed record V2TrackCreditsView(
    [property: JsonPropertyName("samples"), Description("Recordings this track samples.")] IReadOnlyList<V2CreditTrack> Samples,
    [property: JsonPropertyName("sampledBy"), Description("Recordings that sample this track.")] IReadOnlyList<V2CreditTrack> SampledBy,
    [property: JsonPropertyName("covers"), Description("When this track is a cover: the original recordings of the song it covers.")] IReadOnlyList<V2CreditTrack> Covers,
    [property: JsonPropertyName("coveredBy"), Description("When this track is an original: cover recordings of its song.")] IReadOnlyList<V2CreditTrack> CoveredBy);

/// <summary>A related recording. <c>trackId</c> is set when Allstarr knows the recording, in the library or from a service.</summary>
public sealed record V2CreditTrack(
    [property: JsonPropertyName("trackId"), Description("A track id to read or play, or null when Allstarr does not know this recording.")] string? TrackId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artist")] string? Artist,
    [property: JsonPropertyName("musicbrainzRecording")] string MusicBrainzRecording);

/// <summary>
/// Reads the credits view. MusicBrainz is asked at its usual pace and through its cache: one read for the recording's
/// relationships and, when it performs a work, one for that work's other recordings.
/// </summary>
public sealed class V2TrackCredits(IMusicBrainzCatalogClient musicBrainz, ITrackIdentityService identities,
    IDbContextFactory<AllstarrDbContext> factory)
{
    public const int MaximumPerList = 20;
    private const string Samples = "samples material";
    private const string Performance = "performance";

    /// <summary>Null when the track has no MusicBrainz recording to ask about.</summary>
    public async Task<V2TrackCreditsView?> ReadAsync(ProtocolExecutionContext execution, V2Track track, string source)
    {
        var token = execution.CancellationToken;
        var mbid = await RecordingAsync(execution, track, source);
        if (mbid == null) return null;
        var recording = await musicBrainz.LookupRecordingRelationsAsync(mbid, token);
        if (recording == null) return null;
        var relations = recording.Relations ?? [];
        var samples = Related(relations.Where(item => item.Type == Samples && item.Direction == "forward"));
        var sampledBy = Related(relations.Where(item => item.Type == Samples && item.Direction == "backward"));
        var covers = new List<MusicBrainzRelatedRecording>();
        var coveredBy = new List<MusicBrainzRelatedRecording>();
        // A recording usually performs one work; a medley performs several and is credited against the first two.
        foreach (var performance in relations.Where(item => item.Type == Performance && item.Work?.Id != null).Take(2))
        {
            var isCover = performance.Attributes?.Contains("cover", StringComparer.OrdinalIgnoreCase) == true;
            var work = await musicBrainz.LookupWorkRecordingsAsync(performance.Work!.Id!, token);
            var others = (work?.Relations ?? []).Where(item => item.Type == Performance && item.Recording?.Id is { } id &&
                !string.Equals(id, mbid, StringComparison.OrdinalIgnoreCase)).ToArray();
            // A cover lists the originals it covers; an original lists the covers of its song.
            (isCover ? covers : coveredBy).AddRange(others.Where(item =>
                (item.Attributes?.Contains("cover", StringComparer.OrdinalIgnoreCase) == true) != isCover).Select(item => item.Recording!));
        }
        var all = samples.Concat(sampledBy).Concat(covers).Concat(coveredBy).ToArray();
        var known = await KnownAsync(execution, all.Select(item => item.Id!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), token);
        return new(Project(samples, known), Project(sampledBy, known), Project(covers, known), Project(coveredBy, known));
    }

    private async Task<string?> RecordingAsync(ProtocolExecutionContext execution, V2Track track, string source)
    {
        if (MusicBrainzService.NormalizeMbid(track.ExternalIds.GetValueOrDefault("musicbrainzRecording")) is { } tagged) return tagged;
        CanonicalRecordingIdentity? identity = null;
        try { identity = await identities.ResolveRecordingAsync(execution.RequireActor(), source, execution.CancellationToken); }
        catch (Exception error) when (error is ArgumentException or KeyNotFoundException or UnauthorizedAccessException) { }
        if (MusicBrainzService.NormalizeMbid(identity?.MusicBrainzRecordingId) is { } linked) return linked;
        var isrc = MusicBrainzService.NormalizeIsrc(track.ExternalIds.GetValueOrDefault("isrc") ?? identity?.Isrc);
        return isrc == null ? null : MusicBrainzService.NormalizeMbid((await musicBrainz.LookupByIsrcAsync(isrc, execution.CancellationToken))?.Id);
    }

    private static List<MusicBrainzRelatedRecording> Related(IEnumerable<MusicBrainzRelation> relations) =>
        relations.Select(item => item.Recording).OfType<MusicBrainzRelatedRecording>().ToList();

    private static V2CreditTrack[] Project(IEnumerable<MusicBrainzRelatedRecording> recordings, IReadOnlyDictionary<string, string> known) =>
        recordings.Where(item => MusicBrainzService.NormalizeMbid(item.Id) != null && !string.IsNullOrWhiteSpace(item.Title))
            .DistinctBy(item => MusicBrainzService.NormalizeMbid(item.Id))
            // Known songs first, so an app can show the ones it can play at the top.
            .OrderBy(item => known.ContainsKey(MusicBrainzService.NormalizeMbid(item.Id)!) ? 0 : 1)
            .Take(MaximumPerList)
            .Select(item =>
            {
                var id = MusicBrainzService.NormalizeMbid(item.Id)!;
                return new V2CreditTrack(known.GetValueOrDefault(id), item.Title!.Trim(), Credit(item), id);
            }).ToArray();

    private static string? Credit(MusicBrainzRelatedRecording recording)
    {
        var text = string.Concat(recording.ArtistCredit?.Select(credit =>
            (credit.Name ?? credit.Artist?.Name ?? string.Empty) + (credit.JoinPhrase ?? string.Empty)) ?? []).Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>The track id of each recording Allstarr already knows, by its MusicBrainz id.</summary>
    private async Task<IReadOnlyDictionary<string, string>> KnownAsync(ProtocolExecutionContext execution, string[] mbids, CancellationToken token)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ids = mbids.Select(MusicBrainzService.NormalizeMbid).OfType<string>().Distinct().ToArray();
        if (ids.Length == 0) return result;
        await using var db = await factory.CreateDbContextAsync(token);
        foreach (var row in await db.RecordingIdentifiers.AsNoTracking()
                     .Where(item => item.Kind == RecordingIdentifierKinds.MusicBrainz && ids.Contains(item.Value))
                     .Select(item => new { item.Value, item.RecordingId }).ToArrayAsync(token))
            result.TryAdd(row.Value, V2Ids.Track(row.RecordingId));
        // A library song tagged with the recording but not yet tied to one plays by its library id.
        if (execution.RequireActor().EffectiveUserId is { } listener && ids.Any(id => !result.ContainsKey(id)))
            foreach (var row in await db.LibraryTracks.AsNoTracking()
                         .Where(item => item.OwnerUserId == listener && item.MusicBrainzRecordingId != null && ids.Contains(item.MusicBrainzRecordingId) &&
                             item.IndexedAt != LibraryTrackRecord.Gone)
                         .Select(item => new { item.MusicBrainzRecordingId, item.CanonicalRecordingId, item.BackendItemId }).ToArrayAsync(token))
                result.TryAdd(row.MusicBrainzRecordingId!, row.CanonicalRecordingId is { } recording ? V2Ids.Track(recording) : V2Ids.TrackSource(row.BackendItemId));
        return result;
    }
}
