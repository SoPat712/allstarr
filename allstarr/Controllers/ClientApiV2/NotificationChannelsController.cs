using System.ComponentModel;
using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers.ClientApiV2;

[Route("allstarr/v1/me/preferences/notifications")]
public sealed class NotificationChannelsController(V2NotificationEndpoints notifications) : ClientApiV2ControllerBase
{
    [HttpGet]
    [EndpointName("getNotificationPreferencesV2")]
    [EndpointDescription("Reads this listener's own notification channels (ntfy, Discord, Telegram, Gotify or webhook) with the events each sends, its quiet hours and its latest delivery, plus the channel kinds and events there are (session feature notificationChannels). Destinations and tokens are never returned. Can be batched.")]
    [ProducesResponseType<V2NotificationPreferences>(200)]
    [ProducesResponseType(304)]
    public async Task<IActionResult> Read() => Respond(await notifications.ReadAsync(Execution));

    [HttpPost("channels")]
    [EndpointName("addNotificationChannelV2")]
    [EndpointDescription("Adds a notification channel for this listener. A destination must use a host an administrator permitted. Destinations and tokens are stored encrypted and never returned. 400 carries a sentence to show.")]
    [ProducesResponseType<V2NotificationChannel>(201)]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> Add([FromBody] V2NotificationChannelInput input) => Respond(await notifications.SaveAsync(Execution, null, input));

    [HttpPatch("channels/{id:guid}")]
    [EndpointName("updateNotificationChannelV2")]
    [EndpointDescription("Changes one of this listener's notification channels. Send expectedRevision from the last read (409 when it moved on). Leave destination, token and chatId out to keep the saved destination; events changes only the events named; quietHours left out stays as it is.")]
    [ProducesResponseType<V2NotificationChannel>(200)]
    [ProducesResponseType(409)]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> Update(Guid id, [FromBody] V2NotificationChannelInput input) => Respond(await notifications.SaveAsync(Execution, id, input));

    [HttpPost("channels/{id:guid}/test")]
    [EndpointName("testNotificationChannelV2")]
    [EndpointDescription("Queues a test message on one of this listener's enabled channels, at most once a minute (409 sooner). With kind, sends that good-news event's wording filled with example values.")]
    [ProducesResponseType<V2NotificationTest>(202)]
    [ProducesResponseType(409)]
    public async Task<IActionResult> Test(Guid id,
        [FromQuery, Description("A good-news event name such as weekly-mixes-ready; leave out for the plain test message.")] string? kind = null) =>
        Respond(await notifications.TestAsync(Execution, id, kind));
}
