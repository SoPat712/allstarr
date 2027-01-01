using System.Text.Json;
using allstarr.Core.Storage;
using allstarr.Services.Common;

namespace allstarr.Core.Matching;

internal static class LocalCopyPreference
{
    internal static bool KnownRecordingMatches(ExternalTrackMatchSnapshot source, LocalTrackMatchCandidate candidate,
        int durationToleranceSeconds = 8) =>
        (string.IsNullOrWhiteSpace(source.Isrc) || string.IsNullOrWhiteSpace(candidate.Isrc) ||
         FuzzyMatcher.IdentifiersEqual(source.Isrc, candidate.Isrc)) &&
        (string.IsNullOrWhiteSpace(TrackMatchSignals.RecordingIdentity(source)) ||
         string.IsNullOrWhiteSpace(TrackMatchSignals.RecordingIdentity(candidate)) ||
         FuzzyMatcher.IdentifiersEqual(TrackMatchSignals.RecordingIdentity(source), TrackMatchSignals.RecordingIdentity(candidate))) &&
        (source.MusicBrainzRecordingIsrcs is not { Count: > 0 } || string.IsNullOrWhiteSpace(candidate.Isrc) ||
         TrackMatchSignals.MusicBrainzIsrcMatches(source, candidate) || FuzzyMatcher.IdentifiersEqual(source.Isrc, candidate.Isrc)) &&
        (!source.IsExplicit.HasValue || !TrackMatchSignals.Explicitness(candidate).HasValue ||
         source.IsExplicit == TrackMatchSignals.Explicitness(candidate)) &&
        (!TrackMatchSignals.DurationMismatch(source, candidate, durationToleranceSeconds) ||
         TrackMatchSignals.MusicBrainzIsrcMatches(source, candidate) && TrackMatchSignals.ExactRecordingFieldsMatch(source, candidate) ||
         TrackMatchSignals.WeakDurationIdentityMatches(source, candidate) && TrackMatchSignals.WeakDurationAlbumMatches(source, candidate)) &&
        TrackMatchSignals.RecordingVersionsMatch(source, candidate, durationToleranceSeconds);

    // Files often leave out a guest, and a clean version or a re-release has a code of its own, so neither alone makes it
    // another song. Both together leave that open, unless the two are the same track of one album.
    internal static bool GuestUnderAnotherCode(string? isrc, string title, string artist, string? album, LibraryTrackRecord track) =>
        isrc != null && TrackMatchDecisionEngine.SameAlbumEdition(album, track.Album) != true && LibraryIndexService.CleanIsrc(track.Isrc ?? track.FileIsrc) is { } fileIsrc && fileIsrc != isrc &&
        TrackMatchSignals.OnlyOneNamesAGuest(title, artist, track.Title, track.Artist);

    internal static int FormatRank(string? format) => format?.ToLowerInvariant() switch
    {
        ".flac" or ".wav" or ".wave" or ".aiff" or ".aif" or ".ape" or ".wv" => 2,
        ".mp3" or ".aac" or ".ogg" or ".opus" or ".wma" => 0,
        _ => 1
    };

    internal static LocalTrackMatchCandidate ToCandidate(LibraryTrackRecord track)
    {
        IReadOnlyDictionary<string, string>? providers = null;
        try { providers = JsonSerializer.Deserialize<Dictionary<string, string>>(track.ProviderIdsJson); }
        catch (JsonException) { }
        return new(track.Id, track.OwnerUserId, track.BackendInstanceId, track.BackendLibraryId,
            track.BackendItemId, track.CanonicalRecordingId, track.Title, track.Artist, track.Album,
            track.AlbumArtist, track.DurationMilliseconds is > 0 ? track.DurationMilliseconds : null,
            track.Isrc, track.MusicBrainzRecordingId, null, providers)
        {
            FileFormat = Path.GetExtension(track.FilePath) is { Length: > 0 } extension ? extension.ToLowerInvariant() : null,
            SourceModifiedAt = track.SourceModifiedAt,
            FileIsrc = track.FileIsrc
        };
    }
}
