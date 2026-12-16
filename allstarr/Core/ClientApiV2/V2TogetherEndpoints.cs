using System.ComponentModel;
using System.Text.Json.Serialization;
using allstarr.Core.Music;
using allstarr.Core.Protocols;

namespace allstarr.Core.ClientApiV2;

[Description("Another listener of the household, and whether each of the two agreed to a shared mix. The mix is made once both agreed.")]
public sealed record V2TogetherListener(
    [property: JsonPropertyName("id"), Description("The other listener's id, as their session's listener.id.")] Guid Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("youShare"), Description("True when this listener agreed to share a mix with them.")] bool YouShare,
    [property: JsonPropertyName("theyShare"), Description("True when they agreed to share a mix with this listener.")] bool TheyShare);

public sealed record V2TogetherPreferences([property: JsonPropertyName("listeners")] IReadOnlyList<V2TogetherListener> Listeners);

public sealed record V2SetTogether([property: JsonPropertyName("enabled")] bool? Enabled);

/// <summary>A listener's own agreements to shared household mixes, kept by the mix service as the dashboard keeps them.</summary>
public sealed class V2TogetherEndpoints(PersonalMixService mixes)
{
    public Task<V2Result> ReadAsync(ProtocolExecutionContext execution) => ExecuteAsync(async () =>
        new(200, await ShapeAsync(Owner(execution), execution.CancellationToken)));

    public Task<V2Result> SetAsync(ProtocolExecutionContext execution, string listenerId, V2SetTogether? request) => ExecuteAsync(async () =>
    {
        if (request?.Enabled is not { } enabled || !Guid.TryParseExact(listenerId, "D", out var partner) && !Guid.TryParseExact(listenerId, "N", out partner))
            return new(400, null);
        var owner = Owner(execution);
        await mixes.SetTogetherAsync(owner, partner, enabled, execution.CancellationToken);
        return new(200, await ShapeAsync(owner, execution.CancellationToken));
    });

    private async Task<V2TogetherPreferences> ShapeAsync(Guid owner, CancellationToken token) =>
        new((await mixes.TogetherListenersAsync(owner, token)).Select(item => new V2TogetherListener(item.Id, item.Name, item.YouShare, item.TheyShare)).ToArray());

    private static Guid Owner(ProtocolExecutionContext execution) => execution.RequireActor().EffectiveUserId!.Value;

    private static async Task<V2Result> ExecuteAsync(Func<Task<V2Result>> action)
    {
        // A listener outside this household answers as missing, so ids can't be probed.
        try { return await action(); }
        catch (UnauthorizedAccessException) { return new(404, null); }
        catch (KeyNotFoundException) { return new(404, null); }
        catch (ArgumentException) { return new(400, null); }
    }
}
