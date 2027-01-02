using System.Globalization;
using System.Text.Json;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace allstarr.Filters;

/// <summary>
/// Answers a listing of kinds this server doesn't hold (films, books) with an empty list, as Jellyfin does for a music-only
/// listener. Apps retried a refusal and held back the music they had already found.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class EmptyMusicListingAttribute : ActionFilterAttribute
{
    public static readonly object ItemKey = new();

    /// <summary>Whether the route returns item rows, so that an empty answer means "none here".</summary>
    public static bool Answers(PathString path) => Shape(path) != null;

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!context.HttpContext.Items.ContainsKey(ItemKey)) return;
        var request = context.HttpContext.Request;
        if (JellyfinMusicEndpointPolicy.ItemWithoutExtras(request) is { } item)
        {
            context.Result = new ContentResult { Content = NoExtras(request.Path, item), ContentType = "application/json" };
            return;
        }
        var start = int.TryParse(request.Query["StartIndex"], NumberStyles.None, CultureInfo.InvariantCulture, out var asked) ? asked : 0;
        context.Result = new ContentResult
        {
            Content = string.Format(CultureInfo.InvariantCulture, Shape(request.Path) ?? "[]", start),
            ContentType = "application/json"
        };
    }

    private static string NoExtras(PathString path, string item)
    {
        var none = "{\"Items\":[],\"TotalRecordCount\":0,\"StartIndex\":0";
        var owned = none + ",\"OwnerId\":" + JsonSerializer.Serialize(item) + "}";
        return path.Value!.TrimEnd('/').Split('/')[^1].ToLowerInvariant() switch
        {
            "thememedia" => "{\"ThemeVideosResult\":" + owned + ",\"ThemeSongsResult\":" + owned + ",\"SoundtrackSongsResult\":" + owned + "}",
            "themesongs" or "themevideos" => owned,
            "collections" or "intros" => none + "}",
            _ when path.StartsWithSegments("/MediaSegments", StringComparison.OrdinalIgnoreCase) => none + "}",
            _ => "[]"
        };
    }

    private static string? Shape(PathString path)
    {
        var value = path.Value?.TrimEnd('/') ?? string.Empty;
        if (value.EndsWith("/Items/Latest", StringComparison.OrdinalIgnoreCase) ||
            value.EndsWith("/SyncPlay/List", StringComparison.OrdinalIgnoreCase)) return "[]";
        if (value.EndsWith("/Search/Hints", StringComparison.OrdinalIgnoreCase))
            return """{{"SearchHints":[],"TotalRecordCount":0}}""";
        return value.EndsWith("/Items", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith("/Shows/NextUp", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith("/Persons", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith("/Years", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("/LiveTv/Programs", StringComparison.OrdinalIgnoreCase) ||
               value.EndsWith("Items/Resume", StringComparison.OrdinalIgnoreCase)
            ? """{{"Items":[],"TotalRecordCount":0,"StartIndex":{0}}}"""
            : null;
    }
}
