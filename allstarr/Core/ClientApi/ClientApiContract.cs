using System.Text.Json;
using System.Text.Json.Serialization;

namespace allstarr.Core.ClientApi;

public static class ClientApiContract
{
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    { DictionaryKeyPolicy = JsonNamingPolicy.CamelCase, NumberHandling = JsonNumberHandling.Strict };
}

public sealed record KaraokeModelMetadata(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("computeUnits")] string ComputeUnits,
    [property: JsonPropertyName("format")] string Format,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("license")] string License);

public sealed record ClientApiError(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("error")] string Error)
{
    public static int NormalizeStatus(int status) => status switch
    {
        400 or 401 or 403 or 404 or 409 or 416 => status,
        405 or 406 or 413 or 415 or 422 => 400,
        _ => 503
    };

    public static ClientApiError ForStatus(int status) => NormalizeStatus(status) switch
    {
        400 => new("invalid_request", "The request is invalid."),
        401 => new("unauthorized", "A valid Jellyfin user token is required."),
        403 => new("forbidden", "This token is not bound to an available listener."),
        404 => new("not_found", "The requested resource was not found."),
        409 => new("conflict", "The request conflicts with the current state."),
        416 => new("range_not_satisfiable", "The requested range cannot be satisfied."),
        _ => new("unavailable", "The service is temporarily unavailable.")
    };

    public static Task WriteAsync(HttpContext context, int status)
    {
        context.Response.StatusCode = NormalizeStatus(status);
        return context.Response.WriteAsJsonAsync(ForStatus(status), ClientApiContract.JsonOptions, context.RequestAborted);
    }
}
