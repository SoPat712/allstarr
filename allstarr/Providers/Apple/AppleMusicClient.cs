using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Providers.Spotify;
using allstarr.Core.Storage;

namespace allstarr.Core.Providers.AppleMusicKit;

public sealed record AppleMusicCredential(string MusicUserToken, string Storefront)
{
    public override string ToString() => $"Apple Music credential ({Storefront})";
    public static AppleMusicCredential? Read(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            string? token = null;
            string? storefront = DefaultStorefront;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String) continue;
                if (property.Name.Equals("MusicUserToken", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("media-user-token", StringComparison.OrdinalIgnoreCase) ||
                    property.Name.Equals("mediaUserToken", StringComparison.OrdinalIgnoreCase))
                    token = property.Value.GetString();
                if (property.Name.Equals("Storefront", StringComparison.OrdinalIgnoreCase))
                    storefront = NormalizeStorefront(property.Value.GetString());
            }
            return string.IsNullOrWhiteSpace(token) || token.Length > 16_384 ||
                   token.Any(character => char.IsControl(character) || character is ';' or ',') ||
                   storefront == null
                ? null : new(token.Trim(), storefront);
        }
        catch (JsonException) { return null; }
    }

    public const string DefaultStorefront = "us";

    public static string? NormalizeStorefront(string? value)
    {
        var storefront = value?.Trim().ToLowerInvariant() ?? "";
        return storefront.Length == 2 && storefront.All(character => character is >= 'a' and <= 'z')
            ? storefront : null;
    }
}

public sealed class AppleMusicClient(HttpClient http, AppleWebTokenProvider tokens,
    IProviderAccountSecretAccessor secrets, IProviderAccountSettingsReader? settings = null, TimeProvider? time = null)
{
    public const string HttpClientName = "AppleMusicApi";
    public const string ProviderId = ProviderIds.AppleMusicKit;

    // Older spellings of the Apple Music id that stored rows and links still carry. The registry resolves each to
    // ProviderId, so it must list every valid id NormalizeProviderId maps there ("apple_music" is not a valid id).
    public static readonly string[] CompatibilityAliases = [.. ProviderIds.AppleMusicKitAliases];
    public static readonly Uri ApiOrigin = new("https://amp-api.music.apple.com/");
    private const int MaximumResponseBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan RateLimitFallback = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RateLimitMaximum = TimeSpan.FromHours(1);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly Lock rateLimitLock = new();
    // Apple's waits apply per kind of request: its catalog search can refuse for hours while lookups by id or ISRC and
    // library reads still answer, so a search refusal must not hold those back (playback finds Apple's copy by ISRC).
    private readonly Dictionary<RateLimitLane, RateLimitHold> rateLimits = [];
    // Apple refuses catalog search for a while at a time ("Too Many Requests", no Retry-After), and asking again every 30
    // seconds only keeps it refusing. Each refusal in a row without a Retry-After doubles the pause, up to this.
    private static readonly TimeSpan RepeatedRateLimitMaximum = TimeSpan.FromMinutes(15);

    private enum RateLimitLane { Search, Lookup }

    private sealed class RateLimitHold
    {
        public DateTimeOffset Until { get; set; }
        public int InARow { get; set; }
    }

    private static RateLimitLane LaneOf(Uri uri) => uri.AbsolutePath.Contains("/search", StringComparison.Ordinal)
        ? RateLimitLane.Search : RateLimitLane.Lookup;

    public static string NormalizeProviderId(string providerId) => ProviderIds.Canonical(providerId);

    public static ProviderError? Validate(ProviderExecutionContext context, bool personal)
    {
        if (context.ProviderId != ProviderId || !context.Policy.AllowsProvider(ProviderId))
            return new(ProviderErrorKind.Forbidden);
        if (context.CancellationToken.IsCancellationRequested) return new(ProviderErrorKind.Canceled);
        if (context.IsExpired(DateTimeOffset.UtcNow)) return new(ProviderErrorKind.CapabilityUnavailable);
        if (!personal) return null;
        if (context.Actor.Kind == ProviderActorKind.PublicRead) return new(ProviderErrorKind.Forbidden);
        if (context.Account is not { SecretReferenceId: not null } account)
            return new(ProviderErrorKind.AccountNeedsConfiguration);
        return account.ProviderId != ProviderId ||
            account.Scope == ProviderAccountScope.Personal && account.OwnerUserId != context.Actor.EffectiveUserId ||
            account.Scope == ProviderAccountScope.Shared && !context.Policy.AllowSharedAccount
            ? new(ProviderErrorKind.Forbidden) : null;
    }

    public Task<ProviderOutcome<T>> ExecuteAsync<T>(ProviderExecutionContext context, bool personal,
        Func<AppleMusicCredential?, CancellationToken, Task<ProviderOutcome<T>>> operation) =>
        ExecuteAsync(context, personal, (credential, _, cancellationToken) => operation(credential, cancellationToken));

    public async Task<ProviderOutcome<T>> ExecuteAsync<T>(ProviderExecutionContext context, bool personal,
        Func<AppleMusicCredential?, string, CancellationToken, Task<ProviderOutcome<T>>> operation)
    {
        var error = Validate(context, personal);
        if (error != null) return ProviderOutcome<T>.Failure(error);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            deadline.CancelAfter(context.Deadline - DateTimeOffset.UtcNow);
            if (!personal) return await operation(null, await CatalogStorefrontAsync(context, deadline.Token), deadline.Token);
            return await secrets.UseAsync(context.Account!, async bytes =>
            {
                var credential = AppleMusicCredential.Read(bytes);
                return credential == null
                    ? ProviderOutcome<T>.Failure(new(ProviderErrorKind.AccountNeedsConfiguration))
                    : await operation(credential, credential.Storefront, deadline.Token);
            }, deadline.Token);
        }
        // Only the caller's cancellation is a cancellation; Apple not answering within the deadline or the HTTP
        // client's own timeout is Apple failing, which counts against it and lets the next source be tried.
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        { return ProviderOutcome<T>.Failure(new(ProviderErrorKind.Canceled)); }
        catch (OperationCanceledException) { return ProviderOutcome<T>.Failure(new(ProviderErrorKind.TransientFailure)); }
        catch (KeyNotFoundException) { return ProviderOutcome<T>.Failure(new(ProviderErrorKind.AccountNeedsConfiguration)); }
        catch (UnauthorizedAccessException) { return ProviderOutcome<T>.Failure(new(ProviderErrorKind.Forbidden)); }
        catch (AppleWebTokenUnavailableException) { return ProviderOutcome<T>.Failure(ProviderError.AppleWebTokenUnavailable()); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        { return ProviderOutcome<T>.Failure(ProviderError.CompatibilityContractChanged()); }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        { return ProviderOutcome<T>.Failure(new(ProviderErrorKind.TransientFailure)); }
    }

    public async Task<AppleMusicHttpResult> SendAsync(AppleMusicCredential? credential, string relative,
        CancellationToken cancellationToken)
    {
        var uri = new Uri(ApiOrigin, relative);
        if (!IsApiOrigin(uri) || !uri.AbsolutePath.StartsWith("/v1/", StringComparison.Ordinal))
            return new(null, null, new(ProviderErrorKind.Forbidden));
        // Every request of the same kind during Apple's wait (searches, matching, health checks) would only extend it.
        var lane = LaneOf(uri);
        if (RateLimitRemaining(lane) is { } remaining)
            return new(null, null, new(ProviderErrorKind.RateLimited, remaining));
        var bearer = await tokens.GetLeaseAsync(cancellationToken);
        var index = lane == RateLimitLane.Search ? SearchBearer(bearer) : 0;
        var first = index;
        var refreshed = false;
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer.At(index) ?? bearer.Token);
            request.Headers.TryAddWithoutValidation("Origin", "https://music.apple.com");
            if (credential != null)
                request.Headers.TryAddWithoutValidation("Cookie", $"media-user-token={credential.MusicUserToken}");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.RequestMessage?.RequestUri is { } finalUri && finalUri != uri)
                return new(null, null, new(ProviderErrorKind.Forbidden));
            if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshed && index == first)
            {
                refreshed = true;
                bearer = await tokens.RefreshAsync(bearer, cancellationToken);
                index = first = lane == RateLimitLane.Search ? SearchBearer(bearer) : 0;
                continue;
            }
            // Apple's catalog search can refuse one of the web player's published bearers for hours ("Too Many
            // Requests" however rarely it is asked) while it accepts another; the next one is tried before pausing.
            if (lane == RateLimitLane.Search && response.StatusCode is HttpStatusCode.TooManyRequests or
                HttpStatusCode.Unauthorized && NextBearer(bearer, index, first) is { } next)
            {
                index = next;
                continue;
            }
            var etag = response.Headers.ETag?.Tag;
            if (!response.IsSuccessStatusCode)
            {
                var error = Error(response, credential != null, clock.GetUtcNow());
                if (error.Kind == ProviderErrorKind.RateLimited)
                    error = new(ProviderErrorKind.RateLimited, HoldOff(lane, error.RetryAfter!.Value, HasRetryAfter(response)));
                return new(null, etag, error);
            }
            lock (rateLimitLock)
            {
                if (rateLimits.TryGetValue(lane, out var hold)) hold.InARow = 0;
                if (lane == RateLimitLane.Search) searchBearer = (bearer.Generation, index);
            }
            await response.Content.LoadIntoBufferAsync(MaximumResponseBytes, cancellationToken);
            return new(await response.Content.ReadAsByteArrayAsync(cancellationToken), etag, null);
        }
    }

    // The bearer search last succeeded with, for the web token observation it came from.
    private (long Generation, int Index) searchBearer;

    private int SearchBearer(AppleWebTokenLease bearer)
    {
        lock (rateLimitLock)
            return searchBearer.Generation == bearer.Generation && bearer.At(searchBearer.Index) != null ? searchBearer.Index : 0;
    }

    private static int? NextBearer(AppleWebTokenLease bearer, int index, int first)
    {
        var count = bearer.Alternates.Count + 1;
        var next = (index + 1) % count;
        return next == first ? null : next;
    }

    public Task<HttpResponseMessage> SendSidecarAsync(ProviderExecutionContext context, HttpClient transport,
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var error = Validate(context, personal: true);
        if (error != null) throw new UnauthorizedAccessException(error.SafeMessage);
        return secrets.UseAsync(context.Account!, async bytes =>
        {
            var credential = AppleMusicCredential.Read(bytes) ?? throw new KeyNotFoundException("The Apple account needs configuration.");
            var scope = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"{context.Account!.AccountId:N}:{context.Account.Revision}"))).ToLowerInvariant();
            request.Headers.Remove("Music-User-Token");
            request.Headers.Remove("X-Allstarr-Account-Context");
            request.Headers.Remove("X-Apple-Storefront");
            request.Headers.TryAddWithoutValidation("Music-User-Token", credential.MusicUserToken);
            request.Headers.TryAddWithoutValidation("X-Allstarr-Account-Context", scope);
            request.Headers.TryAddWithoutValidation("X-Apple-Storefront", credential.Storefront);
            try { return await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken); }
            finally
            {
                request.Headers.Remove("Music-User-Token");
                request.Headers.Remove("X-Allstarr-Account-Context");
                request.Headers.Remove("X-Apple-Storefront");
            }
        }, cancellationToken);
    }

    public Task<ProviderOutcome<string>> ResolveCatalogTrackAsync(ProviderExecutionContext context, string trackId) =>
        ExecuteAsync(context, true, async (credential, ct) =>
        {
            if (trackId.All(char.IsAsciiDigit) && trackId.Length > 0) return ProviderOutcome<string>.Success(trackId);
            if (!AppleMusicKitMetadataCapabilityAdapter.IsLibrary(trackId))
                return ProviderOutcome<string>.Failure(new(ProviderErrorKind.NotSupported));
            var response = await SendAsync(credential, $"v1/me/library/songs/{Uri.EscapeDataString(trackId)}", ct);
            if (!response.Outcome.IsSuccess) return ProviderOutcome<string>.Failure(response.Outcome.Error!);
            using var document = JsonDocument.Parse(response.Body!);
            if (document.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() == 1 &&
                data[0].TryGetProperty("attributes", out var attributes) && attributes.TryGetProperty("playParams", out var parameters) &&
                parameters.TryGetProperty("catalogId", out var value) && value.ValueKind == JsonValueKind.String &&
                value.GetString() is { Length: > 0 } catalogId && catalogId.All(char.IsAsciiDigit))
                return ProviderOutcome<string>.Success(catalogId);
            return ProviderOutcome<string>.Failure(new(ProviderErrorKind.NotSupported));
        });

    private async Task<string> CatalogStorefrontAsync(ProviderExecutionContext context, CancellationToken cancellationToken)
    {
        if (settings == null || context.Account is not { ProviderId: ProviderId } account)
            return AppleMusicCredential.DefaultStorefront;
        return AppleMusicCredential.NormalizeStorefront(
            await settings.GetTextAsync(account, "storefront", cancellationToken)) ?? AppleMusicCredential.DefaultStorefront;
    }

    private static bool IsApiOrigin(Uri uri) => uri.Scheme == "https" && uri.Host == ApiOrigin.Host &&
        uri.Port == 443 && string.IsNullOrEmpty(uri.UserInfo);

    private TimeSpan? RateLimitRemaining(RateLimitLane lane)
    {
        lock (rateLimitLock)
        {
            if (!rateLimits.TryGetValue(lane, out var hold)) return null;
            var remaining = hold.Until - clock.GetUtcNow();
            return remaining > TimeSpan.Zero ? remaining : null;
        }
    }

    private TimeSpan HoldOff(RateLimitLane lane, TimeSpan wait, bool told)
    {
        lock (rateLimitLock)
        {
            var now = clock.GetUtcNow();
            if (!rateLimits.TryGetValue(lane, out var hold)) rateLimits[lane] = hold = new();
            // Requests already on their way when the pause began come back refused too; they don't count again.
            if (hold.Until > now) return hold.Until - now;
            hold.InARow = told ? 0 : hold.InARow + 1;
            if (!told && hold.InARow > 1)
            {
                var doubled = TimeSpan.FromTicks(wait.Ticks << Math.Min(hold.InARow - 1, 10));
                wait = doubled > RepeatedRateLimitMaximum ? RepeatedRateLimitMaximum : doubled;
            }
            hold.Until = now + wait;
            return wait;
        }
    }

    private static bool HasRetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta is { } delta && delta > TimeSpan.Zero ||
        response.Headers.RetryAfter?.Date is not null;

    private static ProviderError Error(HttpResponseMessage response, bool personal, DateTimeOffset now) => response.StatusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when personal => new(ProviderErrorKind.AccountNeedsReauthentication),
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ProviderError.AppleWebTokenUnavailable(),
        HttpStatusCode.NotFound => new(ProviderErrorKind.NotFound),
        HttpStatusCode.TooManyRequests => new(ProviderErrorKind.RateLimited, RetryAfter(response, now)),
        >= HttpStatusCode.InternalServerError => new(ProviderErrorKind.TransientFailure),
        _ => new(ProviderErrorKind.PermanentFailure)
    };

    private static TimeSpan RetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        var wait = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - now;
        return wait is not { } value || value <= TimeSpan.Zero ? RateLimitFallback
            : value > RateLimitMaximum ? RateLimitMaximum : value;
    }
}

public sealed record AppleMusicHttpResult(byte[]? Body, string? ETag, ProviderError? Error)
{
    public ProviderOutcome<byte[]> Outcome => Error == null
        ? ProviderOutcome<byte[]>.Success(Body!) : ProviderOutcome<byte[]>.Failure(Error);
}
