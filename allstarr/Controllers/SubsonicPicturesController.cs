using allstarr.Services.Subsonic;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

/// <summary>
/// Navidrome links to artist pictures under its own share address, and apps open those links without signing in. The link's
/// token is Navidrome's to check, and nothing but a picture is passed on.
/// </summary>
[ApiController]
public sealed class SubsonicPicturesController(SubsonicProxyService subsonic) : ControllerBase
{
    [HttpGet("share/img/{token}")]
    [HttpHead("share/img/{token}")]
    public async Task<IActionResult> Get(string token, CancellationToken cancellationToken)
    {
        if (!token.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '.' or '-' or '_')) return NotFound();
        var options = new[] { "size", "square" }.Where(name => Request.Query.ContainsKey(name))
            .Select(name => new SubsonicParameter(name, Request.Query[name].ToString(), SubsonicParameterSource.Query)).ToArray();
        SubsonicProxyResponse picture;
        try { picture = await subsonic.RelayRawAsync($"share/img/{token}", new("GET", null, null, options), cancellationToken); }
        catch (HttpRequestException) { return StatusCode(StatusCodes.Status502BadGateway); }
        if (!picture.IsSuccessStatusCode || picture.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true) return NotFound();
        if (picture.Headers.TryGetValue("Cache-Control", out var caching)) Response.Headers.CacheControl = caching;
        return File(picture.Body, picture.ContentType);
    }
}
