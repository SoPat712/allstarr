using allstarr.Core.Settings;

namespace allstarr.Core.ClientApi;

public sealed class ClientApiAvailability(IDurableRuntimeSettings settings)
{
    public const string SettingKey = "ClientApi:Enabled";
    private const string RequestItemKey = "allstarr.client-api-enabled";
    private volatile bool _turnedAway;

    /// <summary>Whether an app was turned away since the last start because the setting is off. Home tells administrators.</summary>
    public bool TurnedAway => _turnedAway;

    public void NoteTurnedAway() => _turnedAway = true;

    public async Task<bool> IsEnabledAsync(HttpContext context)
    {
        if (context.Items.TryGetValue(RequestItemKey, out var value) && value is bool enabled)
            return enabled;
        var setting = await settings.GetAsync(SettingKey, context.RequestAborted);
        var result = setting.Value is true;
        context.Items[RequestItemKey] = result;
        return result;
    }
}
