using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Services.Admin;

public sealed class AdminAuthSession
{
    public required string SessionId { get; init; }
    public required string UserId { get; init; }
    public required string UserName { get; init; }
    public required bool IsAdministrator { get; init; }
    public string BackendType { get; init; } = "Jellyfin";
    public string BackendInstanceId { get; init; } = string.Empty;
    public Guid? AllstarrUserId { get; init; }
    public Guid? OidcSecretReferenceId { get; init; }
    public string? OidcBackendEndpoint { get; init; }
    public string? OidcBackendInstanceId { get; init; }
    public required string JellyfinAccessToken { get; init; }
    public Dictionary<string, string>? SubsonicReadAuthentication { get; init; }
    public string? JellyfinServerId { get; init; }
    public bool IsPersistent { get; init; }
    public required DateTime ExpiresAtUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
}

public interface IAdminAuthSessionStore
{
    Task<AdminAuthSessionRecord?> FindAsync(string id, CancellationToken cancellationToken);
    Task AddAsync(AdminAuthSessionRecord record, CancellationToken cancellationToken);
    Task TouchAsync(string id, DateTimeOffset lastSeenAt, CancellationToken cancellationToken);
    Task RemoveAsync(string id, CancellationToken cancellationToken);
    Task RemoveExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken);
    Task<IReadOnlyList<AdminAuthSessionRecord>> ListAsync(CancellationToken cancellationToken);
}

public sealed class EfAdminAuthSessionStore(IDbContextFactory<AllstarrDbContext> factory)
    : IAdminAuthSessionStore
{
    public async Task<AdminAuthSessionRecord?> FindAsync(string id, CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        return await context.AdminAuthSessions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
    }

    public async Task AddAsync(AdminAuthSessionRecord record, CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        context.AdminAuthSessions.Add(record);
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task TouchAsync(string id, DateTimeOffset lastSeenAt, CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        await context.AdminAuthSessions.Where(item => item.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.LastSeenAt, lastSeenAt), cancellationToken);
    }

    public async Task RemoveAsync(string id, CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        await context.AdminAuthSessions.Where(item => item.Id == id).ExecuteDeleteAsync(cancellationToken);
    }

    public async Task RemoveExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        await context.AdminAuthSessions.Where(item => item.ExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AdminAuthSessionRecord>> ListAsync(CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        return await context.AdminAuthSessions.AsNoTracking().ToListAsync(cancellationToken);
    }
}

internal static class AdminAuthSessionHttpContextExtensions
{
    /// <summary>The dashboard session this request signed in with, if any.</summary>
    public static AdminAuthSession? AdminSession(this HttpContext context) =>
        context.Items[AdminAuthSessionService.HttpContextSessionItemKey] as AdminAuthSession;
}

/// <summary>
/// Stores only opaque session IDs in cookies and encrypted session payloads in SQLite.
/// </summary>
public sealed class AdminAuthSessionService(
    IAdminAuthSessionStore store,
    IDataProtectionProvider dataProtectionProvider,
    ILogger<AdminAuthSessionService> logger,
    IDbContextFactory<AllstarrDbContext>? contextFactory = null,
    AdminOidcOptions? oidcOptions = null,
    AdminOidcBackendAuthentication? oidcBackend = null,
    allstarr.Core.Identity.IdentityOptions? identityOptions = null,
    allstarr.Core.Protocols.IBackendLibraryAccessResolver? libraryAccess = null,
    IAdminBackendSessionValidator? backendSessionValidator = null,
    AdminPasswordSignInPolicy? passwordSignIn = null)
{
    public const string SessionCookieName = "allstarr_admin_session_v3";
    public const string LegacySessionCookieName = "allstarr_admin_session";
    public const string HttpContextSessionItemKey = "__allstarr_admin_auth_session";

    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromHours(12);
    public static readonly TimeSpan PersistentSessionLifetime = TimeSpan.FromDays(30);

    private readonly IDataProtector _protector =
        dataProtectionProvider.CreateProtector("allstarr.admin.auth.sessions.v2");
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IAdminBackendSessionValidator? _backendSessionValidator =
        backendSessionValidator ?? oidcBackend;

    public async Task<AdminAuthSession> CreateSessionAsync(
        string userId,
        string userName,
        bool isAdministrator,
        string jellyfinAccessToken,
        string? jellyfinServerId,
        bool isPersistent = false,
        string backendType = "Jellyfin",
        Guid? allstarrUserId = null,
        CancellationToken cancellationToken = default,
        Guid? oidcSecretReferenceId = null,
        string? oidcBackendEndpoint = null,
        string? oidcBackendInstanceId = null,
        Dictionary<string, string>? subsonicReadAuthentication = null)
    {
        var now = DateTime.UtcNow;
        var session = new AdminAuthSession
        {
            SessionId = GenerateSessionId(),
            UserId = userId,
            UserName = userName,
            IsAdministrator = isAdministrator,
            BackendType = backendType,
            BackendInstanceId = identityOptions?.BackendInstanceId ?? string.Empty,
            AllstarrUserId = allstarrUserId,
            OidcSecretReferenceId = oidcSecretReferenceId,
            OidcBackendEndpoint = oidcBackendEndpoint,
            OidcBackendInstanceId = oidcBackendInstanceId,
            JellyfinAccessToken = jellyfinAccessToken,
            SubsonicReadAuthentication = subsonicReadAuthentication,
            JellyfinServerId = jellyfinServerId,
            IsPersistent = isPersistent,
            ExpiresAtUtc = now.Add(isPersistent ? PersistentSessionLifetime : DefaultSessionLifetime),
            LastSeenUtc = now
        };

        await store.RemoveExpiredAsync(now, cancellationToken);
        await store.AddAsync(new AdminAuthSessionRecord
        {
            Id = session.SessionId,
            ProtectedPayload = _protector.Protect(JsonSerializer.Serialize(session, _jsonOptions)),
            ExpiresAt = session.ExpiresAtUtc,
            LastSeenAt = now
        }, cancellationToken);
        if (libraryAccess != null && identityOptions != null &&
            Enum.TryParse<allstarr.Core.Protocols.ProtocolKind>(backendType, true, out var protocol))
            await libraryAccess.InvalidateAsync(protocol, identityOptions.BackendInstanceId, userId);
        return session;
    }

    public async Task<AdminAuthSession?> GetValidSessionAsync(
        string? sessionId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;

        var record = await store.FindAsync(sessionId, cancellationToken);
        if (record is null) return null;
        var protectedPayload = record.ProtectedPayload;
        var expiresAt = record.ExpiresAt;
        if (expiresAt <= DateTimeOffset.UtcNow)
        {
            await store.RemoveAsync(sessionId, cancellationToken);
            return null;
        }

        try
        {
            var session = JsonSerializer.Deserialize<AdminAuthSession>(
                _protector.Unprotect(protectedPayload),
                _jsonOptions);
            if (session is null ||
                !CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(session.SessionId),
                    Convert.FromHexString(sessionId)) ||
                session.ExpiresAtUtc <= DateTime.UtcNow ||
                IsRetiredPasswordSession(session))
            {
                await store.RemoveAsync(sessionId, cancellationToken);
                return null;
            }

            var backendConfiguration = SnapshotBackendConfiguration();
            if (!await IsLocallyValidAsync(session, cancellationToken))
            {
                await store.RemoveAsync(sessionId, cancellationToken);
                return null;
            }

            if (_backendSessionValidator == null)
                throw new AdminBackendSessionUnavailableException();

            var validation = await _backendSessionValidator.ValidateSessionAsync(session, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsBackendConfigurationCurrent(backendConfiguration))
                throw new AdminBackendSessionUnavailableException();
            var backendUser = validation.User;
            if (validation.Status == AdminBackendSessionValidationStatus.Unavailable ||
                validation.Status == AdminBackendSessionValidationStatus.Valid && backendUser == null)
                throw new AdminBackendSessionUnavailableException();
            if (validation.Status != AdminBackendSessionValidationStatus.Valid ||
                !IsMatchingBackendIdentity(session, backendUser!))
            {
                await RemoveIfMatchingRecordAsync(sessionId, protectedPayload, expiresAt, cancellationToken);
                return null;
            }

            if (!await IsLocallyValidAsync(session, cancellationToken))
            {
                if (!IsBackendConfigurationCurrent(backendConfiguration))
                    throw new AdminBackendSessionUnavailableException();
                await RemoveIfMatchingRecordAsync(sessionId, protectedPayload, expiresAt, cancellationToken);
                return null;
            }
            if (!IsBackendConfigurationCurrent(backendConfiguration))
                throw new AdminBackendSessionUnavailableException();

            // Backend validation is intentionally followed by a fresh record and
            // local-identity read. A concurrent logout, revocation, or role change
            // must not be revived by a late upstream response.
            var currentRecord = await store.FindAsync(sessionId, cancellationToken);
            if (!IsMatchingRecord(currentRecord, protectedPayload, expiresAt))
                return null;
            if (currentRecord!.ExpiresAt <= DateTimeOffset.UtcNow || session.ExpiresAtUtc <= DateTime.UtcNow)
            {
                await store.RemoveAsync(sessionId, cancellationToken);
                return null;
            }

            var now = DateTime.UtcNow;
            session.LastSeenUtc = now;
            if (currentRecord.LastSeenAt <= DateTimeOffset.UtcNow.AddMinutes(-5))
            {
                await store.TouchAsync(sessionId, now, cancellationToken);
            }
            if (!IsBackendConfigurationCurrent(backendConfiguration))
                throw new AdminBackendSessionUnavailableException();

            var finalRecord = await store.FindAsync(sessionId, cancellationToken);
            if (!IsBackendConfigurationCurrent(backendConfiguration))
                throw new AdminBackendSessionUnavailableException();
            if (!IsMatchingRecord(finalRecord, protectedPayload, expiresAt))
                return null;
            if (finalRecord!.ExpiresAt <= DateTimeOffset.UtcNow || session.ExpiresAtUtc <= DateTime.UtcNow)
            {
                await store.RemoveAsync(sessionId, cancellationToken);
                return null;
            }
            return session;
        }
        catch (Exception exception) when (
            exception is CryptographicException or JsonException or FormatException)
        {
            await store.RemoveAsync(sessionId, cancellationToken);
            logger.LogWarning(
                "Rejected corrupt administrator session payload ({ExceptionType})",
                exception.GetType().Name);
            return null;
        }
    }

    // A session that began with a password ends once only single sign-on is allowed, even one the switch-off missed.
    private bool IsRetiredPasswordSession(AdminAuthSession session) =>
        session.OidcSecretReferenceId == null && passwordSignIn?.Allowed == false;

    /// <summary>Ends every session that began with a media-server password; single sign-on sessions stay.</summary>
    public async Task<int> RevokePasswordSessionsAsync(CancellationToken cancellationToken = default)
    {
        var removed = 0;
        foreach (var record in await store.ListAsync(cancellationToken))
        {
            bool password;
            try
            {
                password = JsonSerializer.Deserialize<AdminAuthSession>(
                    _protector.Unprotect(record.ProtectedPayload), _jsonOptions)?.OidcSecretReferenceId == null;
            }
            catch (Exception exception) when (exception is CryptographicException or JsonException)
            {
                password = true;
            }
            if (!password) continue;
            await store.RemoveAsync(record.Id, cancellationToken);
            removed++;
        }
        if (removed > 0) logger.LogInformation("Ended {Count} dashboard sessions that began with a password", removed);
        return removed;
    }

    private async Task<bool> IsLocallyValidAsync(
        AdminAuthSession session,
        CancellationToken cancellationToken)
    {
        if (contextFactory == null || identityOptions == null || session.AllstarrUserId is not { } userId)
            return false;

        await using (var db = await contextFactory.CreateDbContextAsync(cancellationToken))
        {
            var backendType = session.BackendType.Trim().ToLowerInvariant();
            var current = await db.Users.AsNoTracking().SingleOrDefaultAsync(item =>
                item.Id == userId && item.Enabled && item.BackendType == backendType &&
                item.BackendInstanceId == session.BackendInstanceId &&
                item.BackendPrincipalId == session.UserId, cancellationToken);
            if (session.BackendInstanceId != identityOptions.BackendInstanceId ||
                current == null || current.IsAdmin != session.IsAdministrator)
                return false;
        }

        if (session.OidcSecretReferenceId is not { } secretId)
            return true;
        if (oidcOptions?.Enabled != true || oidcBackend == null ||
            !session.BackendType.Equals(oidcBackend.Backend, StringComparison.OrdinalIgnoreCase) ||
            session.OidcBackendEndpoint != oidcBackend.Endpoint ||
            session.OidcBackendInstanceId != identityOptions.BackendInstanceId)
            return false;

        await using var linkDb = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await (from link in linkDb.AdminOidcLinks
                      join user in linkDb.Users on link.UserId equals user.Id
                      join secret in linkDb.SecretReferences on link.SecretReferenceId equals secret.Id
                      where secret.Id == secretId && secret.RevokedAt == null &&
                            secret.UserId == user.Id &&
                            secret.Purpose == AdminOidcLinkRecord.SecretPurpose &&
                            user.Id == session.AllstarrUserId && user.Enabled &&
                            user.BackendType == oidcBackend.Backend &&
                            user.BackendInstanceId == session.OidcBackendInstanceId &&
                            user.BackendPrincipalId == session.UserId &&
                            user.IsAdmin == session.IsAdministrator
                      select link).AnyAsync(cancellationToken);
    }

    private BackendConfigurationSnapshot? SnapshotBackendConfiguration()
    {
        if (oidcBackend == null) return null;
        var current = oidcBackend.SnapshotConfiguration();
        return new(current.Backend, current.Endpoint);
    }

    private bool IsBackendConfigurationCurrent(BackendConfigurationSnapshot? snapshot) =>
        snapshot == null || SnapshotBackendConfiguration() == snapshot;

    private static bool IsMatchingRecord(
        AdminAuthSessionRecord? record,
        string protectedPayload,
        DateTimeOffset expiresAt) =>
        record != null &&
        string.Equals(record.ProtectedPayload, protectedPayload, StringComparison.Ordinal) &&
        record.ExpiresAt == expiresAt;

    private async Task RemoveIfMatchingRecordAsync(
        string sessionId,
        string protectedPayload,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        var record = await store.FindAsync(sessionId, cancellationToken);
        if (IsMatchingRecord(record, protectedPayload, expiresAt))
            await store.RemoveAsync(sessionId, cancellationToken);
    }

    private static bool IsMatchingBackendIdentity(
        AdminAuthSession session,
        AdminOidcBackendUser identity) =>
        (session.BackendType.Equals("subsonic", StringComparison.OrdinalIgnoreCase)
            ? identity.UserId.Equals(session.UserId, StringComparison.OrdinalIgnoreCase)
            : identity.UserId.Equals(session.UserId, StringComparison.Ordinal)) &&
        identity.IsAdministrator == session.IsAdministrator;

    private sealed record BackendConfigurationSnapshot(string Backend, string Endpoint);

    public async Task<AdminAuthSession?> GetValidSessionAsync(
        HttpRequest request,
        CancellationToken cancellationToken = default)
    {
        foreach (var sessionId in ReadSessionIds(request))
        {
            if (await GetValidSessionAsync(sessionId, cancellationToken) is { } session) return session;
        }
        return null;
    }

    public IReadOnlyList<string> ReadSessionIds(HttpRequest request)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var header in request.Headers.Cookie)
        {
            if (string.IsNullOrWhiteSpace(header)) continue;
            foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = part.Split('=', 2);
                if (pair.Length != 2 ||
                    (!pair[0].Trim().Equals(SessionCookieName, StringComparison.Ordinal) &&
                     !pair[0].Trim().Equals(LegacySessionCookieName, StringComparison.Ordinal)))
                {
                    continue;
                }

                var value = pair[1].Trim();
                if (!string.IsNullOrWhiteSpace(value)) values.Add(value);
            }
        }
        return values.ToArray();
    }

    public Task RemoveSessionAsync(string? sessionId, CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(sessionId)
            ? Task.CompletedTask
            : store.RemoveAsync(sessionId, cancellationToken);

    private static string GenerateSessionId()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
