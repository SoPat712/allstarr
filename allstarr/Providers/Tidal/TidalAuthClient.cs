// Token handling adapted from V1ck3s/octo-fiesta (octo-fiesta/Services/Tidal/TidalAuthService.cs),
// revision 7d7bd1a01a62538f752f1bb28cc64bf62f96b586, licensed under GPL-3.0.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Capabilities;

namespace allstarr.Core.Providers.Tidal;

/// <summary>An access token minted for one account revision, with the country its catalog is read in.</summary>
public sealed record TidalSession(string AccessToken, string CountryCode, string? UserId, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"TidalSession {{ CountryCode = {CountryCode}, AccessToken = <redacted> }}";
}

/// <summary>What Tidal's token endpoint returned: a refresh token only after a sign-in, never after a renewal.</summary>
public sealed record TidalTokenGrant(string AccessToken, string? RefreshToken, TimeSpan ExpiresIn, string? UserId, string? CountryCode)
{
    public override string ToString() => "TidalTokenGrant { <redacted> }";
}

/// <summary>
/// Owns Tidal's OAuth token endpoint and the in-memory access tokens of each account revision. Access tokens are
/// renewed from the account's refresh token ten minutes before they expire, one renewal at a time per account;
/// a rejected token is evicted only from its own account. Nothing here is persisted or logged.
/// </summary>
public sealed class TidalAuthClient
{
    public const string HttpClientName = "TidalApi";
    public const string TokenUrl = "https://auth.tidal.com/v1/oauth2/token";
    public const string ApiBaseUrl = "https://api.tidal.com/v1/";
    private const int MaximumSessions = 256;
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(10);
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, TidalSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public TidalAuthClient(HttpClient http, TimeProvider? time = null)
    {
        _http = http;
        _time = time ?? TimeProvider.System;
    }

    public async Task<TidalSession> GetSessionAsync(
        ProviderAccountContext account, TidalCredential credential, bool renew, CancellationToken cancellationToken)
    {
        var key = SessionKey(account, credential);
        if (!renew && Usable(key) is { } cached) return cached;
        if (_locks.Count >= MaximumSessions * 4) _locks.Clear();
        var gate = _locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!renew && Usable(key) is { } current) return current;
            _sessions.TryRemove(key, out _);
            var grant = await RefreshAsync(credential, cancellationToken);
            var country = TidalCredential.NormalizeCountry(grant.CountryCode) ?? credential.CountryCode ??
                          await ReadCountryAsync(grant.AccessToken, cancellationToken) ?? "US";
            var session = new TidalSession(grant.AccessToken, country, grant.UserId ?? credential.UserId,
                _time.GetUtcNow() + grant.ExpiresIn);
            if (_sessions.Count >= MaximumSessions) _sessions.Clear();
            _sessions[key] = session;
            return session;
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<TidalTokenGrant> RefreshAsync(TidalCredential credential, CancellationToken cancellationToken) =>
        RequestTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = credential.EffectiveClientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = credential.RefreshToken,
            ["scope"] = TidalPkce.Scope
        }, cancellationToken);

    public Task<TidalTokenGrant> ExchangeCodeAsync(
        string clientId, string code, TidalPkceChallenge challenge, CancellationToken cancellationToken) =>
        RequestTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = TidalPkce.RedirectUri,
            ["code_verifier"] = challenge.CodeVerifier,
            ["client_unique_key"] = challenge.ClientUniqueKey,
            ["scope"] = TidalPkce.Scope
        }, cancellationToken);

    private TidalSession? Usable(string key) =>
        _sessions.TryGetValue(key, out var session) && session.ExpiresAt - RenewBefore > _time.GetUtcNow() ? session : null;

    private async Task<TidalTokenGrant> RequestTokenAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // An expired or revoked grant is a sign-in problem, not an outage.
            var status = response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? HttpStatusCode.Unauthorized : response.StatusCode;
            throw new HttpRequestException("Tidal did not issue an access token.", null, status);
        }
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
        var root = document.RootElement;
        var access = root.ValueKind == JsonValueKind.Object ? TidalCredential.Text(root, "access_token") : null;
        if (string.IsNullOrWhiteSpace(access))
            throw new HttpRequestException("Tidal returned an incomplete token response.", null, HttpStatusCode.BadGateway);
        var seconds = root.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var value) && value > 0
            ? value : 3600;
        string? userId = null, country = null;
        if (root.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object)
        {
            userId = TidalCredential.Text(user, "userId");
            country = TidalCredential.Text(user, "countryCode");
        }
        userId ??= TidalCredential.Text(root, "user_id");
        var refresh = TidalCredential.Text(root, "refresh_token");
        return new(access, string.IsNullOrWhiteSpace(refresh) ? null : refresh, TimeSpan.FromSeconds(seconds),
            userId, TidalCredential.NormalizeCountry(country));
    }

    private async Task<string?> ReadCountryAsync(string accessToken, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ApiBaseUrl + "sessions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? TidalCredential.NormalizeCountry(TidalCredential.Text(document.RootElement, "countryCode")) : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException)
        {
            return null;
        }
    }

    private static string SessionKey(ProviderAccountContext account, TidalCredential credential) =>
        $"{account.AccountId:N}:{account.Revision}:{credential.EffectiveClientId}:" +
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(credential.RefreshToken)));
}
