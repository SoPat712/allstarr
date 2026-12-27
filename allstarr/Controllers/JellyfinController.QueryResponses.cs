using System.Collections.Concurrent;
using System.Text.Json;
using allstarr.Services.Jellyfin;

namespace allstarr.Controllers;

public partial class JellyfinController
{
    // A search asks the media server for several things at once, and each answer adds its rows here.
    private readonly ConcurrentDictionary<string, string> _nativeQueryRows = new(JellyfinItemIdComparer.Instance);
    private bool _nativeRowsShared;

    // A search calls this before it starts: its answers arrive side by side, and the request's items aren't made for that.
    private void ShareNativeQueryRows()
    {
        if (_nativeRowsShared) return;
        HttpContext.Items[JellyfinQueryResponseRows.NativeRowsKey] = _nativeQueryRows;
        _nativeRowsShared = true;
    }

    private void CaptureNativeQueryRows(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return;
        if (item.TryGetProperty("Id", out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { } id && !JellyfinItemIdComparer.IsExternalId(id))
        {
            _nativeQueryRows.TryAdd(id, item.GetRawText());
            ShareNativeQueryRows();
            return;
        }
        if (item.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array)
            foreach (var child in items.EnumerateArray()) CaptureNativeQueryRows(child);
    }

    private string PreserveNativeQueryRows(string body) => JellyfinQueryResponseRows.Preserve(body, HttpContext);
}
