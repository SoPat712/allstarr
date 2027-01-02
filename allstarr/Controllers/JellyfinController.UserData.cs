using System.Globalization;
using System.Text.Json.Nodes;
using allstarr.Core.Favorites;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Filters;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

[TypeFilter(typeof(JellyfinHistoryQueryFilter))]
public partial class JellyfinController
{
    [HttpPost("UserPlayedItems/{itemId}")]
    [HttpDelete("UserPlayedItems/{itemId}")]
    [HttpPost("Users/{userId}/PlayedItems/{itemId}")]
    [HttpDelete("Users/{userId}/PlayedItems/{itemId}")]
    public async Task<IActionResult> SetProviderPlayed(string itemId, string? userId = null)
    {
        if (!itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase))
            return await ProxyRequest(Request.Path.Value!.TrimStart('/'));
        var playedAt = DateTimeOffset.UtcNow;
        var date = Request.Query["DatePlayed"].ToString();
        if (date.Length > 0 && !DateTimeOffset.TryParseExact(date, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out playedAt) &&
            !DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out playedAt))
            return BadRequest(new { error = "DatePlayed is invalid" });
        return await ChangeProviderUserDataAsync(itemId, userId, (state, context) =>
            state.SetPlayedAsync(context, itemId, HttpMethods.IsPost(Request.Method), playedAt, HttpContext.RequestAborted));
    }

    [HttpPost("UserItems/{itemId}/Rating")]
    [HttpDelete("UserItems/{itemId}/Rating")]
    [HttpPost("Users/{userId}/Items/{itemId}/Rating")]
    [HttpDelete("Users/{userId}/Items/{itemId}/Rating")]
    public async Task<IActionResult> SetProviderRating(string itemId, string? userId = null, [FromQuery] bool? likes = null)
    {
        if (!itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase))
            return await ProxyRequest(Request.Path.Value!.TrimStart('/'));
        // Jellyfin apps rate with a thumb: up is the best rating, down the worst, and neither takes it away.
        var rating = HttpMethods.IsDelete(Request.Method) || likes == null ? 0 : likes.Value ? 5 : 1;
        return await ChangeProviderUserDataAsync(itemId, userId, (state, context) =>
            state.SetRatingAsync(context, itemId, rating, HttpContext.RequestAborted));
    }

    [HttpGet("UserItems/{itemId}/UserData")]
    [HttpGet("Users/{userId}/Items/{itemId}/UserData")]
    public async Task<IActionResult> GetProviderUserData(string itemId, string? userId = null) =>
        itemId.StartsWith("ext-", StringComparison.OrdinalIgnoreCase)
            ? await ChangeProviderUserDataAsync(itemId, userId, (_, _) => Task.FromResult(true))
            : await ProxyRequest(Request.Path.Value!.TrimStart('/'));

    // Changes what the listener has on a service's item and answers with all of it, like Jellyfin does.
    private async Task<IActionResult> ChangeProviderUserDataAsync(string itemId, string? userId,
        Func<ProviderUserDataStore, ProtocolExecutionContext, Task<bool>> change)
    {
        var context = HttpContext.RequireProtocolExecutionContext();
        if (new[] { userId, Request.Query["UserId"].ToString() }.Any(value =>
                !string.IsNullOrWhiteSpace(value) && value != context.VerifiedBackendPrincipalId))
            return StatusCode(StatusCodes.Status403Forbidden);
        var state = HttpContext.RequestServices.GetRequiredService<ProviderUserDataStore>();
        if (!await change(state, context)) return StatusCode(StatusCodes.Status403Forbidden);
        var saved = await state.ReadForRequestAsync(HttpContext, [itemId]);
        var favorites = HttpContext.RequestServices.GetService<FavoriteViewReader>();
        var favorite = favorites != null && (await favorites.ReadForRequestAsync(HttpContext)).Any(item => item.ItemId == itemId);
        var data = new JsonObject { ["ItemId"] = itemId, ["Key"] = itemId, ["IsFavorite"] = favorite };
        MusicUserDataProjection.Jellyfin(data, saved.GetValueOrDefault(itemId) ?? new());
        Response.Headers.CacheControl = "private, no-store";
        return new JsonResult(data);
    }
}
