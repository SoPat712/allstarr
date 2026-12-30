using allstarr.Models.Domain;
using allstarr.Models.Settings;

namespace allstarr.Core.Settings;

public static class ExplicitContentFilter
{
    public static bool ShouldIncludeSong(Song song, ExplicitFilter filter)
        => song.IsLocal && filter != ExplicitFilter.CleanOnly || ShouldInclude(song.ExplicitContentLyrics, filter);

    // 0 is a clean song and 3 an edited version (see Song.ExplicitContentLyrics). "Explicit only" hides edited versions;
    // "clean only" also withholds songs nobody rated.
    public static bool ShouldInclude(int? explicitContent, ExplicitFilter filter) => filter switch
    {
        ExplicitFilter.ExplicitOnly => explicitContent != 3,
        ExplicitFilter.CleanOnly => explicitContent is 0 or 3,
        _ => true
    };
}
