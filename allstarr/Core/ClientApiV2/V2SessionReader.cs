using allstarr.Core.ClientApi;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;

namespace allstarr.Core.ClientApiV2;

public sealed class V2SessionReader(IDurableRuntimeSettings settings, LibraryProviderResolver library, ClientLibraryAdditions additions)
{
    public async Task<V2Result> ReadAsync(HttpContext http, ProtocolExecutionContext execution)
    {
        var listener = execution.Principal!;
        var address = (await settings.GetAsync("Admin:Oidc:PublicUrl", execution.CancellationToken)).NormalizedValue.Trim();
        var mark = V2ProviderUrls.For(await library.ResolveAsync(http, execution));
        var adding = await additions.CapabilitiesAsync(execution, execution.CancellationToken);
        return new(200, new V2SessionResponse(new(listener.UserId, listener.DisplayName), AppVersion.Version,
            new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                ["tracks"] = true,
                ["albums"] = true,
                ["artists"] = true,
                ["batch"] = true,
                ["playback"] = true,
                ["events"] = true,
                ["artistLinks"] = true,
                ["albumLinks"] = true,
                ["lyricsTranslation"] = (bool)(await settings.GetAsync("Lyrics:Translation:Enabled", execution.CancellationToken)).Value,
                ["autoplay"] = true,
                // Autoplay takes `seed` (the listener's other recent songs) and `exclude` (songs never to return).
                ["autoplaySeeds"] = true,
                ["trackFacts"] = true,
                ["lyricsSources"] = true,
                ["trackMatch"] = true,
                ["appearances"] = true,
                ["albumAppearances"] = true,
                ["similarAlbums"] = true,
                ["playbackStatus"] = true,
                ["mixes"] = true,
                ["releases"] = true,
                ["libraryAdditions"] = true,
                ["artistFollow"] = true,
                ["reports"] = true,
                ["karaokeModel"] = true,
                ["providerIcons"] = true,
                ["history"] = true,
                ["historyImports"] = true,
                ["historyRecheck"] = true,
                ["stats"] = true,
                ["sound"] = true,
                ["taste"] = true,
                ["preferences"] = true,
                ["myLibraries"] = true,
                ["search"] = true,
                ["lyricsSearch"] = true,
                ["lyricsSearchServices"] = true,
                ["lyricsSearchServicesResolve"] = true,
                ["playbackRequestStatus"] = true,
                ["playbackAttempts"] = true,
                // A download of a converted tier comes as a file with a length and byte ranges, and there is a `lowest` tier.
                ["resumableDownloads"] = true,
                ["librarySize"] = true,
                // An addition says what it is, which step it is at or was held at, and how far along it is.
                ["additionSteps"] = true,
                ["tracksFacts"] = true,
                ["mixRows"] = true,
                ["historyRows"] = true,
                ["trackLyrics"] = true,
                ["trackShare"] = true,
                ["trackFeedback"] = true,
                // A library artist's links list unproven same-named service artists; a service artist names its library artist.
                ["artistCandidates"] = true,
                ["artistIdentity"] = true,
                ["albumIdentity"] = true,
                // A library album read names its service album (serviceAlbum or couldBe) and the songs the library lacks.
                ["albumTwins"] = true,
                // Search comes ranked by what every service lists: the order and "top" are to be shown as they are, and "top" is
                // null until it is likely to stay.
                ["rankedSearch"] = true,
                // An album read lists every source's release of it (versions), to switch between them.
                ["albumVersions"] = true,
                // So does the read of a service album the library doesn't have; versionsPending says the first search still runs.
                ["serviceAlbumVersions"] = true,
                // Album summaries (search, artist pages, album reads) carry songCount when it is known.
                ["albumSongCount"] = true,
                // A service song's measured loudness arrives as trackGainDb, announced by track.updated with changed ["loudness"].
                ["trackLoudness"] = true,
                // Tracks carry measured fade points as transitions, announced by track.updated with changed ["transitions"].
                ["trackTransitions"] = true,
                // Library tracks whose file has unreadable parts carry them as fileDamage.
                ["trackFileDamage"] = true,
                // GET /tracks/{id}?views=credits lists samples and covers from MusicBrainz.
                ["trackCredits"] = true,
                // Plays heard offline are sent once each to /me/plays with their real time.
                ["datedPlays"] = true,
                // A follow has a rule for its new releases at /artists/{id}/follow/rule, with a preview of the last year.
                ["followRules"] = true,
                // /releases lists upcoming releases, which can be added on release day; /releases/calendar is a private feed.
                ["upcomingReleases"] = true,
                ["releaseCalendar"] = true,
                // /me/wanted lists what could not be played or added, retried by itself, announced by wanted.updated.
                ["wanted"] = true,
                // A synced playlist's mix carries coverage {playable, total}.
                ["mixCoverage"] = true,
                // /library/additions/allowance and the waitingForAllowance state of an addition.
                ["libraryAllowance"] = true,
                // /me/preferences reads and saves startingArtists, which seed a new listener's mixes until they have history.
                ["startingArtists"] = true,
                // A keep or an addition whose download waits its turn on a paced account says when it starts (waitingUntil).
                ["downloadTurns"] = true,
                // A listener's own ntfy, Discord, Telegram, Gotify, Apprise or webhook channels at /me/preferences/notifications.
                ["notificationChannels"] = true,
                // A play in history carries playId, which PATCH and DELETE /me/plays/{playId} correct or remove.
                ["playEdits"] = true,
                // A pasted service link searches for the song, album or artist it names; a playlist link answers with that playlist.
                ["searchLinks"] = true,
                // /search takes sources, to ask named services only, and its snapshots count each service's hits in matches.
                ["searchSources"] = true,
                // /me/playlists imports a playlist link or a playlist file, and exports an imported playlist.
                ["playlistImports"] = true,
                // /me/stats carries firstSong and topMonth for a year story, and mixes include a "Your <year>" mix from December.
                ["yearStory"] = true,
                // /me/preferences reads and saves privateListening: plays while it is on stay in history but don't shape mixes, taste or Recap.
                ["privateListening"] = true,
                // Smart playlists: rules the listener writes, kept current by Allstarr and shown as read-only playlists.
                ["smartPlaylists"] = true,
                // GET /artists/{id}?include=page reads one artist across the library and the services.
                ["artistPages"] = true,
                // /labels searches and follows record labels, whose new releases arrive in /releases.
                ["labelFollows"] = true,
                // /me/preferences/together reads and changes this listener's agreements to shared household mixes.
                ["togetherMixes"] = true
            }, string.IsNullOrEmpty(address) ? null : new(address), new(mark.Id, mark.Name, mark.IconUrl, mark.GlyphUrl),
            new(adding.CanAddDirectly, adding.RequiresApproval, adding.DefaultUnit) { SetupNeeded = adding.SetupNeeded }));
    }
}
