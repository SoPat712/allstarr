using allstarr.Core.ClientApi;
using allstarr.Core.ClientEvents;
using allstarr.Core.Health;
using allstarr.Core.Notifications;
using allstarr.Core.Protocols;

namespace allstarr.Core.ClientApiV2;

/// <summary>One of the listener's own notification channels. Its destination and tokens are never returned.</summary>
public sealed record V2NotificationChannel(Guid Id, string Name, string Kind, bool Enabled, bool HasDestination, long Revision,
    IReadOnlyDictionary<string, bool> Events, NotificationQuietHours? QuietHours, V2NotificationDelivery? LastDelivery);
/// <summary>The channel's latest message: its event (or <c>test</c>), state and, when it failed, a safe sentence.</summary>
public sealed record V2NotificationDelivery(string Event, string Status, DateTimeOffset CreatedAt, string? Error);
public sealed record V2NotificationEvent(string Kind, string Group, string Heading, bool DefaultOn);
public sealed record V2NotificationPreferences(IReadOnlyList<V2NotificationChannel> Channels, IReadOnlyList<string> Kinds,
    IReadOnlyList<V2NotificationEvent> Events);
/// <summary>
/// A channel to add or change. <c>destination</c> is the ntfy topic or webhook URL (Gotify's server, or an optional
/// Telegram Bot API server); <c>token</c> is Telegram's bot token or Gotify's application token; <c>chatId</c> is the
/// Telegram chat. Leave all three out when changing a channel to keep its destination.
/// </summary>
public sealed record V2NotificationChannelInput(string? Name, string? Kind, bool Enabled = true, string? Destination = null,
    string? Token = null, string? ChatId = null, Dictionary<string, bool>? Events = null, NotificationQuietHours? QuietHours = null,
    long ExpectedRevision = 0);
public sealed record V2NotificationTest(Guid DeliveryId);

/// <summary>A listener's own notification channels, managed from an app with the same rules as the dashboard.</summary>
public sealed class V2NotificationEndpoints(ProblemAlertService alerts, IClientEventPublisher? events = null)
{
    public async Task<V2Result> ReadAsync(ProtocolExecutionContext execution)
    {
        try { return new(200, Shape(await alerts.ListListenerChannelsAsync(execution.Principal!.UserId, execution.CancellationToken))); }
        catch (UnauthorizedAccessException) { return new(403, null); }
    }

    public Task<V2Result> SaveAsync(ProtocolExecutionContext execution, Guid? id, V2NotificationChannelInput input) => Run(execution, async user =>
    {
        var saved = await alerts.SaveListenerChannelAsync(user, id, new(input.Name ?? "", input.Kind ?? "", input.Enabled, false,
            input.Destination, input.ExpectedRevision, input.Events, input.QuietHours, input.Token, input.ChatId), execution.CancellationToken);
        events?.Publish(user, ClientEvent.Preferences("notifications"));
        var channel = Shape(await alerts.ListListenerChannelsAsync(user, execution.CancellationToken)).Channels.Single(item => item.Id == saved.Id);
        return new(id == null ? 201 : 200, channel);
    });

    public Task<V2Result> TestAsync(ProtocolExecutionContext execution, Guid id, string? kind) => Run(execution, async user =>
        new(202, new V2NotificationTest(await alerts.TestListenerAsync(user, id, kind, execution.CancellationToken))));

    private static async Task<V2Result> Run(ProtocolExecutionContext execution, Func<Guid, Task<V2Result>> action)
    {
        try { return await action(execution.Principal!.UserId); }
        // Another listener's channel answers as missing, so ids can't be probed.
        catch (UnauthorizedAccessException) { return new(404, null); }
        catch (ArgumentException exception) { return new(400, new ClientApiError("invalid_request", exception.Message)); }
        catch (InvalidOperationException) { return new(409, null); }
    }

    private static V2NotificationPreferences Shape(IReadOnlyList<NotificationChannelSummary> channels) => new(
        channels.Select(item => new V2NotificationChannel(item.Channel.Id, item.Channel.DisplayName, item.Channel.Kind, item.Channel.Enabled,
            item.Channel.HasDestination, item.Channel.Revision, item.Channel.Events, item.Channel.QuietHours,
            item.LastStatus == null ? null : new V2NotificationDelivery(item.LastEvent ?? "test", item.LastStatus, item.LastAt!.Value, item.LastError))).ToArray(),
        NotificationDestination.Kinds,
        NotificationEvents.All.Select(item => new V2NotificationEvent(item.Kind, item.Group, item.Heading, item.Personal)).ToArray());
}
