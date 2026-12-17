using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

public sealed class LibraryIndexDiagnostics(IDbContextFactory<AllstarrDbContext> factory,
    IPlatformClock clock, ILogger<LibraryIndexDiagnostics> logger)
{
    // A Subsonic server answers only to a listener's own password, which Allstarr keeps only when that listener allows
    // it. Until then the index is not failing; it waits for that permission, and the event says so and how to give it.
    public const string CredentialUnavailableCode = "library_index_credential_unavailable";
    public const string WaitingForSubsonicAccessAction = "scan.waiting-for-access";
    public const string SubsonicAccessHref = "#/sources/accounts";
    public const string SubsonicAccessMessage =
        "Allstarr can read a Subsonic library in the background only with a listener's permission, which keeps their " +
        "password encrypted for it. Allow it in Sources, Accounts, under Playlist management, or sign in again with " +
        "\"Let Allstarr manage my playlists\" ticked.";

    internal static string Scope(Guid? owner, LibraryIndexJobPayload payload) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            owner,
            payload.BackendInstanceId,
            payload.BackendPrincipalId,
            payload.BackendLibraryId
        }))));

    internal async Task ReportAsync(Guid? owner, LibraryIndexJobPayload payload, string code, bool retryable,
        string correlationId, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var scope = Scope(owner, payload);
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"library-index:{scope}:{now.UtcDateTime:yyyy-MM-dd}"))[..16]);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (await db.AuditEvents.AnyAsync(item => item.Id == id, cancellationToken)) return;
        var waiting = code == CredentialUnavailableCode && owner.HasValue &&
                      await db.Users.AsNoTracking().AnyAsync(item => item.Id == owner.Value && item.BackendType == "subsonic", cancellationToken);
        db.AuditEvents.Add(new AuditEventRecord
        {
            Id = id,
            ActorUserId = owner,
            Category = "library-index",
            Action = waiting ? WaitingForSubsonicAccessAction : "scan.failed",
            Outcome = retryable ? "retryable" : "skipped",
            SubjectType = "library-index-scope",
            SubjectId = scope,
            CorrelationId = correlationId,
            DetailsJson = waiting
                ? JsonSerializer.Serialize(new { errorCode = code, reason = "subsonic_access_not_granted", message = SubsonicAccessMessage })
                : JsonSerializer.Serialize(new { errorCode = code }),
            CreatedAt = now
        });
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException error) when (DbErrors.IsUniqueViolation(error)) { return; }
        if (waiting)
            logger.LogInformation("Backend audio index scope {Scope} waits for Subsonic access ({ErrorCode}); the listener can allow it under Sources, Accounts",
                scope, code);
        else
            logger.LogWarning("Backend audio index scope {Scope} {Outcome} ({ErrorCode}); check media-server access and library permissions",
                scope, retryable ? "will retry" : "was skipped", code);
    }
}
