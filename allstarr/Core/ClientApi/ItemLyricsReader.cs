using allstarr.Core.Operations;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using System.Text.Json.Nodes;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Services.Jellyfin;
using allstarr.Services.Local;

namespace allstarr.Core.ClientApi;

public sealed class ItemLyricsReader(
    ILocalLibraryService localLibrary,
    JellyfinProxyService jellyfin,
    IProtocolProviderGateway providers,
    IProtocolLyricsResolver lyrics,
    ILibraryIndexService library,
    ITrackIdentityService identities,
    IRecordingLyricsReview review,
    IRecordingLyricsChoices choices,
    IProviderRegistry? registry = null, IEffectiveProviderPolicyResolver? policies = null, LibraryFileLyrics? fileLyrics = null,
    ChosenLyricsFiles? chosenFiles = null, LyricsSourcePicks? sourcePicks = null)
{
    public async Task<Guid?> ResolveRecordingIdAsync(HttpContext http, ProtocolExecutionContext execution, string itemId)
    {
        var item = await ResolveAsync(http, execution, itemId);
        return item == null ? null : await RecordingAsync(execution, item);
    }

    public async Task<RichLyrics?> ReadAsync(HttpContext http, ProtocolExecutionContext execution, string itemId, string? sourceId = null)
    {
        using var sourcesTiming = RequestTiming.Current?.Stage("sources");
        var item = await ResolveAsync(http, execution, itemId);
        if (item == null) return null;
        if (sourceId == null) return await ReadRichAsync(execution with { RequestedItemId = itemId }, item);
        if (sourceId.Length == 0) return null;
        return await ReadVersionAsync(execution, item, itemId, sourceId);
    }

    /// <summary>
    /// Looks up a library song's lyrics before it plays. Nothing is asked of the lyrics sources when the library's own
    /// lyrics already have word times, unless the listener chose another source for the song. The request reads the media
    /// server with the server's own key, so the listener's access to the song is checked first.
    /// </summary>
    public async Task PrepareLibrarySongAsync(HttpContext http, ProtocolExecutionContext execution, string itemId)
    {
        if (await library.FindByBackendItemAsync(execution, itemId, execution.CancellationToken) == null) return;
        var item = await ResolveAsync(http, execution, itemId);
        if (item is not { Song.IsLocal: true, Sources.Backend: { } own }) return;
        var stored = await own(execution.CancellationToken);
        if (LyricsQuality.Evaluate(stored, item.Song)?.Reasons.Contains("synced_words") == true &&
            (await ChoicesAsync(execution, item)).Effective is null or { SourceId: "backend" }) return;
        await ReadRichAsync(execution with { RequestedItemId = itemId }, item);
    }

    // One version comes from the same lookup the version list uses, so every listed version can be read and pinned.
    private async Task<RichLyrics?> ReadVersionAsync(ProtocolExecutionContext execution, LyricsItem item, string itemId, string sourceId) =>
        await FindVersionAsync(execution, item, itemId, sourceId) is { } candidate ? Usable(Rich(candidate)) : null;

    private async Task<ProtocolLyricsCandidate?> FindVersionAsync(ProtocolExecutionContext execution, LyricsItem item, string itemId, string sourceId)
    {
        var candidates = await lyrics.FindAllAsync(execution with { RequestedItemId = itemId }, item.Song, item.ResourceKey,
            item.Sources with { OnlySourceId = sourceId, ReadOnly = true });
        return candidates.FirstOrDefault(candidate => candidate.SourceId == sourceId) ??
            (sourceId.Contains(':') ? null : candidates.FirstOrDefault(candidate => LyricsVersions.ProviderId(candidate.SourceId) == sourceId));
    }

    public async Task<ClientLyricsSources?> SourcesAsync(HttpContext http, ProtocolExecutionContext execution, string itemId,
        bool includeLyrics = false)
    {
        using var sourcesTiming = RequestTiming.Current?.Stage("sources");
        var item = await ResolveAsync(http, execution, itemId);
        if (item == null) return null;
        var layers = await ChoicesAsync(execution, item);
        var recordingDurationMs = await RecordingDurationMsAsync(execution, item);
        var candidates = await lyrics.FindAllAsync(execution with { RequestedItemId = itemId }, item.Song, item.ResourceKey,
            item.Sources with { UntilChosen = true });
        using var serialization = RequestTiming.Current?.Stage("serialize");
        var scored = recordingDurationMs is > 0
            ? candidates.Select(candidate => candidate with { Assessment = null }).ToArray()
            : candidates;
        var picks = sourcePicks == null ? LyricsPickShares.None : await sourcePicks.GetAsync(execution.CancellationToken);
        var sources = ProtocolLyricsResolver.Assess(scored, item.Song, recordingDurationMs, picks).Select((candidate, order) =>
        {
            var rich = Usable(Rich(candidate));
            return new
            {
                Candidate = candidate,
                Rich = rich,
                Order = order,
                Score = rich == null ? null : candidate.Assessment ??
                    picks.Apply(LyricsQuality.Evaluate(candidate.Lyrics, item.Song, recordingDurationMs), candidate.SourceId)
            };
        }).Where(source => source.Rich != null || source.Candidate.State == "pending").ToArray();
        var known = sources.Where(source => source.Rich != null).ToArray();
        // Every listed version uses the shared score (with the lift for sources listeners pick), line count, then source order.
        var ranked = known.OrderByDescending(source => source.Score?.Ranked ?? -1)
            .ThenByDescending(source => source.Score?.LineCount ?? 0).ThenBy(source => source.Order)
            .Select((source, index) => new { source.Candidate.SourceId, Rank = index + 1 })
            .ToDictionary(source => source.SourceId, source => source.Rank, StringComparer.Ordinal);
        var defaults = known.Where(source => source.Candidate.IsDefaultVersion).ToArray();
        var selected = layers.Effective is { } preference
            ? known.FirstOrDefault(source => source.Candidate.SourceId == preference.SourceId) ??
                defaults.FirstOrDefault(source => LyricsVersions.ProviderId(source.Candidate.SourceId) == LyricsVersions.ProviderId(preference.SourceId)) ??
                known.FirstOrDefault(source => LyricsVersions.ProviderId(source.Candidate.SourceId) == LyricsVersions.ProviderId(preference.SourceId))
            : null;
        selected ??= known.Where(source => source.Candidate.Assessment != null).OrderBy(source => ranked[source.Candidate.SourceId]).FirstOrDefault();
        return new(sources.OrderBy(source => source.Rich == null ? int.MaxValue : ranked[source.Candidate.SourceId]).Select(source =>
            new ClientLyricsSource(source.Candidate.SourceId, source.Rich?.Format, ShortPreview(source.Rich),
            LyricsVersions.ProviderId(source.Candidate.SourceId), ProviderName(source.Candidate.SourceId), source.Candidate.Lyrics?.Metadata?.Title,
            source.Candidate.Lyrics?.Metadata?.Artist, source.Candidate.Lyrics?.Metadata?.Album, source.Candidate.Lyrics?.Metadata?.DurationMs)
            {
                State = source.Rich != null ? "ready" : "pending",
                Score = source.Score?.Score,
                Rank = ranked.TryGetValue(source.Candidate.SourceId, out var rank) ? rank : null,
                Reasons = source.Score?.Reasons,
                Lyrics = includeLyrics ? source.Rich : null
            }).ToArray(),
            Chosen(layers, selected?.Rich), ClientLyricsRevision.From(layers.Revision));
    }

    private static RichLyrics? Rich(ProtocolLyricsCandidate candidate) => RichLyricsMapper.Map(candidate.Lyrics) is { } rich
        ? rich with { Source = new(candidate.SourceId, RichLyricsMapper.SourceName(candidate.SourceId)) } : null;

    // A version without a single line of text is not worth offering.
    private static RichLyrics? Usable(RichLyrics? rich) => rich?.Lines.Any(line => HasWords(line.Text)) == true ? rich : null;

    private static bool HasWords(string? text) => text?.Any(char.IsLetterOrDigit) == true;

    private async Task<RecordingLyricsChoiceLayers> ChoicesAsync(ProtocolExecutionContext execution, LyricsItem item)
    {
        try
        {
            var recording = await RecordingAsync(execution, item);
            if (recording != null) return await choices.GetAsync(execution, recording.Value);
        }
        catch (KeyNotFoundException) { }
        catch (UnauthorizedAccessException) { }
        return new(null, null);
    }

    private static string? ShortPreview(RichLyrics? rich)
    {
        if (rich == null) return null;
        // Instrumental markers and blank lines would leave the preview empty.
        var preview = string.Join("\n", rich.Lines.Where(line => HasWords(line.Text)).Take(4).Select(line => line.Text.Trim()));
        return preview.Length <= 1000 ? preview : preview[..(char.IsHighSurrogate(preview[999]) ? 999 : 1000)];
    }

    public async Task<ClientLyricsSelection?> SetAsync(HttpContext http, ProtocolExecutionContext execution, string itemId,
        SetClientLyricsSourceRequest request)
    {
        var item = await ResolveAsync(http, execution, itemId);
        var recording = item == null ? null : await RecordingAsync(execution, item);
        if (item == null || recording == null) return null;
        // A pin names a source, not one copy of its text, so it only needs the source to still offer this song.
        var version = await FindVersionAsync(execution, item, itemId, request.SourceId);
        if (version == null || Usable(Rich(version)) == null)
            throw new LyricsChoiceConflictException("The lyrics source is unavailable.");
        var saved = await choices.SetAsync(execution, recording.Value, request.SourceId, "personal", request.ExpectedRevision.ToExpected());
        // Where the household allows it, an administrator's choice for a library song also goes into the song's file.
        if (chosenFiles != null && item.Song.IsLocal && version.Lyrics != null)
        {
            var path = (await library.FindByBackendItemAsync(execution, item.Song.Id, execution.CancellationToken))?.FilePath;
            var durationMs = await RecordingDurationMsAsync(execution, item) ?? (item.Song.Duration is > 0 ? item.Song.Duration * 1000L : null);
            await chosenFiles.RequestAsync(execution, item.Song.Id, path, recording.Value, request.SourceId, version.Lyrics, durationMs);
        }
        return new(Chosen(saved, await ReadRichAsync(execution, item)), ClientLyricsRevision.From(saved.Revision));
    }

    public async Task<ClientLyricsSelection?> ClearAsync(HttpContext http, ProtocolExecutionContext execution, string itemId,
        ClearClientLyricsSourceRequest request)
    {
        var item = await ResolveAsync(http, execution, itemId);
        var recording = item == null ? null : await RecordingAsync(execution, item);
        if (item == null || recording == null) return null;
        var choices = await review.ClearAsync(execution, recording.Value, "personal", request.ExpectedRevision.ToExpected());
        return new(Chosen(choices, await ReadRichAsync(execution, item)), ClientLyricsRevision.From(choices.Revision));
    }

    private string ProviderName(string sourceId) => RichLyricsMapper.SourceName(sourceId, registry);

    private Task<RichLyrics?> ReadRichAsync(ProtocolExecutionContext execution, LyricsItem item) =>
        lyrics.GetRichLyricsAsync(execution, item.Song, item.ResourceKey, item.Sources);

    private static ClientLyricsChosen? Chosen(RecordingLyricsChoiceLayers choices, RichLyrics? rich)
    {
        if (rich == null) return null;
        var layer = choices.Effective is { } effective &&
            (effective.SourceId == rich.Source.Id || LyricsVersions.ProviderId(effective.SourceId) == LyricsVersions.ProviderId(rich.Source.Id))
            ? choices.Personal == null ? "household" : "personal" : "automatic";
        return new(rich.Source.Id, layer);
    }

    private async Task<Guid?> RecordingAsync(ProtocolExecutionContext execution, LyricsItem item)
    {
        if (item.Song.IsLocal)
            return (await library.FindByBackendItemAsync(execution, item.Song.Id, execution.CancellationToken))?.CanonicalRecordingId;
        var publicId = string.IsNullOrWhiteSpace(item.Song.Id)
            ? $"ext-{item.Song.ExternalProvider}-song-{item.Song.ExternalId}" : item.Song.Id;
        return item.Song.CanonicalRecordingId ??
            (await identities.ResolveRecordingAsync(execution.RequireActor(), publicId, execution.CancellationToken))?.Id;
    }

    private async Task<long?> RecordingDurationMsAsync(ProtocolExecutionContext execution, LyricsItem item)
    {
        if (execution.Actor == null) return null;
        try
        {
            var recording = item.Song.CanonicalRecordingId ?? await RecordingAsync(execution, item);
            if (recording == null) return null;
            var duration = (await identities.ResolveRecordingAsync(execution.RequireActor(), recording.Value.ToString("D"),
                execution.CancellationToken))?.DurationMilliseconds;
            return duration is > 0 ? duration : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    // A track read's lyrics and version views resolve the same item one after the other; one request reads it, and the
    // media server's own lyrics for it, once.
    private Task<LyricsItem?> ResolveAsync(HttpContext http, ProtocolExecutionContext execution, string itemId)
    {
        if (http.Items[typeof(ResolvedItems)] is not ResolvedItems resolved) http.Items[typeof(ResolvedItems)] = resolved = new();
        if (resolved.TryGetValue(itemId, out var known) && !known.IsFaulted && !known.IsCanceled) return known;
        return resolved[itemId] = ResolveItemAsync(http, execution, itemId);
    }

    private sealed class ResolvedItems() : System.Collections.Concurrent.ConcurrentDictionary<string, Task<LyricsItem?>>(StringComparer.Ordinal);

    private async Task<LyricsItem?> ResolveItemAsync(HttpContext http, ProtocolExecutionContext execution, string itemId)
    {
        using var matching = RequestTiming.Current?.Stage("match");
        if (string.IsNullOrWhiteSpace(itemId)) return null;
        var policy = policies != null && execution.Actor?.EffectiveUserId is { } owner
            ? await policies.ResolveForUserAsync(owner, execution.CancellationToken) : execution.Policy;
        var (external, provider, externalId) = localLibrary.ParseSongId(itemId);
        if (external)
        {
            var song = await providers.GetSongAsync(execution, provider!, externalId!);
            if (song == null || policy?.Includes(song) == false) return null;
            var lookup = MusicLyrics.ForLookup(song);
            lookup.ExternalProvider = provider;
            lookup.ExternalId = externalId;
            return new(lookup, $"{provider}:{externalId}", new());
        }

        var (body, _) = await jellyfin.GetItemAsync(itemId, http.Request.Headers, execution.CancellationToken);
        using var document = body;
        if (body == null || body.RootElement.ValueKind != JsonValueKind.Object ||
            !body.RootElement.TryGetProperty("Id", out var nativeId) || nativeId.ValueKind != JsonValueKind.String ||
            !SameNativeItem(nativeId.GetString(), itemId) || !body.RootElement.TryGetProperty("Type", out var type) ||
            type.GetString() != "Audio") return null;
        var item = body.RootElement;
        var rating = CleanOnlyProtocolContent.Rating((JsonObject)JsonNode.Parse(item.GetRawText())!, ProtocolKind.Jellyfin);
        if (policy?.Includes(rating) == false) return null;
        var native = new Song
        {
            Id = itemId,
            IsLocal = true,
            ExplicitContentLyrics = rating,
            Title = item.TryGetProperty("Name", out var name) ? name.GetString() ?? "" : "",
            Artist = item.TryGetProperty("AlbumArtist", out var artist) ? artist.GetString() ?? "" : "",
            Album = item.TryGetProperty("Album", out var album) ? album.GetString() ?? "" : "",
            AlbumId = item.TryGetProperty("AlbumId", out var albumId) ? albumId.GetString() : null,
            Duration = item.TryGetProperty("RunTimeTicks", out var ticks) ? (int)(ticks.GetInt64() / 10000000) : 0
        };
        if (item.TryGetProperty("ProviderIds", out var ids) && ids.TryGetProperty("Spotify", out var spotify))
            native.SpotifyId = spotify.GetString();
        var headers = CopyHeaders(http);
        var path = item.TryGetProperty("Path", out var itemPath) && itemPath.ValueKind == JsonValueKind.String ? itemPath.GetString() : null;
        Task<LyricsInfo?>? backend = null;
        return new(MusicLyrics.ForLookup(native), itemId,
            new(Backend: token => backend is { IsFaulted: false, IsCanceled: false } ? backend : backend = ReadLibraryAsync(execution, headers, itemId, path, token)));
    }

    // The media server's lyrics for a library song, with the word times its own file holds when Allstarr can read it.
    private async Task<LyricsInfo?> ReadLibraryAsync(ProtocolExecutionContext execution, IHeaderDictionary headers, string itemId, string? path,
        CancellationToken token)
    {
        var fromServer = await ReadBackendAsync(headers, itemId, token);
        if (fileLyrics == null || fromServer == null) return fromServer;
        // A listener the media server shows no file paths to is still read by the path the index holds.
        path ??= (await library.FindByBackendItemAsync(execution, itemId, token))?.FilePath;
        return await fileLyrics.WithWordTimesAsync(fromServer, path, token);
    }

    private static IHeaderDictionary CopyHeaders(HttpContext http) => new HeaderDictionary(
        http.Request.Headers.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase));

    private async Task<LyricsInfo?> ReadBackendAsync(IHeaderDictionary headers, string itemId, CancellationToken token)
    {
        var (body, status) = await jellyfin.GetJsonAsync($"Audio/{Uri.EscapeDataString(itemId)}/Lyrics", null, headers, token);
        using (body)
        {
            if (status >= 500) throw new HttpRequestException("Library lyrics are unavailable.");
            return status == StatusCodes.Status200OK && body != null ? BackendLyrics.ParseJellyfin(body.RootElement) : null;
        }
    }

    internal static bool SameNativeItem(string? actual, string expected) =>
        string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase) ||
        Guid.TryParse(actual, out var actualGuid) && Guid.TryParse(expected, out var expectedGuid) && actualGuid == expectedGuid;

    private sealed record LyricsItem(Song Song, string ResourceKey, ProtocolLyricsSources Sources);
}
