using System.Data;
using System.Text.Json;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Configuration;

public sealed record OnboardingStateSnapshot(
    bool Completed,
    bool SetupOpen,
    bool ShouldRedirectToSetup,
    string SchemaVersion,
    IReadOnlyList<string> CompletedSteps,
    string CompletionSource,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? ReopenedAt,
    long Revision,
    IReadOnlyList<string> RecoveryNotices)
{
    public IReadOnlyList<SetupGuideStep> Steps { get; init; } = [];
    public IReadOnlyList<string> SkippedSteps { get; init; } = [];
}

public sealed class OnboardingStateException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed partial class OnboardingStateService(
    IDbContextFactory<AllstarrDbContext> factory,
    IPlatformClock clock,
    IConfiguration? configuration = null,
    MountedLegacyEnvironment? legacyEnvironment = null)
{
    public const string SchemaVersion = "onboarding-v2";
    public const string BackendIdentityStep = "backend-identity";
    public const string LegacyEnvironmentStep = "legacy-environment";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<OnboardingStateSnapshot> GetAsync(
        Guid userId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var state = await db.OnboardingStates.SingleOrDefaultAsync(
            item => item.UserId == userId,
            cancellationToken);
        var identityPresent = await HasIdentityAsync(db, userId, cancellationToken);
        return await SnapshotAsync(db, state, identityPresent, cancellationToken);
    }

    public async Task<OnboardingStateSnapshot> CompleteAsync(
        Guid userId,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        if (!await HasIdentityAsync(db, userId, cancellationToken))
        {
            throw new OnboardingStateException(
                "backend_identity_required",
                "Connect and verify a Jellyfin or Subsonic identity before completing setup.");
        }

        var state = await GetOrCreateAsync(
            db, userId, "setup-guide", clock.UtcNow, cancellationToken);
        if (state.CompletedAt.HasValue && !state.ReopenedAt.HasValue)
        {
            await transaction.CommitAsync(cancellationToken);
            return await SnapshotAsync(db, state, identityPresent: true, cancellationToken);
        }
        var reviewed = ReadSteps(state).ToHashSet(StringComparer.Ordinal);
        reviewed.Add(BackendIdentityStep);
        // Only the steps this installation shows are skipped, so finishing never brings hidden steps back.
        var guide = SetupGuide.For(await IsUpgradeAsync(db, state, cancellationToken));
        foreach (var step in guide.Where(item => !item.Required))
            if (!reviewed.Contains(step.Id)) reviewed.Add("skip:" + step.Id);
        SetSteps(state, reviewed);
        state.SchemaVersion = SchemaVersion;
        state.CompletionSource = "setup-guide";
        state.CompletedAt ??= clock.UtcNow;
        state.ReopenedAt = null;
        state.UpdatedAt = clock.UtcNow;
        state.Revision++;
        AddAudit(db, state, userId, correlationId, "onboarding.complete");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return await SnapshotAsync(db, state, identityPresent: true, cancellationToken);
    }

    public async Task<OnboardingStateSnapshot> ReopenAsync(
        Guid userId,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);
        if (!await HasIdentityAsync(db, userId, cancellationToken))
            throw new OnboardingStateException("backend_identity_required", "Sign in with an active media-server administrator before reopening setup.");
        var state = await GetOrCreateAsync(
            db, userId, "administrator", clock.UtcNow, cancellationToken);
        if (!state.ReopenedAt.HasValue)
        {
            state.ReopenedAt = clock.UtcNow;
            state.UpdatedAt = clock.UtcNow;
            state.Revision++;
            AddAudit(db, state, userId, correlationId, "onboarding.reopen");
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);

        return await SnapshotAsync(
            db,
            state,
            await HasIdentityAsync(db, userId, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// Records an import in the guide. An administrator's own import also reviews the "Review previous settings" step;
    /// one that ran by itself leaves the step open until an administrator acknowledges its result.
    /// </summary>
    internal static async Task<OnboardingStateRecord> MarkLegacyImportAsync(
        AllstarrDbContext db,
        Guid userId,
        bool backendIdentityReady,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        bool reviewed = true)
    {
        var state = await db.OnboardingStates.SingleOrDefaultAsync(
            item => item.UserId == userId,
            cancellationToken);
        if (state == null)
        {
            state = Create(userId, "legacy-env-import", now);
            db.OnboardingStates.Add(state);
        }

        var steps = ReadSteps(state).Where(step => step != "skip:" + LegacyEnvironmentStep &&
            (!backendIdentityReady || step != "skip:" + BackendIdentityStep));
        if (reviewed) steps = steps.Append(LegacyEnvironmentStep);
        if (backendIdentityReady)
        {
            steps = steps.Append(BackendIdentityStep);
        }
        SetSteps(state, steps);
        state.CompletionSource = "legacy-env-import";
        state.UpdatedAt = now;
        state.Revision++;
        return state;
    }

    /// <summary>An administrator acknowledged an import's result: the guide's review step is done for them.</summary>
    internal static async Task MarkLegacyReviewedAsync(
        AllstarrDbContext db,
        Guid userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!await db.Users.AnyAsync(item => item.Id == userId, cancellationToken)) return;
        var state = await db.OnboardingStates.SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
        if (state == null)
        {
            state = Create(userId, "legacy-env-import", now);
            db.OnboardingStates.Add(state);
        }
        var steps = ReadSteps(state);
        if (steps.Contains(LegacyEnvironmentStep, StringComparer.Ordinal)) return;
        SetSteps(state, steps.Where(step => step != "skip:" + LegacyEnvironmentStep).Append(LegacyEnvironmentStep));
        state.UpdatedAt = now;
        state.Revision++;
    }

    private static async Task<OnboardingStateRecord> GetOrCreateAsync(
        AllstarrDbContext db,
        Guid userId,
        string source,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!await db.Users.AnyAsync(
                item => item.Id == userId,
                cancellationToken))
        {
            throw new OnboardingStateException(
                "user_required",
                "The administrator session is not linked to an Allstarr user.");
        }

        var state = await db.OnboardingStates.SingleOrDefaultAsync(
            item => item.UserId == userId,
            cancellationToken);
        if (state != null)
        {
            // Someone who followed the listener's steps and is an administrator now starts the setup guide itself.
            if (state.CompletionSource == FirstVisitSource) state.CompletionSource = source;
            return state;
        }

        var id = Guid.CreateVersion7();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO onboarding_states
                 ("Id", "UserId", "SchemaVersion", "CompletedStepsJson",
                  "CompletionSource", "CompletedAt", "ReopenedAt", "CreatedAt", "UpdatedAt", "Revision")
             VALUES
                 ({id}, {userId}, {SchemaVersion}, '[]',
                  {source}, NULL, NULL, {now.UtcTicks}, {now.UtcTicks}, 1)
             ON CONFLICT ("UserId") DO NOTHING
             """,
            cancellationToken);
        return await db.OnboardingStates.SingleAsync(
            item => item.UserId == userId,
            cancellationToken);
    }

    private static OnboardingStateRecord Create(
        Guid userId,
        string source,
        DateTimeOffset now) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            UserId = userId,
            SchemaVersion = SchemaVersion,
            CompletionSource = source,
            CreatedAt = now,
            UpdatedAt = now,
            Revision = 1
        };

    private static string[] ReadSteps(OnboardingStateRecord state)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(state.CompletedStepsJson, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void SetSteps(OnboardingStateRecord state, IEnumerable<string> steps) =>
        state.CompletedStepsJson = JsonSerializer.Serialize(
            steps.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
            JsonOptions);

    private static Task<bool> HasIdentityAsync(
        AllstarrDbContext db,
        Guid userId,
        CancellationToken cancellationToken) =>
        db.Users.AnyAsync(
            item => item.Id == userId && item.Enabled && item.IsAdmin,
            cancellationToken);

    // An installation counts as upgraded from version 2 while it runs on version 2's mounts, while old settings can be
    // read, once an import was applied, or once someone recorded progress on a step only upgrades show.
    private async Task<bool> IsUpgradeAsync(
        AllstarrDbContext db,
        OnboardingStateRecord? state,
        CancellationToken cancellationToken) =>
        configuration?["Storage:LegacyLayout"] == "true" ||
        (state != null && ReadSteps(state).Any(item => SetupGuide.UpgradeOnlySteps.Contains(
            item.StartsWith("skip:", StringComparison.Ordinal) ? item[5..] : item))) ||
        legacyEnvironment?.IsAvailable == true ||
        await db.LegacyEnvImports.AnyAsync(cancellationToken);

    private async Task<OnboardingStateSnapshot> SnapshotAsync(
        AllstarrDbContext db,
        OnboardingStateRecord? state,
        bool identityPresent,
        CancellationToken cancellationToken)
    {
        var guide = SetupGuide.For(await IsUpgradeAsync(db, state, cancellationToken));
        // The listener's own steps share the row and are nobody's business in the administrator's guide.
        var steps = state == null ? [] : ReadSteps(state).Where(item => !IsFirstVisitMarker(item)).ToArray();
        var identityCompleted = steps.Contains(BackendIdentityStep, StringComparer.Ordinal);
        var setupOpen = state?.ReopenedAt.HasValue == true;
        return new(
            state?.CompletedAt.HasValue == true && !setupOpen,
            setupOpen,
            !identityCompleted,
            state?.SchemaVersion ?? SchemaVersion,
            steps,
            state?.CompletionSource ?? "none",
            state?.CompletedAt,
            state?.ReopenedAt,
            state?.Revision ?? 0,
            identityCompleted && !identityPresent ? ["backend_identity_missing"] : [])
        {
            Steps = guide.Select(step => step with
            {
                State = steps.Contains(step.Id, StringComparer.Ordinal) ? "reviewed" :
                    steps.Contains("skip:" + step.Id, StringComparer.Ordinal) ? "skipped" : "pending"
            }).ToArray(),
            SkippedSteps = steps.Where(item => item.StartsWith("skip:", StringComparison.Ordinal))
                .Select(item => item[5..]).ToArray()
        };
    }

    private static void AddAudit(
        AllstarrDbContext db,
        OnboardingStateRecord state,
        Guid userId,
        string correlationId,
        string action) =>
        db.AuditEvents.Add(new AuditEventRecord
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = userId,
            Category = "onboarding",
            Action = action,
            Outcome = "succeeded",
            CorrelationId = correlationId,
            DetailsJson = JsonSerializer.Serialize(new
            {
                state.SchemaVersion,
                state.Revision
            }, JsonOptions),
            CreatedAt = state.UpdatedAt
        });
}
