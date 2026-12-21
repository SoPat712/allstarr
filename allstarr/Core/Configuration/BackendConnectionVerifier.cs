using allstarr.Core.Identity;
using System.Text;
using System.Text.Json;
using allstarr.Core.Playlists.Targets;
using allstarr.Models.Settings;
using allstarr.Services.Admin;

namespace allstarr.Core.Configuration;

public interface IBackendConnectionVerifier
{
    Task<AdminOidcBackendUser?> VerifyAsync(BackendType backend, string endpoint, string username, string password, CancellationToken token);
    Task<bool> VerifyUserTokenAsync(string endpoint, string principalId, string credential, CancellationToken token);
    Task<bool> VerifyServiceAsync(string endpoint, string principalId, string credential, CancellationToken token);

    /// <summary>
    /// The person's playlists on a Jellyfin server whose name contains the text, read with the given key, or null when
    /// they cannot be read. Only a playlist with exactly that name is asked whether the person may change it.
    /// </summary>
    Task<IReadOnlyList<BackendPlaylistSummary>?> FindPlaylistsAsync(string endpoint, string principalId, string credential,
        string name, CancellationToken token) => Task.FromResult<IReadOnlyList<BackendPlaylistSummary>?>(null);

    /// <summary>
    /// The enabled administrator accounts of a Jellyfin server, read with a server key; null when the server refuses the
    /// key. Throws when the server cannot be reached or answers with an error, so a caller can try again later.
    /// </summary>
    Task<IReadOnlyList<AdminOidcBackendUser>?> ReadAdministratorsAsync(string endpoint, string credential, CancellationToken token) =>
        Task.FromResult<IReadOnlyList<AdminOidcBackendUser>?>(null);

    /// <summary>
    /// Signs out the media-server session a verification opened, for a caller that does not keep its token. Best effort:
    /// a server that cannot be reached keeps the session until it expires there.
    /// </summary>
    Task EndSessionAsync(BackendType backend, string endpoint, AdminOidcBackendUser verified, CancellationToken token) =>
        Task.CompletedTask;

    /// <summary>
    /// Signs an administrator in to a Jellyfin server for a dashboard session of its own, the way the sign-in page does,
    /// apart from the token setup may keep for library scans: signing out of the dashboard then never ends scan access.
    /// Null when the server does not confirm an active administrator.
    /// </summary>
    Task<BackendDashboardSignIn?> SignInForDashboardAsync(string endpoint, string username, string password, CancellationToken token) =>
        Task.FromResult<BackendDashboardSignIn?>(null);
}

/// <summary>A media-server sign-in made for one dashboard session.</summary>
public sealed record BackendDashboardSignIn(AdminOidcBackendUser User, string? ServerId);

public sealed class BackendConnectionVerifier(IHttpClientFactory clients) : IBackendConnectionVerifier
{
    public const string HttpClientName = "backend-setup";

    public async Task<bool> VerifyServiceAsync(string endpoint, string principalId, string credential, CancellationToken token)
    {
        using var client = clients.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(15);
        client.MaxResponseContentBufferSize = 1024 * 1024;
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint + "/Users/" + Uri.EscapeDataString(principalId));
        request.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(credential));
        using var response = await client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) return false;
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        return AdminBackendIdentity.TryReadJellyfin(document.RootElement, principalId, credential, out var user) && user.IsAdministrator;
    }

    public async Task<IReadOnlyList<AdminOidcBackendUser>?> ReadAdministratorsAsync(string endpoint, string credential, CancellationToken token)
    {
        using var client = clients.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(15);
        client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint + "/Users");
        request.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(credential));
        using var response = await client.SendAsync(request, token);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) return null;
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("The media server's user list is not a list.");
        var administrators = new List<AdminOidcBackendUser>();
        foreach (var item in document.RootElement.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("Id", out var id) && id.ValueKind == JsonValueKind.String &&
                id.GetString() is { Length: > 0 } userId &&
                AdminBackendIdentity.TryReadJellyfin(item, userId, credential, out var user) && user.IsAdministrator)
                administrators.Add(user);
        return administrators;
    }

    public async Task<IReadOnlyList<BackendPlaylistSummary>?> FindPlaylistsAsync(string endpoint, string principalId, string credential,
        string name, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(principalId) || string.IsNullOrWhiteSpace(credential)) return null;
        using var client = clients.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(15);
        client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        var user = Uri.EscapeDataString(principalId);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint + "/Items?userId=" + user +
            "&IncludeItemTypes=Playlist&Recursive=true&Fields=ChildCount&StartIndex=0&Limit=200&SearchTerm=" + Uri.EscapeDataString(name));
        request.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(credential));
        using var response = await client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) return null;
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        if (!document.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        var found = new List<BackendPlaylistSummary>();
        foreach (var item in items.EnumerateArray())
        {
            var id = item.TryGetProperty("Id", out var idValue) && idValue.ValueKind == JsonValueKind.String ? idValue.GetString() : null;
            var title = item.TryGetProperty("Name", out var nameValue) && nameValue.ValueKind == JsonValueKind.String ? nameValue.GetString() : null;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;
            var writable = false;
            if (string.Equals(title.Trim(), name, StringComparison.Ordinal))
            {
                // An empty add asks the server whether this person may change the playlist, without changing it.
                using var probe = new HttpRequestMessage(HttpMethod.Post,
                    endpoint + "/Playlists/" + Uri.EscapeDataString(id) + "/Items?UserId=" + user);
                probe.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(credential));
                using var answer = await client.SendAsync(probe, token);
                writable = answer.StatusCode == System.Net.HttpStatusCode.NoContent;
            }
            found.Add(new BackendPlaylistSummary(id, title, Writable: writable));
        }
        return found;
    }

    public async Task<bool> VerifyUserTokenAsync(string endpoint, string principalId, string credential, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(principalId)) return false;
        using var client = clients.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(15);
        client.MaxResponseContentBufferSize = 1024 * 1024;
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint + "/Users/Me");
        request.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(credential));
        using var response = await client.SendAsync(request, token);
        if (!response.IsSuccessStatusCode) return false;
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        return AdminBackendIdentity.TryReadJellyfin(document.RootElement, principalId, credential, out var user) && user.IsAdministrator;
    }

    public async Task<AdminOidcBackendUser?> VerifyAsync(BackendType backend, string endpoint, string username, string password, CancellationToken token)
    {
        using var client = clients.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(15);
        client.MaxResponseContentBufferSize = 1024 * 1024;
        if (backend == BackendType.Subsonic)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint + "/rest/getUser.view")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["u"] = username,
                    ["p"] = password,
                    ["username"] = username,
                    ["v"] = "1.16.1",
                    ["c"] = "allstarr-setup",
                    ["f"] = "json"
                })
            };
            using var response = await client.SendAsync(request, token);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            return AdminBackendIdentity.TryReadSubsonic(document.RootElement, username, out var user) ? user : null;
        }
        using var login = new HttpRequestMessage(HttpMethod.Post, endpoint + "/Users/AuthenticateByName")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { Username = username, Pw = password }), Encoding.UTF8, "application/json")
        };
        login.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader("", "AllstarrSetup", "WebUI", "allstarr-setup", "1"));
        using var result = await client.SendAsync(login, token);
        if (!result.IsSuccessStatusCode) return null;
        using var authentication = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync(token));
        var root = authentication.RootElement;
        if (!root.TryGetProperty("AccessToken", out var access) || string.IsNullOrWhiteSpace(access.GetString()) ||
            !root.TryGetProperty("User", out var userObject) || !userObject.TryGetProperty("Id", out var userId) ||
            string.IsNullOrWhiteSpace(userId.GetString())) return null;
        var accessToken = access.GetString()!;
        AdminOidcBackendUser? administrator = null;
        try
        {
            using var verify = new HttpRequestMessage(HttpMethod.Get, endpoint + "/Users/Me");
            verify.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(accessToken));
            using var verified = await client.SendAsync(verify, token);
            if (!verified.IsSuccessStatusCode) return null;
            using var identity = JsonDocument.Parse(await verified.Content.ReadAsByteArrayAsync(token));
            return AdminBackendIdentity.TryReadJellyfin(identity.RootElement, userId.GetString()!, accessToken, out administrator)
                ? administrator : null;
        }
        finally
        {
            // A sign-in that did not verify an administrator is never used, so its session is closed at once.
            if (administrator is not { IsAdministrator: true })
                await LogoutAsync(client, endpoint, accessToken, CancellationToken.None);
        }
    }

    public async Task<BackendDashboardSignIn?> SignInForDashboardAsync(string endpoint, string username, string password,
        CancellationToken token)
    {
        using var client = clients.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(15);
        client.MaxResponseContentBufferSize = 1024 * 1024;
        using var login = new HttpRequestMessage(HttpMethod.Post, endpoint + "/Users/AuthenticateByName")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { Username = username, Pw = password }), Encoding.UTF8, "application/json")
        };
        // The same client name as the sign-in page, and a device of its own: Jellyfin ends earlier sessions of a device
        // when it signs in again, so sharing setup's device would end the token kept for library scans.
        login.Headers.TryAddWithoutValidation("Authorization",
            AuthHeaderHelper.CreateAuthHeader("", "AllstarrAdmin", "WebUI", Guid.NewGuid().ToString("N"), "1.0.0"));
        using var result = await client.SendAsync(login, token);
        if (!result.IsSuccessStatusCode) return null;
        using var authentication = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync(token));
        var root = authentication.RootElement;
        if (!root.TryGetProperty("AccessToken", out var access) || access.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(access.GetString()) || !root.TryGetProperty("User", out var userObject) ||
            !userObject.TryGetProperty("Id", out var userId) || userId.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(userId.GetString())) return null;
        var accessToken = access.GetString()!;
        var serverId = root.TryGetProperty("ServerId", out var server) && server.ValueKind == JsonValueKind.String
            ? server.GetString() : null;
        AdminOidcBackendUser? administrator = null;
        try
        {
            using var verify = new HttpRequestMessage(HttpMethod.Get, endpoint + "/Users/Me");
            verify.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(accessToken));
            using var verified = await client.SendAsync(verify, token);
            if (!verified.IsSuccessStatusCode) return null;
            using var identity = JsonDocument.Parse(await verified.Content.ReadAsByteArrayAsync(token));
            return AdminBackendIdentity.TryReadJellyfin(identity.RootElement, userId.GetString()!, accessToken, out administrator) &&
                administrator.IsAdministrator
                ? new BackendDashboardSignIn(administrator, serverId) : null;
        }
        finally
        {
            if (administrator is not { IsAdministrator: true })
                await LogoutAsync(client, endpoint, accessToken, CancellationToken.None);
        }
    }

    public async Task EndSessionAsync(BackendType backend, string endpoint, AdminOidcBackendUser verified, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(verified);
        if (backend != BackendType.Jellyfin || string.IsNullOrWhiteSpace(verified.AccessToken)) return;
        using var client = clients.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(15);
        await LogoutAsync(client, endpoint, verified.AccessToken, token);
    }

    // Jellyfin keeps a device entry for every session; the setup checks sign out of theirs when the token is not kept.
    private static async Task LogoutAsync(HttpClient client, string endpoint, string accessToken, CancellationToken token)
    {
        try
        {
            using var logout = new HttpRequestMessage(HttpMethod.Post, endpoint + "/Sessions/Logout");
            logout.Headers.TryAddWithoutValidation("Authorization", AuthHeaderHelper.CreateAuthHeader(accessToken));
            using var response = await client.SendAsync(logout, token);
        }
        catch (Exception error) when (error is HttpRequestException || error is TaskCanceledException && !token.IsCancellationRequested) { }
    }
}
