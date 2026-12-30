using System.Net;
using allstarr.Providers.Contracts;
using allstarr.Core.Protocols;
using allstarr.Filters;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace allstarr.Controllers;

public partial class SubsonicController
{
    [AcceptVerbs("GET", "POST", "HEAD")]
    [Route("rest/download")]
    [Route("rest/download.view")]
    public async Task<IActionResult> Download()
    {
        var parameters = await ExtractAllParameters();
        var id = parameters.GetValueOrDefault("id", "");
        var format = parameters.GetValueOrDefault("f", "xml");
        if (string.IsNullOrWhiteSpace(id))
            return ErrorWithStatus(format, 10, "Missing id parameter", StatusCodes.Status400BadRequest);

        var (isExternal, provider, externalId) = _localLibraryService.ParseSongId(id);
        if (isExternal && await LibraryCopyAsync(id) is { } nativeId)
        {
            id = nativeId;
            parameters = parameters.SetValue("id", nativeId);
            isExternal = false;
        }
        if (!isExternal)
        {
            if (!await HttpContext.RequestServices.GetRequiredService<CleanOnlyProtocolContent>().AllowsAsync(HttpContext, id))
                return StatusCode(403, new { error = CleanOnlyProtocolContent.UnavailableMessage });
            var endpoint = Request.Path.Value?.TrimStart('/') ?? "rest/download";
            return await _proxyService.RelayMediaAsync(endpoint, parameters, HttpContext.RequestAborted, Request.Headers);
        }

        try
        {
            var result = await _streamOpener.OpenAsync(HttpContext,
                CurrentProtocolContext with { RequestedItemId = id, IsOriginalDownload = true },
                provider!, externalId!, ProviderAudioQuality.Any);
            if (result is IStatusCodeActionResult { StatusCode: >= 400 } failure)
            {
                var error = SubsonicExceptionFilter.Map(new HttpRequestException(null, null, (HttpStatusCode)failure.StatusCode.Value));
                return ErrorWithStatus(format, error.Code, error.Message, failure.StatusCode.Value);
            }
            return result;
        }
        catch (Exception exception)
        {
            var error = SubsonicExceptionFilter.Map(exception, HttpContext.RequestAborted.IsCancellationRequested);
            return ErrorWithStatus(format, error.Code, error.Message, error.StatusCode);
        }
    }
}
