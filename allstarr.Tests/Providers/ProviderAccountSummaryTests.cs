using allstarr.Core.Providers;

namespace allstarr.Tests;

public sealed class ProviderAccountSummaryTests
{
    private static readonly DateTimeOffset SignedInAt = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void StreamingFailsWhileMetadataAndPlaylistsWork_IsPartly()
    {
        var overview = ProviderAccountSummary.Summarize(true,
        [
            Status("metadata", ProviderHealthState.Healthy),
            Status("playlist", ProviderHealthState.Healthy),
            Status("streaming", ProviderHealthState.Degraded, "timeout"),
            Status("download", ProviderHealthState.Unknown, "download-not-verified")
        ], SignedIn(), usesSignedSession: true, leftoverReason: null);

        Assert.Equal(ProviderAccountSummary.Partly, overview.Summary);
        Assert.Equal(new[] { "metadata", "playlist" }, overview.Working);
        // The download that was not verified yet is neither working nor failing.
        Assert.Equal(new[] { "streaming" }, overview.Failing);
        Assert.False(overview.Leftover);
    }

    [Fact]
    public void SignInResultFromBeforeTheLatestSignIn_IsNotReportedAsSignIn()
    {
        var stored = Status("metadata", ProviderHealthState.Degraded, "account-needs-reauthentication", SignedInAt.AddHours(-2));
        var before = stored with { SignInExpired = true };

        var overview = ProviderAccountSummary.Summarize(true,
            [before, Status("playlist", ProviderHealthState.Healthy, testedAt: SignedInAt.AddMinutes(1))],
            SignedIn(), usesSignedSession: true, leftoverReason: null);
        var shown = ProviderAccountSummary.ForDisplay(before, SignedIn());

        Assert.Equal(ProviderAccountSummary.Working, overview.Summary);
        Assert.Empty(overview.Failing);
        Assert.True(ProviderAccountSummary.PredatesSignIn(before, SignedIn()));
        Assert.Equal(ProviderHealthState.Unknown, shown.Health);
        Assert.Equal(ProviderAccountSummary.PredatesSignInReason, shown.ReasonCode);
        Assert.False(shown.SignInExpired);
    }

    [Fact]
    public void SignInResultAfterTheLatestSignIn_IsSignIn()
    {
        var after = Status("metadata", ProviderHealthState.Degraded, "account-needs-reauthentication", SignedInAt.AddHours(1));

        var overview = ProviderAccountSummary.Summarize(true,
            [after, Status("playlist", ProviderHealthState.Healthy, testedAt: SignedInAt.AddHours(1))],
            SignedIn(), usesSignedSession: true, leftoverReason: null);

        Assert.Equal(ProviderAccountSummary.SignIn, overview.Summary);
        Assert.Equal(new[] { "metadata" }, overview.Failing);
        Assert.Same(after, ProviderAccountSummary.ForDisplay(after, SignedIn()));
    }

    [Theory]
    [InlineData(ProviderAccountSession.Expired)]
    [InlineData(ProviderAccountSession.SignedOut)]
    [InlineData(ProviderAccountSession.NeedsVerification)]
    public void SessionThatIsNotSignedIn_IsSignInWhateverTheChecksSay(string state)
    {
        var overview = ProviderAccountSummary.Summarize(true, [Status("metadata", ProviderHealthState.Healthy)],
            new ProviderAccountSession(state, null, false, null), usesSignedSession: true, leftoverReason: null);

        Assert.Equal(ProviderAccountSummary.SignIn, overview.Summary);
    }

    [Fact]
    public void OtherOutcomes()
    {
        IReadOnlyList<ProviderRuntimeStatus> working = [Status("metadata", ProviderHealthState.Healthy)];
        Assert.Equal(ProviderAccountSummary.Working,
            ProviderAccountSummary.Summarize(true, working, null, false, null).Summary);
        Assert.Equal(ProviderAccountSummary.Failing, ProviderAccountSummary.Summarize(true,
            [Status("metadata", ProviderHealthState.Degraded, "unreachable")], null, false, null).Summary);
        Assert.Equal(ProviderAccountSummary.Unchecked, ProviderAccountSummary.Summarize(true,
            [Status("metadata", ProviderHealthState.Unknown)], null, false, null).Summary);
        Assert.Equal(ProviderAccountSummary.Off, ProviderAccountSummary.Summarize(false, working, null, false, null).Summary);
        Assert.Equal(ProviderAccountSummary.Off, ProviderAccountSummary.Summarize(true,
            [Status("metadata", ProviderHealthState.Healthy) with { IsEnabled = false }], null, false, null).Summary);
        var leftover = ProviderAccountSummary.Summarize(true, working, null, true, "older-catalog");
        Assert.Equal(ProviderAccountSummary.Off, leftover.Summary);
        Assert.True(leftover.Leftover);
        // A built-in source whose credential was rejected asks for a new sign-in.
        Assert.Equal(ProviderAccountSummary.SignIn, ProviderAccountSummary.Summarize(true,
            [Status("playlist", ProviderHealthState.Degraded, "account-needs-reauthentication")], null, false, null).Summary);
    }

    // A rate limit says when the account is used again, but only while nothing else is wrong with it.
    [Fact]
    public void RateLimitedAccount_SaysTheSoonestRetryOnlyWhenNothingElseFails()
    {
        var soon = SignedInAt.AddMinutes(20);
        var later = SignedInAt.AddHours(1);
        var paused = Status("metadata", ProviderHealthState.Degraded, "rate-limited") with { RetryAt = later };
        var pausedWhileWorking = Status("playlist", ProviderHealthState.Healthy, "circuit_open") with { RetryAt = soon };

        var limited = ProviderAccountSummary.Summarize(true, [paused, pausedWhileWorking], SignedIn(), usesSignedSession: true,
            leftoverReason: null);
        Assert.Equal(soon, limited.RetryAt);

        var alsoBroken = ProviderAccountSummary.Summarize(true,
            [paused, Status("download", ProviderHealthState.Degraded, "timeout")], SignedIn(), usesSignedSession: true, leftoverReason: null);
        Assert.Null(alsoBroken.RetryAt);
        var signedOut = ProviderAccountSummary.Summarize(true, [paused],
            new ProviderAccountSession(ProviderAccountSession.Expired, null, false, null), usesSignedSession: true, leftoverReason: null);
        Assert.Null(signedOut.RetryAt);
        Assert.Null(ProviderAccountSummary.Summarize(false, [paused], null, false, null).RetryAt);
        Assert.Null(ProviderAccountSummary.Summarize(true, [Status("metadata", ProviderHealthState.Healthy)], null, false, null).RetryAt);
    }

    private static ProviderAccountSession SignedIn() =>
        new(ProviderAccountSession.SignedIn, "2099-01-01T00:00:00Z", true, SignedInAt);

    private static ProviderRuntimeStatus Status(string capability, ProviderHealthState health, string? reason = null,
        DateTimeOffset? testedAt = default)
    {
        return new()
        {
            Provider = "fixture-extension",
            Capability = capability,
            IsSupported = true,
            IsEnabled = true,
            Configuration = ProviderConfigurationState.Configured,
            Health = health,
            ReasonCode = reason,
            TestedAt = testedAt ?? SignedInAt.AddMinutes(5)
        };
    }
}
