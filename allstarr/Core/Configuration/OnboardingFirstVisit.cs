using System.Data;
using allstarr.Core.Intelligence;
using allstarr.Core.Music;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Configuration;

/// <summary>
/// A listener's own first steps on Home. <paramref name="Show"/> is false once every step is done or skipped, or the
/// listener hid them; the steps are still listed in the answer that finished them.
/// </summary>
public sealed record FirstVisitSnapshot(bool Show, IReadOnlyList<SetupGuideStep> Steps)
{
    public static FirstVisitSnapshot None { get; } = new(false, []);
}

public static class FirstVisitGuide
{
    public const string Apps = "apps", Account = "account", Playlist = "playlist", Artists = "artists";

    /// <summary>What a listener can do for themselves, in the order it pays off: hearing music comes first.</summary>
    public static IReadOnlyList<SetupGuideStep> Steps { get; } = Array.AsReadOnly<SetupGuideStep>(
    [
        new(Apps, "Connect a music app", "Music apps connect to Allstarr instead of your media server. This is done once you play a song in one.", null, false),
        new(Account, "Connect your own account", "Sign in to a music or listening service you use. The account is encrypted, owned by you, and kept separate from other listeners.", "#/sources/accounts", false),
        new(Playlist, "Bring a playlist", "Add one from a service, paste a link or upload a file. Songs you already have play from your library.", "#/library/playlists", false),
        new(Artists, "Pick a few artists", "Your first mixes start from the artists you pick, until you have played enough music of your own.", null, false)
    ]);
}

public sealed partial class OnboardingStateService
{
    /// <summary>The source of a row that only holds a listener's first steps: nobody used the setup guide for it.</summary>
    internal const string FirstVisitSource = "first-visit";
    private const string FirstVisitPrefix = "listener:";
    private const string FirstVisitSeen = FirstVisitPrefix + "seen";
    private const string FirstVisitClosed = FirstVisitPrefix + "closed";

    private static bool IsFirstVisitMarker(string step) => step.StartsWith(FirstVisitPrefix, StringComparison.Ordinal);
    private static string FirstVisitSkip(string stepId) => $"{FirstVisitPrefix}skip:{stepId}";

    /// <param name="ownAccounts">Whether this listener may connect an account of their own; without it there is no such step.</param>
    public async Task<FirstVisitSnapshot> GetFirstVisitAsync(Guid userId, bool ownAccounts, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var state = await db.OnboardingStates.AsNoTracking().SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
        var markers = FirstVisitMarkers(state);
        if (markers.Contains(FirstVisitClosed)) return FirstVisitSnapshot.None;
        var (steps, established) = await FirstVisitStepsAsync(db, userId, markers, ownAccounts, cancellationToken);
        // Someone who was listening long before these steps existed isn't on a first visit.
        var settled = established && !markers.Contains(FirstVisitSeen);
        var open = !settled && steps.Any(step => step.State == "pending");
        // Closed for good, so a step that comes undone later (an account signed out) doesn't bring the steps back.
        if (!open || !markers.Contains(FirstVisitSeen))
            await ChangeFirstVisitAsync(db, userId, current => current.Add(open ? FirstVisitSeen : FirstVisitClosed), cancellationToken);
        return new(open, settled ? [] : steps);
    }

    public async Task<FirstVisitSnapshot> SetFirstVisitAsync(Guid userId, string action, string? stepId, bool ownAccounts,
        CancellationToken cancellationToken = default)
    {
        if (action is not ("skip" or "reset" or "hide" or "show"))
            throw new OnboardingStateException("invalid_step_action", "Choose Skip, Reset, Hide or Show.");
        if (action is "skip" or "reset" && !FirstVisitGuide.Steps.Any(item => item.Id == stepId))
            throw new OnboardingStateException("unknown_step", "Choose one of the steps on Home.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await ChangeFirstVisitAsync(db, userId, markers =>
        {
            if (action == "hide") markers.Add(FirstVisitClosed);
            if (action == "skip") markers.Add(FirstVisitSkip(stepId!));
            if (action == "reset") markers.Remove(FirstVisitSkip(stepId!));
            if (action is "reset" or "show") markers.Remove(FirstVisitClosed);
        }, cancellationToken);
        return await GetFirstVisitAsync(userId, ownAccounts, cancellationToken);
    }

    private static HashSet<string> FirstVisitMarkers(OnboardingStateRecord? state) =>
        (state == null ? [] : ReadSteps(state).Where(IsFirstVisitMarker)).ToHashSet(StringComparer.Ordinal);

    private async Task ChangeFirstVisitAsync(AllstarrDbContext db, Guid userId, Action<HashSet<string>> change,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var state = await GetOrCreateAsync(db, userId, FirstVisitSource, clock.UtcNow, cancellationToken);
        var markers = FirstVisitMarkers(state);
        var saved = markers.ToHashSet(StringComparer.Ordinal);
        change(markers);
        if (!saved.SetEquals(markers))
        {
            SetSteps(state, ReadSteps(state).Where(item => !IsFirstVisitMarker(item)).Concat(markers));
            state.UpdatedAt = clock.UtcNow;
            state.Revision++;
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    // Each step is read from what the listener has, so it ticks itself wherever they did it: in an app, in Sources, in
    // Playlists or in Settings. Established is someone who already plays music in an app and has a history to show for it.
    private static async Task<(IReadOnlyList<SetupGuideStep> Steps, bool Established)> FirstVisitStepsAsync(AllstarrDbContext db, Guid userId,
        HashSet<string> markers, bool ownAccounts, CancellationToken cancellationToken)
    {
        var plays = db.ListeningEvents.AsNoTracking().Where(item => item.OwnerUserId == userId);
        var heard = await plays.AnyAsync(item => item.SourceKind == "protocol", cancellationToken);
        // Picked artists stop mattering once the mixes have this many played ones to start from.
        var enoughHistory = await plays.Where(item => item.State == ListeningEventState.Completed && item.Artist != null)
            .Select(item => item.Artist).Distinct().OrderBy(artist => artist).Take(MixRecipes.TopArtists).CountAsync(cancellationToken) == MixRecipes.TopArtists;
        var done = new HashSet<string>(StringComparer.Ordinal);
        if (heard) done.Add(FirstVisitGuide.Apps);
        if (enoughHistory || await db.RuntimeSettings.AnyAsync(item => item.OwnerUserId == userId &&
                item.Key == ListeningPreferenceKeys.StartingArtists && item.ValueJson != "\"\"", cancellationToken))
            done.Add(FirstVisitGuide.Artists);
        if (await db.PlaylistLinks.AnyAsync(item => item.OwnerUserId == userId, cancellationToken)) done.Add(FirstVisitGuide.Playlist);
        if (ownAccounts && (await db.ProviderAccounts.AsNoTracking().Where(item => item.OwnerUserId == userId).ToListAsync(cancellationToken))
                .Any(item => !Capabilities.ProviderAccountSettings.IsRemoved(item)))
            done.Add(FirstVisitGuide.Account);

        var steps = FirstVisitGuide.Steps.Where(step => ownAccounts || step.Id != FirstVisitGuide.Account).Select(step => step with
        {
            State = done.Contains(step.Id) ? "done" : markers.Contains(FirstVisitSkip(step.Id)) ? "skipped" : "pending"
        }).ToArray();
        return (steps, heard && enoughHistory);
    }
}
