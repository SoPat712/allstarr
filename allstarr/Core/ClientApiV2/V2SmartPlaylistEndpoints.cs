using allstarr.Core.ClientApi;
using allstarr.Core.Playlists.Smart;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;

namespace allstarr.Core.ClientApiV2;

/// <summary>The listener's own smart playlists, shared by their routes and batched reads.</summary>
public sealed class V2SmartPlaylistEndpoints(SmartPlaylistService playlists, V2TrackReader tracks)
{
    public const string IdPrefix = "sp_";

    public static string Id(Guid id) => IdPrefix + id.ToString("N");

    public static bool TryId(string? value, out Guid id)
    {
        id = default;
        return value != null && value.StartsWith(IdPrefix, StringComparison.Ordinal) && Guid.TryParseExact(value[IdPrefix.Length..], "N", out id);
    }

    public Task<V2Result> ListAsync(ProtocolExecutionContext execution) => ExecuteAsync(async () =>
        new(200, new V2SmartPlaylists((await playlists.ListAsync(Owner(execution), execution.CancellationToken)).Select(Shape).ToArray())));

    public Task<V2Result> GetAsync(ProtocolExecutionContext execution, string id) => ExecuteAsync(async () =>
        TryId(id, out var playlist) ? new(200, Shape(await playlists.GetAsync(Owner(execution), playlist, execution.CancellationToken))) : new(400, null));

    public Task<V2Result> TracksAsync(HttpContext http, ProtocolExecutionContext execution, string id) => ExecuteAsync(async () =>
    {
        if (!TryId(id, out var playlistId)) return new(400, null);
        var playlist = await playlists.GetAsync(Owner(execution), playlistId, execution.CancellationToken);
        var result = await tracks.ReadAsync(http, execution, playlist.Songs.Select(item => item.Song.Id).ToArray(), false, Stored(playlist.Songs));
        return new(200, new V2SmartPlaylistTracks(Id(playlistId), playlist.RefreshedAt, result.Tracks, result.Missing));
    });

    public Task<V2Result> CreateAsync(ProtocolExecutionContext execution, V2SmartPlaylistInput input) => ExecuteAsync(async () =>
        new(201, Shape(await playlists.CreateAsync(Owner(execution), Request(input), execution.CancellationToken))));

    public Task<V2Result> UpdateAsync(ProtocolExecutionContext execution, string id, V2SmartPlaylistInput input) => ExecuteAsync(async () =>
        TryId(id, out var playlist)
            ? new(200, Shape(await playlists.UpdateAsync(Owner(execution), playlist, Request(input), input.ExpectedRevision, execution.CancellationToken)))
            : new(400, null));

    public Task<V2Result> DeleteAsync(ProtocolExecutionContext execution, string id) => ExecuteAsync(async () =>
    {
        if (!TryId(id, out var playlist)) return new(400, null);
        await playlists.DeleteAsync(Owner(execution), playlist, execution.CancellationToken);
        return new(204, null);
    });

    public Task<V2Result> RefreshAsync(ProtocolExecutionContext execution, string id) => ExecuteAsync(async () =>
        TryId(id, out var playlist)
            ? new(202, new V2SmartPlaylistRefresh(await playlists.QueueRefreshAsync(Owner(execution), playlist, execution.CancellationToken)))
            : new(400, null));

    public Task<V2Result> PreviewAsync(HttpContext http, ProtocolExecutionContext execution, V2SmartPlaylistInput input) => ExecuteAsync(async () =>
    {
        var preview = await playlists.PreviewAsync(Owner(execution), Request(input), execution.CancellationToken);
        var result = await tracks.ReadAsync(http, execution, preview.Songs.Select(item => item.Song.Id).ToArray(), false, Stored(preview.Songs));
        return new(200, new V2SmartPlaylistPreview(preview.Matched, preview.Description, result.Tracks, result.Missing, preview.Shortfall));
    });

    public static V2Result Fields() => new(200, new V2SmartPlaylistFields(
        SmartRules.Fields.Select(field => new V2SmartPlaylistField(field.Name, field.Type.ToString().ToLowerInvariant(), field.Label,
            field.Operators, field.Unit)).ToArray(), SmartRules.PlaylistOperators, SmartRules.SortFields, SmartRules.MaximumLimit, SmartRules.MaximumConditions)
    { RecipeSources = DesignedMixes.Sources });

    internal static V2SmartPlaylist Shape(SmartPlaylist playlist) => new(Id(playlist.Id), playlist.Kind, playlist.Name, playlist.Description,
        playlist.Rules, playlist.Sort, playlist.Order, playlist.Limit, playlist.InApps, playlist.TimeZoneId, playlist.Revision, playlist.Songs.Count,
        playlist.Matched, playlist.Songs.Sum(item => (item.Song.Duration ?? 0) * 1000L), playlist.RefreshedAt, playlist.DefinitionUpdatedAt,
        V2Ids.Playlist(playlist.PlaylistId), playlist.PlaylistId, playlist.Shortfall)
    {
        Recipe = playlist.Recipe is { } recipe ? new(recipe.Size, recipe.Ingredients.Select(item => new V2MixRecipeIngredient(item.Source, item.Share)).ToArray(),
            recipe.Hour, recipe.Weekday, recipe.Broaden) : null
    };

    private static SmartPlaylistRequest Request(V2SmartPlaylistInput input) =>
        new(input.Name, input.Rules, input.Sort, input.Order, input.Limit, input.InApps, input.TimeZoneId,
            input.Recipe is { } recipe ? new(recipe.Size, (recipe.Ingredients ?? []).Select(item => new MixRecipeIngredient(item.Source, item.Share)).ToArray(),
                recipe.Hour, recipe.Weekday, recipe.Broaden) : null);

    // The playlist keeps each service song it chose, so its tracks need not be asked of their services again. A read
    // fills in its own copy, never the playlist's.
    private static Dictionary<string, Song> Stored(IReadOnlyList<SmartPlaylistItem> songs) =>
        songs.Select(item => item.Song).Where(song => !song.IsLocal && !string.IsNullOrWhiteSpace(song.ExternalProvider))
            .DistinctBy(song => song.Id, StringComparer.Ordinal).ToDictionary(song => song.Id, song => song.Copy(), StringComparer.Ordinal);

    private static Guid Owner(ProtocolExecutionContext execution) =>
        execution.Actor?.EffectiveUserId ?? throw new UnauthorizedAccessException();

    private static async Task<V2Result> ExecuteAsync(Func<Task<V2Result>> action)
    {
        try { return await action(); }
        catch (UnauthorizedAccessException) { return new(404, null); }
        catch (KeyNotFoundException) { return new(404, null); }
        catch (ArgumentException error) { return new(400, new ClientApiError(ClientApiError.ForStatus(400).Code, error.Message)); }
        catch (SmartPlaylistConflictException error) { return new(409, new ClientApiError(ClientApiError.ForStatus(409).Code, error.Message)); }
    }
}
