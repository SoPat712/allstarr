using System.Text.Json.Nodes;
using System.Xml.Linq;
using allstarr.Services.Subsonic;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Controllers;

public partial class SubsonicController
{
    // The client's authentication and format parameters, for a backend read made on its behalf.
    private static readonly IReadOnlySet<string> RelayAuthParameters =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "u", "p", "t", "s", "apiKey", "v", "c", "f"
        };

    [HttpGet, HttpPost]
    [Route("rest/getOpenSubsonicExtensions")]
    [Route("rest/getOpenSubsonicExtensions.view")]
    public async Task<IActionResult> GetOpenSubsonicExtensions()
    {
        var parameters = await _requestParser.ExtractAllParametersAsync(Request);
        var format = RequestedFormat(parameters);
        SubsonicProxyResponse? availableExtensions = null;
        try
        {
            availableExtensions = await _proxyService.RelayRawAsync(
                "rest/getOpenSubsonicExtensions.view",
                parameters.SetValue("f", format),
                HttpContext.RequestAborted);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "Could not read backend OpenSubsonic extensions ({ExceptionType})",
                exception.GetType().Name);
        }
        var lyricsDiscovery = SubsonicLyricsDiscovery.Merge(availableExtensions, format);
        return MergePlayQueueExtension(lyricsDiscovery, format);
    }

    private static ContentResult JsonContent(JsonObject value) => new()
    {
        Content = value.ToJsonString(),
        ContentType = "application/json",
        StatusCode = StatusCodes.Status200OK
    };

    private static ContentResult XmlContent(XDocument value) => new()
    {
        Content = value.ToString(),
        ContentType = "application/xml",
        StatusCode = StatusCodes.Status200OK
    };

    private static string RequestedFormat(SubsonicRequestParameters parameters) =>
        parameters.GetValueOrDefault("f", "xml").Equals("json", StringComparison.OrdinalIgnoreCase)
            ? "json"
            : "xml";
}
