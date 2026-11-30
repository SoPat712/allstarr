using System.Globalization;
using allstarr.Core.Identity;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Models.Domain;
using allstarr.Services.Common;

namespace allstarr.Core.Enrichment;

// The tags describe one service's song. A copy fetched from another service is that service's song for the same
// recording, which may have been linked without a shared ISRC or a known rating, so it can be an edit, the clean
// counterpart or a live take of the title. Such a copy is checked against the song before it is tagged.
internal static class PromotionAudioFit
{
    /// <summary>The outcome a source attempt carries when its copy was another version of the song.</summary>
    internal const string DifferentVersion = "Different version";
    internal const double LengthToleranceSeconds = 3;
    // One ISRC names one recording, and services pad its start and end differently. A preview or a cut-off copy is
    // off by far more than this.
    internal const double SameRecordingLengthToleranceSeconds = 10;
    // A service that does not answer in time says nothing about the copy; the add goes on with the length check alone.
    internal static readonly TimeSpan LookupTime = TimeSpan.FromSeconds(30);

    internal static bool SameService(string? audio, string? song) =>
        !string.IsNullOrWhiteSpace(audio) && !string.IsNullOrWhiteSpace(song) &&
        AppleMusicClient.NormalizeProviderId(audio) == AppleMusicClient.NormalizeProviderId(song);

    /// <summary>
    /// What makes the copy another version of the song, in plain words, or null when it fits. Without the copy's own
    /// facts only the measured length counts. A copy is turned away on evidence that it is another version: its
    /// length, its rating or a version word in its title. A different ISRC alone is not that evidence, because one
    /// recording often carries several across releases and regions, and neither is a remaster note, which services
    /// add or leave out at will. The album edition and the track number are never compared: the same recording sits
    /// on many releases.
    /// </summary>
    internal static string? Mismatch(Song song, Song? copy, TimeSpan? measured)
    {
        var sameIsrc = copy != null && FuzzyMatcher.IdentifiersEqual(song.Isrc, copy.Isrc);
        if (LengthOff(song, measured) is { } off && off > (sameIsrc ? SameRecordingLengthToleranceSeconds : LengthToleranceSeconds))
            return LengthDiffers(off);
        if (copy == null) return null;
        var (wanted, found) = (Explicit(song), Explicit(copy));
        if (wanted != null && found != null && wanted != found)
            return found.Value ? "it is explicit and the song is clean" : "it is clean and the song is explicit";
        // Titles spell versions differently between services and MusicBrainz, which leaves "Live" out of a track
        // title, so they decide only when the ISRCs cannot.
        if (sameIsrc) return null;
        var rated = wanted != null && found != null;
        var (want, have) = (Versions(song.Title, rated), Versions(copy.Title, rated));
        if (have.Except(want).Order(StringComparer.Ordinal).FirstOrDefault() is { } extra) return $"its title says \"{Label(extra)}\"";
        if (want.Except(have).Order(StringComparer.Ordinal).FirstOrDefault() is { } missing) return $"its title does not say \"{Label(missing)}\"";
        return null;
    }

    /// <summary>The length reason when the copy is too far off for any copy of the song, which needs no lookup.</summary>
    internal static string? FarOff(Song song, TimeSpan? measured) =>
        LengthOff(song, measured) is { } off && off > SameRecordingLengthToleranceSeconds ? LengthDiffers(off) : null;

    private static double? LengthOff(Song song, TimeSpan? measured)
    {
        var expected = song.PreciseDuration?.TotalSeconds ?? song.Duration;
        return expected is > 0 && measured is { TotalSeconds: > 0 } length ? Math.Abs(length.TotalSeconds - expected.Value) : null;
    }

    private static string LengthDiffers(double off) => $"length differs by {off.ToString("0.#", CultureInfo.InvariantCulture)} seconds";

    internal static string Rejected(string providerId, string why) => $"{Copy(providerId)} is a different version ({why}).";

    /// <summary>Why the song could not be added when every copy that came was another version, or null otherwise.</summary>
    internal static string? NoneFits(PromotionTrack track)
    {
        var services = track.SourceAttempts.Where(item => item.Outcome == DifferentVersion)
            .Select(item => Name(item.Provider)).Distinct(StringComparer.Ordinal).ToArray();
        return services.Length == 0 ? null :
            $"The available copies were a different version of this song ({string.Join(", ", services)}), and no other source delivered it. " +
            "Skip this song, or add it again once a service has this version.";
    }

    private static bool? Explicit(Song song) => song.ExplicitContentLyrics switch { 1 => true, 0 or 3 => false, _ => null };

    // The version markers the matcher reads in a title: live, remix, acoustic and the like. With both ratings known
    // the ratings decide, so "Explicit" or "Clean" in a title adds nothing.
    private static HashSet<string> Versions(string? title, bool rated)
    {
        var tags = FuzzyMatcher.SemanticVersionTags(title).ToHashSet(StringComparer.Ordinal);
        if (rated) tags.ExceptWith(["clean", "explicit"]);
        return tags;
    }

    private static string Label(string tag) => tag.StartsWith("remix:", StringComparison.Ordinal) ? tag["remix:".Length..] + " remix" : tag;

    private static string Copy(string providerId) => providerId == "kept" ? "The kept copy" : Name(providerId) + "'s copy";

    private static string Name(string? providerId) => providerId switch
    {
        null or "" => "an unnamed source",
        "kept" => "the kept copy",
        _ => ProviderAccountNames.DefaultName(AppleMusicClient.NormalizeProviderId(providerId)) ?? providerId
    };
}
