using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Core.Extensions;
using allstarr.Core.Jobs;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Core.Providers.Monochrome;

/// <summary>What the stream adapter needs from Monochrome's playback session.</summary>
public interface IMonochromeSessionSource
{
    /// <summary>The current session, or null. A missing or nearly spent session queues the helper's check.</summary>
    ValueTask<string?> CurrentAsync(CancellationToken cancellationToken);

    /// <summary>Monochrome answered SESSION_REQUIRED to <paramref name="session"/> (null when none was sent): drop that
    /// session and queue a new check.</summary>
    Task RejectedAsync(string? session, CancellationToken cancellationToken);
}

/// <summary>
/// Monochrome's streams need a playback session that a browser earns by passing its Turnstile check. Monochrome needs
/// no account, so one session serves the whole deployment: it is stored encrypted as a shared secret, and the session
/// helper renews it through the same durable job extensions use for their sign-in checks.
/// </summary>
public sealed class MonochromePlaybackSession : IMonochromeSessionSource
{
    public const string Purpose = "provider.monochrome.playback-session";
    public const string ProviderId = "monochrome";
    // Renew well before the end, as extension sign-ins do: the renewal loop runs every 15 minutes.
    internal static readonly TimeSpan RenewalMargin = TimeSpan.FromHours(1);
    // A stream that keeps answering SESSION_REQUIRED queues at most one check in this time.
    internal static readonly TimeSpan RequestSpacing = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan QuickRejection = TimeSpan.FromMinutes(30);

    private readonly IDbContextFactory<AllstarrDbContext> _factory;
    private readonly EncryptedSecretStore _secrets;
    // Both are resolved when first used: the job queue and the provider policy read the provider registry, which holds
    // the Monochrome adapter that holds this session.
    private readonly Func<DurableJobQueue?> _jobs;
    private readonly ExtensionSessionVerificationClient? _verifier;
    private readonly Func<IEffectiveProviderPolicyResolver?> _policies;
    private readonly TimeProvider _time;
    private readonly DurableStorageState? _storage;
    private readonly IProviderCheckRequests? _checks;
    private readonly ILogger<MonochromePlaybackSession> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _spacing = new();
    private Saved? _current;
    private bool _loaded;
    private DateTimeOffset _lastRequest = DateTimeOffset.MinValue;
    private DateTimeOffset _savedAt = DateTimeOffset.MinValue;
    private int _quickRejections;

    private sealed record Saved(Guid ReferenceId, string Session, DateTimeOffset ExpiresAt, bool Rejected = false);
    private sealed record StoredSession(string Session, long Expires);

    public MonochromePlaybackSession(IDbContextFactory<AllstarrDbContext> factory, EncryptedSecretStore secrets,
        Func<DurableJobQueue?>? jobs = null, ExtensionSessionVerificationClient? verifier = null,
        Func<IEffectiveProviderPolicyResolver?>? policies = null, TimeProvider? time = null,
        ILogger<MonochromePlaybackSession>? logger = null, DurableStorageState? storage = null,
        IProviderCheckRequests? checks = null)
    {
        _checks = checks;
        _storage = storage;
        _factory = factory;
        _secrets = secrets;
        _jobs = jobs ?? (() => null);
        _verifier = verifier;
        _policies = policies ?? (() => null);
        _time = time ?? TimeProvider.System;
        _logger = logger ?? NullLogger<MonochromePlaybackSession>.Instance;
    }

    /// <summary>Whether the session helper is configured, so a check can be queued at all.</summary>
    public bool HelperEnabled => _verifier?.Enabled == true && _jobs() != null;

    public async ValueTask<string?> CurrentAsync(CancellationToken cancellationToken)
    {
        Saved? current;
        try { current = await LoadAsync(cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Without its saved session Monochrome answers SESSION_REQUIRED, which streams already report.
            _logger.LogWarning("Monochrome's playback session is unavailable ({ErrorType})", error.GetType().Name);
            return null;
        }
        var now = _time.GetUtcNow();
        if (current == null || current.Rejected || current.ExpiresAt - RenewalMargin <= now)
            await RequestRenewalAsync(cancellationToken);
        return current is { Rejected: false } && current.ExpiresAt > now ? current.Session : null;
    }

    public async Task RejectedAsync(string? session, CancellationToken cancellationToken)
    {
        // A stream that started before a renewal finished says nothing about the new session.
        if (session != null && _current is { Rejected: false } current && current.Session == session)
        {
            _current = current with { Rejected = true };
            // A session refused soon after the helper earned it will likely be refused again: wait longer each time
            // instead of opening a browser every few minutes.
            _quickRejections = _time.GetUtcNow() - _savedAt < QuickRejection ? Math.Min(_quickRejections + 1, 6) : 0;
        }
        await RequestRenewalAsync(cancellationToken);
    }

    /// <summary>The renewal loop's check: queue the helper when Monochrome is on and its session is missing or ends soon.</summary>
    public async Task RenewIfDueAsync(CancellationToken cancellationToken)
    {
        if (!HelperEnabled || _storage?.GetSnapshot().Readiness is not (null or DurableStorageReadiness.Ready) ||
            !await MonochromeEnabledAsync(cancellationToken)) return;
        var current = await LoadAsync(cancellationToken);
        if (current == null || current.ExpiresAt - RenewalMargin <= _time.GetUtcNow())
            await RequestRenewalAsync(cancellationToken, spaced: false);
        else if (current.Rejected)
            await RequestRenewalAsync(cancellationToken);
    }

    /// <summary>Queues one helper check unless one is already waiting or running.</summary>
    /// <param name="spaced">Requests from streams are spaced out; the renewal loop already runs on its own clock.</param>
    public async Task<bool> RequestRenewalAsync(CancellationToken cancellationToken, bool spaced = true)
    {
        if (!HelperEnabled) return false;
        var now = _time.GetUtcNow();
        lock (_spacing)
        {
            if (spaced && now - _lastRequest < RequestSpacing * (1 << _quickRejections)) return false;
            _lastRequest = now;
        }
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            if (await db.Jobs.AsNoTracking().AnyAsync(item => item.Type == ExtensionSessionVerificationJobHandler.Type &&
                    item.ProviderAccountId == null && item.IdempotencyKey.StartsWith(ProviderId + ":") &&
                    (item.State == DurableJobState.Pending || item.State == DurableJobState.Running ||
                        item.State == DurableJobState.RetryScheduled), cancellationToken)) return false;
            await _jobs()!.EnqueueAsync(new DurableJobEnqueueRequest<ExtensionSessionVerificationRequest>(
                ExtensionSessionVerificationJobHandler.Type, $"{ProviderId}:{Guid.NewGuid():N}",
                new(Guid.Empty, 0, (_current?.ExpiresAt ?? now).ToString("O"), ProviderId), MaxAttempts: 3,
                CorrelationId: "monochrome-session"), cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            // Playback goes on reporting the browser check; the renewal loop tries again on its next tick.
            _logger.LogWarning("Monochrome's browser check could not be queued ({ErrorType})", error.GetType().Name);
            return false;
        }
    }

    /// <summary>Runs one helper check for the durable job and saves the session Monochrome issued.</summary>
    internal async Task<DurableJobCompletion> RenewAsync(CancellationToken cancellationToken)
    {
        if (!HelperEnabled) return DurableJobCompletion.Failure("session_verification_disabled", "Automatic browser checks are turned off.");
        if (!await MonochromeEnabledAsync(cancellationToken)) return DurableJobCompletion.Cancelled();
        var current = await LoadAsync(cancellationToken);
        if (current is { Rejected: false } && current.ExpiresAt - RenewalMargin > _time.GetUtcNow())
            return DurableJobCompletion.Success();
        var (session, expiresAt) = await _verifier!.VerifyMonochromeAsync(cancellationToken);
        if (expiresAt <= _time.GetUtcNow() + TimeSpan.FromMinutes(1))
            return DurableJobCompletion.Retry("session_verification_unusable", "Monochrome issued a session that had already ended.", RetryDelay);
        await SaveAsync(session, expiresAt, cancellationToken);
        // Check the source again now, so it stops reporting the browser check.
        _checks?.Request(ProviderId);
        _logger.LogInformation("Monochrome's browser check passed; its playback session lasts until {ExpiresAt:u}", expiresAt);
        return DurableJobCompletion.Success();
    }

    internal async Task SaveAsync(string session, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new StoredSession(session, expiresAt.ToUnixTimeSeconds()));
        try
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var existing = _current?.ReferenceId ?? await FindReferenceAsync(cancellationToken);
                var info = await _secrets.StoreAsync(null, Purpose, bytes, existing, cancellationToken);
                _current = new(info.Id, session, expiresAt);
                _savedAt = _time.GetUtcNow();
                _loaded = true;
            }
            finally { _gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private async Task<Saved?> LoadAsync(CancellationToken cancellationToken)
    {
        if (_loaded) return _current;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_loaded) return _current;
            var reference = await FindReferenceAsync(cancellationToken);
            if (reference != null)
            {
                try
                {
                    using var lease = await _secrets.OpenAsync(reference.Value, new(null, Purpose, AllowShared: true), cancellationToken);
                    var stored = JsonSerializer.Deserialize<StoredSession>(lease.Value.Span);
                    if (stored is { Session.Length: > 0 })
                        _current = new(reference.Value, stored.Session, DateTimeOffset.FromUnixTimeSeconds(stored.Expires));
                }
                catch (Exception error) when (error is JsonException or CryptographicException or ArgumentOutOfRangeException or SecretKeyUnavailableException)
                {
                    // An unreadable session is no session: the next check replaces it.
                    _logger.LogWarning("Monochrome's saved playback session could not be read ({ErrorType})", error.GetType().Name);
                }
            }
            _loaded = true;
            return _current;
        }
        finally { _gate.Release(); }
    }

    private async Task<Guid?> FindReferenceAsync(CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.SecretReferences.AsNoTracking()
            .Where(item => item.UserId == null && item.Purpose == Purpose && item.RevokedAt == null)
            .OrderByDescending(item => item.UpdatedAt).Select(item => (Guid?)item.Id).FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<bool> MonochromeEnabledAsync(CancellationToken cancellationToken) =>
        _policies() is not { } policies || (await policies.ResolveAsync(cancellationToken)).IsEnabled(ProviderId);
}
