using System.Security.Cryptography;
using allstarr.Core.Identity;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using allstarr.Services.Admin;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Configuration;

public enum AutomaticLegacyImportOutcome
{
    // Nothing to import here, or someone already imported or went through setup.
    NotNeeded,
    Imported,
    // Something that may pass soon failed, such as the media server not answering yet.
    RetryLater,
    // Something only a person can settle; the dashboard import is left to them.
    LeftForDashboard
}

/// <summary>
/// Imports version 2's settings by itself on the first start of version 3, so an installation moved to version 3 by an
/// image update keeps its service accounts, playlists and scrobbling without anyone opening the dashboard. It runs only
/// while nothing was ever imported and nobody has gone through setup, and uses the same import as the dashboard:
/// accounts that still sign in are switched on, the others stay off with their reason, and the dashboard shows the
/// result. On Jellyfin it acts as the media server's administrator. When no administrator can be named (a Subsonic
/// server never names one; on Jellyfin the old key may be missing or refused, or several administrators exist) it brings
/// over what belongs to the whole household (the media-server connection, settings and shared service accounts) and
/// leaves one listener's accounts, playlists and kept files for an administrator's import in the dashboard. Values
/// that cannot be read are passed over with a log line. Accounts whose service could not be reached are checked again
/// for about a day. Set Setup:AutomaticLegacyImport to false to review the import first. It is registered after every other
/// hosted service, so its first attempt runs once they have started and before the web server opens its ports.
/// </summary>
public sealed class AutomaticLegacyImport(
    IDbContextFactory<AllstarrDbContext> factory,
    DurableStorageState storage,
    MountedLegacyEnvironment source,
    LegacyEnvMigrationService migration,
    BackendIdentityResolver identities,
    IBackendConnectionVerifier verifier,
    BackendSelectionAuthority backend,
    IConfiguration configuration,
    IHostApplicationLifetime lifetime,
    ILogger<AutomaticLegacyImport> logger) : BackgroundService
{
    public const string SettingKey = "Setup:AutomaticLegacyImport";

    // The media server may start after Allstarr, so a failed attempt is tried again for about a day.
    private static readonly TimeSpan[] Retries =
    [
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1), TimeSpan.FromHours(2), TimeSpan.FromHours(4), TimeSpan.FromHours(8), TimeSpan.FromHours(8)
    ];

    // The first attempt runs while the host starts, before the ports open, so the restart it may need never cuts off a
    // music app that was already let in. It is bounded so a slow media server or service only delays the start a little;
    // what is still unsettled then is tried again in the background.
    internal static readonly TimeSpan FirstAttemptLimit = TimeSpan.FromSeconds(60);
    private AutomaticLegacyImportOutcome _firstAttempt = AutomaticLegacyImportOutcome.RetryLater;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            deadline.CancelAfter(FirstAttemptLimit);
            try { _firstAttempt = await RunOnceAsync(deadline.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogInformation("Importing version 2's settings took longer than the start allows; it goes on in the background");
                _firstAttempt = AutomaticLegacyImportOutcome.RetryLater;
            }
            // Allstarr starts either way; the background attempts meet the same error and report it as before.
            catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is not OutOfMemoryException)
            {
                logger.LogWarning("Importing version 2's settings during the start failed ({ErrorType}); it is tried again in the background",
                    error.GetType().Name);
                _firstAttempt = AutomaticLegacyImportOutcome.RetryLater;
            }
        }
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var outcome = _firstAttempt;
            for (var attempt = 0; outcome == AutomaticLegacyImportOutcome.RetryLater; attempt++)
            {
                if (attempt >= Retries.Length)
                {
                    logger.LogWarning("Version 2's settings could not be imported by themselves. Import them in the dashboard under Setup, Review previous settings.");
                    return;
                }
                await Task.Delay(Retries[attempt], stoppingToken);
                try { outcome = await RunOnceAsync(stoppingToken); }
                // An unforeseen error must not stop Allstarr, which an error leaving a background service would do.
                catch (Exception error) when (!stoppingToken.IsCancellationRequested && error is not OutOfMemoryException)
                {
                    logger.LogWarning("Importing version 2's settings failed ({ErrorType}); it is tried again later", error.GetType().Name);
                }
            }
            // The restart after an import comes first; the accounts are looked at once Allstarr is back.
            if (configuration["Setup:RestartPending"] != "true") await RecheckAccountsAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    // An update can start before the internet is there. The import then leaves the accounts off, and without anyone in
    // the dashboard nothing would ever check them again.
    private async Task RecheckAccountsAsync(CancellationToken token)
    {
        foreach (var delay in Retries)
        {
            try
            {
                if (!await migration.HasUnreachedAccountsAsync(token)) return;
                await Task.Delay(delay, token);
                await migration.RecheckUnreachedAccountsAsync(token);
            }
            catch (Exception error) when (!token.IsCancellationRequested && error is not OutOfMemoryException)
            {
                logger.LogWarning("Checking the imported service accounts again failed ({ErrorType})", error.GetType().Name);
            }
        }
    }

    public async Task<AutomaticLegacyImportOutcome> RunOnceAsync(CancellationToken token)
    {
        if (string.Equals(configuration[SettingKey], "false", StringComparison.OrdinalIgnoreCase)) return AutomaticLegacyImportOutcome.NotNeeded;
        if (storage.GetSnapshot().Readiness != DurableStorageReadiness.Ready) return AutomaticLegacyImportOutcome.RetryLater;
        if (!source.IsAvailable) return AutomaticLegacyImportOutcome.NotNeeded;
        await using (var db = await factory.CreateDbContextAsync(token))
        {
            // A listener who followed the first steps on Home hasn't decided anything about the old settings.
            if (await db.LegacyEnvImports.AnyAsync(token) ||
                await db.OnboardingStates.AnyAsync(item => item.CompletionSource != OnboardingStateService.FirstVisitSource, token))
                return AutomaticLegacyImportOutcome.NotNeeded;
        }

        if (backend.Type != BackendType.Jellyfin) return await ImportForHouseholdAsync(token);
        if (!OutboundRequestGuard.TryCreateConfiguredServiceUri(configuration["Jellyfin:Url"], out var address, out _))
            return Leave("the media-server address is missing or not allowed");
        var endpoint = address!.AbsoluteUri.TrimEnd('/');

        byte[]? bytes = null;
        try
        {
            (bytes, var kind) = await source.ReadWithSourceAsync(token);
            var document = LegacyEnvParser.Parse(bytes, tolerant: true);
            var key = Value(document, "JELLYFIN_API_KEY");
            if (key == null) return await ImportForHouseholdAsync(bytes, kind, "version 2's settings hold no media-server key", token);

            IReadOnlyList<AdminOidcBackendUser>? administrators;
            try { administrators = await verifier.ReadAdministratorsAsync(endpoint, key, token); }
            catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or IOException or TaskCanceledException
                                              or System.Text.Json.JsonException)
            {
                logger.LogInformation("Version 2's settings are imported once the media server answers ({ErrorType})", error.GetType().Name);
                return AutomaticLegacyImportOutcome.RetryLater;
            }
            if (administrators == null)
                return await ImportForHouseholdAsync(bytes, kind, "the media server refused version 2's media-server key", token);
            // Version 2 named the account it acted for; that account takes the import when it is an administrator.
            var named = Value(document, "JELLYFIN_USER_ID");
            var administrator = administrators.FirstOrDefault(item => string.Equals(item.UserId, named, StringComparison.OrdinalIgnoreCase))
                                ?? (administrators.Count == 1 ? administrators[0] : null);
            if (administrator == null)
                return await ImportForHouseholdAsync(bytes, kind, administrators.Count == 0
                    ? "the media server has no administrator account"
                    : "the media server has several administrators and version 2 named none of them", token);

            var principal = await identities.ResolveAsync(new(backend.Type.ToString(), administrator.UserId, administrator.Name, IsAdministrator: true), token);
            if (principal == null) return AutomaticLegacyImportOutcome.RetryLater;
            var run = Guid.CreateVersion7().ToString("N");
            var actor = new LegacyEnvMigrationActor("automatic-import:" + run, principal.UserId, "automatic-import-" + run) { Automatic = true };
            return await ImportAsync(bytes, kind, actor, administrator.Name, token);
        }
        catch (Exception error) when (Settle(error, token) is { } outcome)
        {
            return outcome;
        }
        finally
        {
            if (bytes != null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    // Subsonic: nothing here needs an administrator's identity except what belongs to one listener, which the import
    // leaves waiting with its reason; the dashboard shows it and an administrator's import brings it over.
    private async Task<AutomaticLegacyImportOutcome> ImportForHouseholdAsync(CancellationToken token)
    {
        if (!OutboundRequestGuard.TryCreateConfiguredServiceUri(configuration[backend.EffectiveValue + ":Url"], out _, out _))
            return Leave("the media-server address is missing or not allowed");
        byte[]? bytes = null;
        try
        {
            (bytes, var kind) = await source.ReadWithSourceAsync(token);
            return await ImportForHouseholdAsync(bytes, kind, "a Subsonic server cannot name one", token);
        }
        catch (Exception error) when (Settle(error, token) is { } outcome)
        {
            return outcome;
        }
        finally
        {
            if (bytes != null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    // Unknown says why no administrator could be named.
    private Task<AutomaticLegacyImportOutcome> ImportForHouseholdAsync(byte[] bytes, string kind, string unknown, CancellationToken token)
    {
        var run = Guid.CreateVersion7().ToString("N");
        var actor = new LegacyEnvMigrationActor("automatic-import:" + run, null, "automatic-import-" + run)
        {
            Automatic = true,
            Household = true
        };
        return ImportAsync(bytes, kind, actor, null, token, unknown);
    }

    private async Task<AutomaticLegacyImportOutcome> ImportAsync(byte[] bytes, string kind, LegacyEnvMigrationActor actor,
        string? administrator, CancellationToken token, string? unknown = null)
    {
        var preview = await migration.PreviewAsync(bytes, actor, token, sourceKind: kind);
        if (!preview.CanApply)
            return Leave($"{preview.Conflicts.Count} of the old settings need someone to choose");
        var result = await migration.ApplyAsync(preview.PreviewToken, preview.Revision, confirmed: true, actor, token);

        logger.LogInformation(
            "Imported version 2's settings on the first start of version 3 as {Administrator}: {Settings} settings, {Accounts} service accounts " +
            "({Enabled} switched on), {Playlists} playlists linked. The dashboard shows each account's state and anything that needs you under Setup.",
            administrator ?? "the household", result.SettingsImported, result.AccountChecks.Count, result.AccountChecks.Count(item => item.Enabled),
            result.PlaylistLinksCreated);
        foreach (var waiting in result.WaitingForAdministrator)
            logger.LogInformation("Version 2's {Part} ({Count}) wait for an administrator: {Reason}. " +
                                  "Import the settings again in the dashboard under Setup, Review previous settings.", waiting.Part, waiting.Count, unknown);
        if (result.RequiresRestart)
        {
            // Readiness reports the coming restart at once. When the import ran during the start, the process stops as soon
            // as the host has started, before any request was taken; later it stops right away, as before.
            configuration["Setup:RestartPending"] = "true";
            logger.LogInformation("Allstarr restarts once now so the imported media-server connection takes effect");
            lifetime.ApplicationStarted.Register(lifetime.StopApplication);
        }
        return AutomaticLegacyImportOutcome.Imported;
    }

    private AutomaticLegacyImportOutcome? Settle(Exception error, CancellationToken token) => error switch
    {
        LegacyEnvParseException => Leave("version 2's settings file could not be read"),
        // Something changed between the preview and the import; the next attempt starts over.
        LegacyEnvMigrationException { Code: "state_changed" or "provider_account_conflict" } => AutomaticLegacyImportOutcome.RetryLater,
        LegacyEnvMigrationException migrationError => Leave(migrationError.Message),
        IOException or UnauthorizedAccessException when !token.IsCancellationRequested => Leave("version 2's settings file could not be read"),
        _ => null
    };

    private AutomaticLegacyImportOutcome Leave(string reason)
    {
        logger.LogWarning("Version 2's settings were not imported by themselves because {Reason}. Import them in the dashboard under Setup, Review previous settings.", reason);
        return AutomaticLegacyImportOutcome.LeftForDashboard;
    }

    private static string? Value(LegacyEnvDocument document, string key) => document.Entries
        .Where(item => item.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
        .OrderByDescending(item => item.LineNumber)
        .Select(item => item.Value.Trim())
        .FirstOrDefault(item => item.Length > 0);
}
