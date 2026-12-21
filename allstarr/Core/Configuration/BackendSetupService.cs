using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Identity;
using allstarr.Core.Operations;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using allstarr.Services.Admin;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Configuration;

public sealed class BackendSetupRequest
{
    public string Backend { get; set; } = "Jellyfin";
    public string Url { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public bool UseForLibraryScans { get; set; }
}

/// <summary>
/// The connection setup saved and the administrator it verified, without any token: what the dashboard needs to sign that
/// same administrator in.
/// </summary>
public sealed record BackendSetupResult(BackendType Backend, string Endpoint, string UserId, string Name);

public sealed class BackendSetupException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed partial class BackendSetupService(IDbContextFactory<AllstarrDbContext> factory, IConfiguration configuration,
    DurableStorageState storage, DurableRuntimeSettingsService settings, EncryptedSecretStore secrets,
    IBackendConnectionVerifier verifier, IPlatformClock clock)
{
    public bool IsConfigured => configuration["Setup:BackendConfigured"] == "true";

    public async Task<BackendSetupResult> SaveAsync(BackendSetupRequest request, CancellationToken token)
    {
        if (storage.GetSnapshot().Readiness != DurableStorageReadiness.Ready)
            throw new BackendSetupException("storage_unavailable", "The data folder is not ready. Check its mount and restart Allstarr.");
        if (IsConfigured) throw new BackendSetupException("backend_already_configured", "A media server is already configured. Sign in to manage it.");
        if (!Enum.TryParse<BackendType>(request.Backend, true, out var backend) || !Enum.IsDefined(backend) ||
            request.Url.Length > 2048 || !OutboundRequestGuard.TryCreateConfiguredServiceUri(request.Url, out var uri, out _))
            throw new BackendSetupException("invalid_backend", "Choose Jellyfin or Subsonic and enter its HTTP or HTTPS base address.");
        if (string.IsNullOrWhiteSpace(request.Username) || request.Username.Length > 200 ||
            string.IsNullOrWhiteSpace(request.Password) || request.Password.Length > 2000)
            throw new BackendSetupException("credentials_required", "Enter a media-server administrator username and password.");
        var endpoint = uri!.AbsoluteUri.TrimEnd('/');
        var verified = await verifier.VerifyAsync(backend, endpoint, request.Username.Trim(), request.Password, token);
        if (verified?.IsAdministrator != true)
            throw new BackendSetupException("administrator_required", "The media server did not verify an active administrator. Check the address and credentials.");
        var kept = false;
        try
        {
            kept = await SaveVerifiedAsync(request, backend, endpoint, verified, token);
        }
        finally
        {
            // The check signed in to the media server; unless that session became the saved scan access, it is closed.
            if (!kept) await verifier.EndSessionAsync(backend, endpoint, verified, CancellationToken.None);
        }
        return new BackendSetupResult(backend, endpoint, verified.UserId, verified.Name);
    }

    // Saves the verified connection; true when the verification's own session was kept for library scans.
    private async Task<bool> SaveVerifiedAsync(BackendSetupRequest request, BackendType backend, string endpoint,
        AdminOidcBackendUser verified, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (await db.RuntimeSettings.AnyAsync(item => item.OwnerUserId == null && item.Key == "Backend:Type", token))
            throw new BackendSetupException("backend_already_configured", "Another setup request saved a media server. Reload to sign in.");
        var writes = new List<RuntimeSettingWrite>
        {
            new("Backend:Type", backend.ToString()), new("Backend:Url", endpoint), new("Identity:BackendInstanceId", "primary")
        };
        var keepsSession = request.UseForLibraryScans && backend == BackendType.Jellyfin && !string.IsNullOrWhiteSpace(verified.AccessToken);
        if (keepsSession)
        {
            var bytes = Encoding.UTF8.GetBytes(verified.AccessToken);
            try
            {
                var credential = await secrets.StoreWithinTransactionAsync(db, null,
                    StartupConfiguration.ServicePurpose(backend.ToString(), endpoint), bytes, cancellationToken: token);
                writes.Add(new("Backend:ServiceCredentialReference", credential.Id.ToString("D")));
                writes.Add(new("Backend:ServiceUserId", verified.UserId));
                writes.Add(new("Backend:ServiceCredentialKind", "user-token"));
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        if (request.UseForLibraryScans && backend == BackendType.Subsonic)
            await StoreSubsonicLibraryGrantAsync(db, verified, request.Password, token);
        await settings.StageBatchAsync(db, writes, "guided-setup", cancellationToken: token);
        db.AuditEvents.Add(new AuditEventRecord
        {
            Id = Guid.CreateVersion7(),
            Category = "onboarding",
            Action = "backend.configure",
            Outcome = "succeeded",
            CorrelationId = "initial-setup",
            DetailsJson = "{}",
            CreatedAt = clock.UtcNow
        });
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        configuration["Setup:BackendConfigured"] = "true";
        configuration["Setup:BackendRestartRequired"] = "true";
        return keepsSession;
    }

    // A Subsonic server answers only to a listener's own password, so the library index needs the administrator's
    // permission to keep theirs. Given on the Connect form, it is the same encrypted grant "Let Allstarr manage my
    // playlists" stores later, kept for the Allstarr user that signing in with this account resolves to.
    private async Task StoreSubsonicLibraryGrantAsync(AllstarrDbContext db, AdminOidcBackendUser verified, string password,
        CancellationToken token)
    {
        const string backendType = "subsonic", instance = "primary";
        var user = await db.Users.SingleOrDefaultAsync(item => item.BackendType == backendType &&
            item.BackendInstanceId == instance && item.BackendPrincipalId == verified.UserId, token);
        if (user is { Enabled: false }) return;
        if (user == null)
        {
            var now = clock.UtcNow;
            user = new UserRecord
            {
                Id = Guid.CreateVersion7(),
                BackendType = backendType,
                BackendInstanceId = instance,
                BackendPrincipalId = verified.UserId,
                DisplayName = string.IsNullOrWhiteSpace(verified.Name) ? verified.UserId : verified.Name.Trim(),
                IsAdmin = true,
                CreatedAt = now,
                UpdatedAt = now,
                LastSeenAt = now
            };
            db.Users.Add(user);
            await db.SaveChangesAsync(token);
        }
        var bytes = EncryptedSecretStore.SubsonicPlaylistGrantPayload(verified.UserId, password);
        try { await secrets.StoreWithinTransactionAsync(db, user.Id, BackendCredentialScope.SubsonicPurpose, bytes, cancellationToken: token); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
