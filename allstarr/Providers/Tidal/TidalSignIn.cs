using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace allstarr.Core.Providers.Tidal;

public sealed record TidalSignInResult(byte[]? Secret, string? Error)
{
    public override string ToString() => Error == null ? "TidalSignInResult { Secret = <redacted> }" : $"TidalSignInResult {{ Error = {Error} }}";
}

/// <summary>
/// Turns what a listener pastes into the Tidal account form into the stored credential. A sign-in address is
/// exchanged with the PKCE verifier Allstarr created when it sent that listener to Tidal; a refresh token is
/// checked by renewing it once. Pending sign-ins live in memory for ten minutes, one per dashboard user.
/// </summary>
public sealed class TidalSignIn(TidalAuthClient auth, TimeProvider? time = null)
{
    public const string SettingKey = "refreshToken";
    public const string ClientSettingKey = "clientId";
    private const int MaximumPending = 256;
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, Pending> _pending = new();

    /// <summary>Starts a browser sign-in for this dashboard user and returns the Tidal address to open.</summary>
    public string Start(Guid userId, string? clientId)
    {
        var client = TidalCredential.ValidClientId(clientId) ? clientId!.Trim() : TidalCredential.WebPlayerClientId;
        var now = _time.GetUtcNow();
        foreach (var expired in _pending.Where(item => item.Value.ExpiresAt <= now).Select(item => item.Key).ToArray())
            _pending.TryRemove(expired, out _);
        if (_pending.Count >= MaximumPending) _pending.Clear();
        var challenge = TidalPkce.CreateChallenge();
        _pending[userId] = new(challenge, client, now + PendingLifetime);
        return TidalPkce.BuildAuthorizationUrl(client, challenge);
    }

    public async Task<TidalSignInResult> CompleteAsync(Guid? userId, byte[] supplied, CancellationToken cancellationToken)
    {
        string? pasted, clientId;
        try
        {
            using var document = JsonDocument.Parse(supplied);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return Failed("Paste the Tidal sign-in address or a refresh token.");
            pasted = TidalCredential.Text(document.RootElement, SettingKey)?.Trim();
            clientId = TidalCredential.Text(document.RootElement, ClientSettingKey)?.Trim();
        }
        catch (JsonException)
        {
            return Failed("Paste the Tidal sign-in address or a refresh token.");
        }
        if (string.IsNullOrEmpty(pasted)) return Failed("Paste the Tidal sign-in address or a refresh token.");
        if (!string.IsNullOrEmpty(clientId) && !TidalCredential.ValidClientId(clientId))
            return Failed("The Tidal client ID has letters and digits only. Leave it blank for the standard client.");
        try
        {
            if (TidalPkce.LooksLikeRedirect(pasted)) return await ExchangeAsync(userId, pasted, cancellationToken);
            var credential = new TidalCredential(pasted, string.IsNullOrEmpty(clientId) ? null : clientId);
            var grant = await auth.RefreshAsync(credential, cancellationToken);
            var checkedCredential = credential with
            {
                RefreshToken = grant.RefreshToken ?? credential.RefreshToken,
                UserId = grant.UserId,
                CountryCode = grant.CountryCode
            };
            return new(checkedCredential.ToSecretBytes(), null);
        }
        catch (InvalidOperationException)
        {
            return Failed("Tidal refused the sign-in. Start it again from the sign-in link.");
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Unauthorized)
        {
            return Failed("Tidal did not accept this sign-in. Sign in again and paste the new address.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException &&
                                          !cancellationToken.IsCancellationRequested)
        {
            return Failed("Tidal could not be reached. Try again in a moment.");
        }
    }

    private async Task<TidalSignInResult> ExchangeAsync(Guid? userId, string pasted, CancellationToken cancellationToken)
    {
        var code = TidalPkce.ExtractAuthorizationCode(pasted);
        if (code == null) return Failed("The pasted address has no sign-in code. Copy the address Tidal sends you to after signing in.");
        if (userId is not { } user || !_pending.TryRemove(user, out var pending) || pending.ExpiresAt <= _time.GetUtcNow())
            return Failed("Open the Tidal sign-in link again, sign in, then paste the address within ten minutes.");
        var grant = await auth.ExchangeCodeAsync(pending.ClientId, code, pending.Challenge, cancellationToken);
        if (string.IsNullOrWhiteSpace(grant.RefreshToken))
            return Failed("Tidal did not return a lasting sign-in. Sign in again.");
        return new(new TidalCredential(grant.RefreshToken, pending.ClientId, grant.UserId, grant.CountryCode).ToSecretBytes(), null);
    }

    private static TidalSignInResult Failed(string error) => new(null, error);

    private sealed record Pending(TidalPkceChallenge Challenge, string ClientId, DateTimeOffset ExpiresAt);
}
