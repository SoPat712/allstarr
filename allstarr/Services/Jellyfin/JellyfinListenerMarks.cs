using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.Extensions.Options;

namespace allstarr.Services.Jellyfin;

/// <summary>
/// A listener's hearts, play counts and last plays on Jellyfin, read and written with the server's API key on the
/// listener's behalf. Jellyfin lets all three be set, so all three can follow a song to a new id.
/// </summary>
public sealed class JellyfinListenerMarks : ILibraryListenerMarksBackend
{
    private const int PageSize = 500;
    private const int MaxItems = 50_000;
    private readonly HttpClient _http;
    private readonly JellyfinSettings _settings;

    public JellyfinListenerMarks(IHttpClientFactory clients, IOptions<JellyfinSettings> settings)
        : this(clients.CreateClient(JellyfinLibraryCatalogScanner.HttpClientName), settings.Value) { }

    public JellyfinListenerMarks(HttpClient http, JellyfinSettings settings) => (_http, _settings) = (http, settings);

    public ProtocolKind Protocol => ProtocolKind.Jellyfin;
    public bool CarriesPlays => true;

    public async Task<IReadOnlyList<ListenerMark>?> ReadAsync(UserRecord listener, CancellationToken token)
    {
        if (!Configured) return null;
        var marks = new Dictionary<string, ListenerMark>(StringComparer.Ordinal);
        foreach (var filter in new[] { "IsFavorite", "IsPlayed" })
        {
            for (var offset = 0; offset < MaxItems; offset += PageSize)
            {
                using var response = await SendAsync(HttpMethod.Get,
                    $"Items?UserId={Escape(listener.BackendPrincipalId)}&Recursive=true&IncludeItemTypes=Audio&Filters={filter}" +
                    $"&EnableUserData=true&StartIndex={offset}&Limit={PageSize}", null, token);
                if (!response.IsSuccessStatusCode) return null;
                using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
                var items = document.RootElement.TryGetProperty("Items", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().ToArray() : [];
                foreach (var item in items)
                    if (Read(item) is { } mark) marks[mark.BackendItemId] = mark;
                if (items.Length < PageSize) break;
            }
        }
        return marks.Values.ToArray();
    }

    public async Task<ListenerMark?> ReadItemAsync(UserRecord listener, string backendItemId, CancellationToken token)
    {
        if (!Configured) return null;
        using var response = await SendAsync(HttpMethod.Get,
            $"Items?UserId={Escape(listener.BackendPrincipalId)}&Ids={Escape(backendItemId)}&EnableUserData=true", null, token);
        if (!response.IsSuccessStatusCode) return null;
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var item = document.RootElement.TryGetProperty("Items", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().FirstOrDefault() : default;
        return item.ValueKind == JsonValueKind.Object ? Read(item) ?? new(backendItemId, false, 0, null) : null;
    }

    public async Task<bool> WriteAsync(UserRecord listener, string backendItemId, ListenerMarkChange change, CancellationToken token)
    {
        if (!Configured) return false;
        // Only the fields given are changed; a heart is only ever set, never taken away.
        var body = new Dictionary<string, object>();
        if (change.Favorite) body["IsFavorite"] = true;
        if (change.PlayCount is { } count)
        {
            body["PlayCount"] = count;
            body["Played"] = true;
        }
        if (change.LastPlayedAt is { } played) body["LastPlayedDate"] = played.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        if (body.Count == 0) return true;
        var json = JsonSerializer.Serialize(body);
        using var current = await SendAsync(HttpMethod.Post,
            $"UserItems/{Escape(backendItemId)}/UserData?userId={Escape(listener.BackendPrincipalId)}", json, token);
        if (current.IsSuccessStatusCode) return true;
        if (current.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)) return false;
        // Servers before 10.9 have only the older route.
        using var legacy = await SendAsync(HttpMethod.Post,
            $"Users/{Escape(listener.BackendPrincipalId)}/Items/{Escape(backendItemId)}/UserData", json, token);
        return legacy.IsSuccessStatusCode;
    }

    private bool Configured => !string.IsNullOrWhiteSpace(_settings.Url) && !string.IsNullOrWhiteSpace(_settings.ApiKey);

    private static ListenerMark? Read(JsonElement item)
    {
        var id = item.TryGetProperty("Id", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(id)) return null;
        var data = item.TryGetProperty("UserData", out var userData) && userData.ValueKind == JsonValueKind.Object ? userData : default;
        var favorite = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("IsFavorite", out var heart) && heart.ValueKind == JsonValueKind.True;
        var count = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("PlayCount", out var plays) && plays.TryGetInt32(out var number) ? Math.Max(0, number) : 0;
        DateTimeOffset? last = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("LastPlayedDate", out var date) &&
            date.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(date.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
        return new(id, favorite, count, last);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? json, CancellationToken token)
    {
        using var message = new HttpRequestMessage(method, new Uri(new Uri(_settings.Url!.TrimEnd('/') + "/"), path));
        message.Headers.TryAddWithoutValidation("Authorization",
            AuthHeaderHelper.CreateAuthHeader(_settings.ApiKey!, "Allstarr", "Server", "allstarr-server", AppVersion.Version));
        if (json != null) message.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _http.SendAsync(message, token);
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);
}
