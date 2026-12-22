using System.Data;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Configuration;

public sealed record SetupGuideStep(string Id, string Title, string Explanation, string? Href, bool Required, string State = "pending");

public static class SetupGuide
{
    public static IReadOnlyList<SetupGuideStep> Steps { get; } = Array.AsReadOnly<SetupGuideStep>(
    [
        new(OnboardingStateService.BackendIdentityStep, "Your media server", "Your media-server account decides what you can see and play. Once it is connected, your apps keep working while you finish the other steps.", null, true),
        new(OnboardingStateService.LegacyEnvironmentStep, "Review previous settings", "Your settings, accounts and playlists from Allstarr 2. Your old files are not changed. Favourites and manual match fixes that version 2 kept only in its cache are not carried over.", "#/settings/setup", false),
        new("original-media", "Keep your existing songs", "Songs that version 2 kept or downloaded stay where they are. Allstarr records them in place and never moves, retags or deletes them. Follow the import in Activity; a file that changed or went missing is listed for you to check.", "#/library/kept", false),
        new("sources", "Choose your sources", "SquidWTF is no longer available, and nothing is chosen in its place. To search and play music you do not own, connect a Deezer or Qobuz account, or add the SpotiFLAC extension catalog and install a service from it. Accounts brought over from version 2 are switched on only if their sign-in still works.", "#/sources/services", false),
        new("routing-quality", "Set source order and quality", "Choose which service Allstarr tries first for song details, playback, downloads and lyrics. Set the highest quality you want and whether a lower quality is acceptable when that is all a service has. Your own songs always play from your library.", "#/settings/quality", false),
        new("playlists", "Review playlists", "Check the playlists you follow. A playlist can be copied once or kept in sync, into a new playlist or one you already have. Songs keep the order they have on the service, and a sync only removes songs that Allstarr added itself.", "#/library/playlists", false),
        new("matching", "Review matches", "Allstarr plays your own file for a playlist song whenever you have it. Look through the matches it was not sure about and correct any that are wrong.", "#/library/matches", false),
        new("lyrics-kept", "Lyrics and kept songs", "Choose where lyrics come from. Songs you heart and playlists set to keep copies can be saved for everyone on this server. Songs brought over from version 2 stay as they are: Allstarr does not change them or add lyrics files next to them.", "#/settings/sources", false),
        new("scrobbling", "Listening history and scrobbling", "Connect Last.fm, ListenBrainz or another history service if you want your plays sent there. A play that may not have arrived is shown for you to check; it is not sent a second time on its own.", "#/sources/accounts", false),
        new("listeners", "Listener choices", "People sign in with their media-server account, and its role decides what they may do. Choose whether they can connect their own service accounts and which shared settings they can change for themselves.", "#/settings/people", false),
        new("apps", "Connect your music apps", "Set the address your listeners enter in their music apps, usually this server's address with port 5274. Then add a Jellyfin or Subsonic server in each app with that address and the usual media-server sign-in. Apps made for Allstarr, such as Songbird, also need Apps built for Allstarr turned on.", "#/settings/apps", false),
        new("apple", "Optional Apple downloads", "Apple downloads are off unless you turn them on, and an Apple account works without them. To turn them on, check the add-on in Sources, run the command shown there on the server, then finish the connection checks.", "#/sources/services/apple-musickit", false),
        new("deployment", "Finish the upgrade", "Download a backup and keep your original folders. When everything works, you can remove the old Valkey and lyrics containers from your compose file. Keep the previous image and a matching backup in case you want to go back.", "#/settings/backups", false)
    ]);

    // Steps about version 2's files and containers; an installation that never ran version 2 has nothing to do there.
    public static IReadOnlySet<string> UpgradeOnlySteps { get; } =
        new HashSet<string>(["original-media", "deployment"], StringComparer.Ordinal);

    // A new installation is asked only for what it takes to hear music in an app. Quality, playlists, lyrics and the rest
    // have defaults and pages of their own. It never ran version 2, so it has no import step either: anyone who still has
    // an old .env file to bring over finds the same import on Settings, Setup guide.
    private static readonly HashSet<string> NewInstallStepIds =
        new([OnboardingStateService.BackendIdentityStep, "sources", "apps"], StringComparer.Ordinal);

    public static IReadOnlyList<SetupGuideStep> NewInstallSteps { get; } = Array.AsReadOnly(Steps
        .Where(step => NewInstallStepIds.Contains(step.Id))
        .Select(step => step.Id switch
        {
            "sources" => step with
            {
                Explanation = "Connect a streaming account or install an extension to search and play music you do not own. Your own library works without one."
            },
            "apps" => step with
            {
                Explanation = "Music apps connect to Allstarr instead of your media server. In your app, add a server with the address below and sign in with your usual media-server account."
            },
            _ => step
        }).ToArray());

    public static IReadOnlyList<SetupGuideStep> For(bool upgrade) => upgrade ? Steps : NewInstallSteps;
}

public sealed partial class OnboardingStateService
{
    public async Task<OnboardingStateSnapshot> SetStepAsync(Guid userId, string stepId, string action,
        long expectedRevision, string correlationId, CancellationToken cancellationToken = default)
    {
        var step = SetupGuide.Steps.SingleOrDefault(item => item.Id == stepId)
            ?? throw UnknownStep();
        if (action is not ("review" or "skip" or "reset"))
            throw new OnboardingStateException("invalid_step_action", "Choose Review, Skip or Reset for this step.");
        if (step.Required && action != "review")
            throw new OnboardingStateException("required_step", "The verified media-server identity cannot be skipped or reset.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        if (!await HasIdentityAsync(db, userId, cancellationToken))
            throw new OnboardingStateException("backend_identity_required", "Sign in with an active media-server administrator before saving setup.");
        var current = await db.OnboardingStates.SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
        // A step this installation does not show is refused like an unknown one; recorded progress keeps it shown.
        if (!SetupGuide.For(await IsUpgradeAsync(db, current, cancellationToken)).Any(item => item.Id == stepId))
            throw UnknownStep();
        if ((current?.Revision ?? 0) != expectedRevision)
            throw new OnboardingStateException("setup_changed", "Setup changed in another tab. Reload the guide and try again.");
        var state = current ?? await GetOrCreateAsync(db, userId, "setup-guide", clock.UtcNow, cancellationToken);
        var steps = ReadSteps(state).Where(item => item != stepId && item != "skip:" + stepId).ToList();
        if (action != "reset") steps.Add(action == "skip" ? "skip:" + stepId : stepId);
        SetSteps(state, steps);
        state.SchemaVersion = SchemaVersion;
        state.UpdatedAt = clock.UtcNow;
        state.Revision++;
        AddAudit(db, state, userId, correlationId, "onboarding.step");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await SnapshotAsync(db, state, identityPresent: true, cancellationToken);
    }

    private static OnboardingStateException UnknownStep() =>
        new("unknown_step", "Choose a step from the current setup guide.");
}
