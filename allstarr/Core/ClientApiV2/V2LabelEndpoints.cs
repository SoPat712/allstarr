using System.ComponentModel;
using System.Text.Json.Serialization;
using allstarr.Core.Protocols;
using allstarr.Core.NewReleases;

namespace allstarr.Core.ClientApiV2;

[Description("A record label, known by its MusicBrainz label id.")]
public sealed record V2Label(
    [property: JsonPropertyName("id"), Description("The MusicBrainz label id.")] string Id,
    [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
        Description("Absent only when an unfollowed label was not followed.")] string? Name,
    [property: JsonPropertyName("country"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Country,
    [property: JsonPropertyName("disambiguation"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
        Description("MusicBrainz's note that tells same-named labels apart.")] string? Disambiguation);

public sealed record V2FollowedLabel(
    [property: JsonPropertyName("label")] V2Label Label,
    [property: JsonPropertyName("status"), Description("known after a complete daily check, partial when MusicBrainz answered only some of it, unknown before the first check after a change.")] string Status,
    [property: JsonPropertyName("checkedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CheckedAt,
    [property: JsonPropertyName("releases"), Description("Releases of the last 60 days on this label, found by the last check.")] int Releases);

public sealed record V2FollowedLabels([property: JsonPropertyName("labels")] IReadOnlyList<V2FollowedLabel> Labels);

public sealed record V2LabelSearchResult(
    [property: JsonPropertyName("label")] V2Label Label,
    [property: JsonPropertyName("followed")] bool Followed);

public sealed record V2LabelSearch([property: JsonPropertyName("labels")] IReadOnlyList<V2LabelSearchResult> Labels);

[Description("The label to follow, as a label search returned it.")]
public sealed record V2FollowLabel(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("country")] string? Country = null,
    [property: JsonPropertyName("disambiguation")] string? Disambiguation = null);

public sealed record V2LabelFollow(
    [property: JsonPropertyName("followed")] bool Followed,
    [property: JsonPropertyName("label")] V2Label Label);

/// <summary>The record labels a listener follows for new releases, kept by the release service like artist follows.</summary>
public sealed class V2LabelEndpoints(NewReleasesService releases)
{
    private const int MaximumQuery = 200, MaximumText = 300;

    public Task<V2Result> FollowedAsync(ProtocolExecutionContext execution) => ExecuteAsync(async () =>
        new(200, new V2FollowedLabels((await releases.ListLabelsAsync(Owner(execution), execution.CancellationToken))
            .Select(item => new V2FollowedLabel(Label(item.Label), item.Status, item.CheckedAt, item.Releases)).ToArray())));

    public Task<V2Result> SearchAsync(ProtocolExecutionContext execution, string? query) => ExecuteAsync(async () =>
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > MaximumQuery) return new(400, null);
        var found = await releases.SearchLabelsAsync(query, execution.CancellationToken);
        var followed = (await releases.ListLabelsAsync(Owner(execution), execution.CancellationToken))
            .Select(item => item.Label.MusicBrainzLabelId).ToHashSet(StringComparer.Ordinal);
        return new(200, new V2LabelSearch(found.Select(item => new V2LabelSearchResult(Label(item),
            followed.Contains(item.MusicBrainzLabelId))).ToArray()));
    });

    public Task<V2Result> FollowAsync(ProtocolExecutionContext execution, string id, V2FollowLabel? request) => ExecuteAsync(async () =>
    {
        if (request == null || Invalid(request.Country) || Invalid(request.Disambiguation)) return new(400, null);
        var label = await releases.FollowLabelAsync(Owner(execution), new(id, request.Name ?? "", Blank(request.Country),
            Blank(request.Disambiguation)), true, execution.CancellationToken);
        return new(200, new V2LabelFollow(true, Label(label!)));
    });

    public Task<V2Result> UnfollowAsync(ProtocolExecutionContext execution, string id) => ExecuteAsync(async () =>
    {
        var normalized = allstarr.Providers.MusicBrainz.MusicBrainzService.NormalizeMbid(id);
        if (normalized == null) return new(400, null);
        var removed = await releases.FollowLabelAsync(Owner(execution), new(normalized, ""), false, execution.CancellationToken);
        return new(200, new V2LabelFollow(false, removed == null ? new(normalized, null, null, null) : Label(removed)));
    });

    private static V2Label Label(FollowedReleaseLabel label) => new(label.MusicBrainzLabelId, label.Name, label.Country, label.Disambiguation);

    private static bool Invalid(string? text) => text != null && (text.Length > MaximumText || text.Any(char.IsControl));

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static Guid Owner(ProtocolExecutionContext execution) => execution.RequireActor().EffectiveUserId!.Value;

    private static async Task<V2Result> ExecuteAsync(Func<Task<V2Result>> action)
    {
        try { return await action(); }
        catch (UnauthorizedAccessException) { return new(404, null); }
        catch (KeyNotFoundException) { return new(404, null); }
        catch (ArgumentException) { return new(400, null); }
        catch (HttpRequestException) { return new(503, null); }
    }
}
