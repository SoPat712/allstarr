using allstarr.Core.Protocols;

namespace allstarr.Tests;

public sealed partial class ProtocolLyricsAutomaticTests
{
    [Fact]
    public async Task ASourceJustOverItsTurnStillDeliversWhileTheLookupLasts()
    {
        var slow = new Source("lyricsplus") { ObserveCancellation = true };
        var fast = new Source("lrclib", Result("lrclib", false));
        await using var fixture = new Fixture(slow, fast);
        var pending = fixture.FindAsync();
        await StartAsync(pending, slow);
        await fixture.Clock.WaitForTimersAsync(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(3));
        fixture.Clock.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Equal("lrclib", (await pending.WaitAsync(TimeSpan.FromSeconds(5)))?.Source);

        fixture.Clock.Advance(TimeSpan.FromSeconds(2.5));
        Assert.False(Assert.Single(slow.Tokens).IsCancellationRequested);
        slow.Completion.SetResult(Result("lyricsplus", true));
        await fixture.EventPublished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("lyrics.updated", Assert.Single(fixture.Events).Type);
    }

    [Fact]
    public async Task OnlySoManySlowSourcesRunOnAtOnce()
    {
        string[] ids = ["lyricsplus", "lrcred", "unison", "genius"];
        var slow = ids.Select(id => new Source(id) { ObserveCancellation = true }).ToArray();
        await using var fixture = new Fixture(slow);
        // Three songs with four slow sources each: twelve turns that end together.
        string[] songs = ["first", "second", "third"];
        var pending = songs.Select(song => fixture.FindAsync(resourceKey: song)).ToArray();
        foreach (var source in slow) await source.WaitForCallsAsync(songs.Length);
        fixture.Clock.Advance(TimeSpan.FromSeconds(3));
        int Running() => slow.Sum(source => source.Tokens.Count(token => !token.IsCancellationRequested));
        using var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Running() > ProtocolLyricsResolver.RunOnPlaces) await Task.Delay(10, stopped.Token);
        Assert.All(await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)), Assert.Null);
        Assert.Equal(ProtocolLyricsResolver.RunOnPlaces, Running());
    }

    [Fact]
    public async Task NothingFoundYetIsWaitedForUpToThreeSecondsAndTheFirstLyricsAnswer()
    {
        var first = new Source("lrclib");
        var other = new Source("lyricsplus");
        await using var fixture = new Fixture(other, first);
        var pending = fixture.FindAsync(new ProtocolLyricsSources { WaitForFirstLyrics = true });
        await StartAsync(pending, first);
        await fixture.Clock.WaitForTimersAsync(TimeSpan.FromSeconds(1.5));
        fixture.Clock.Advance(TimeSpan.FromSeconds(1.5));
        // The second wait covers what is left of the three seconds.
        await fixture.Clock.WaitForTimersAsync(TimeSpan.FromSeconds(1.5));
        Assert.False(pending.IsCompleted);
        first.Completion.SetResult(Result("lrclib", false));
        Assert.Equal("lrclib", (await pending.WaitAsync(TimeSpan.FromSeconds(5)))?.Source);
        Assert.False(other.Completion.Task.IsCompleted);
    }

    [Fact]
    public async Task ThreeSecondsWithoutAnyLyricsAnswerNone()
    {
        var slow = new Source("lyricsplus");
        await using var fixture = new Fixture(slow);
        var pending = fixture.FindAsync(new ProtocolLyricsSources { WaitForFirstLyrics = true });
        await StartAsync(pending, slow);
        await fixture.Clock.WaitForTimersAsync(TimeSpan.FromSeconds(1.5));
        fixture.Clock.Advance(TimeSpan.FromSeconds(1.5));
        await fixture.Clock.WaitForTimersAsync(TimeSpan.FromSeconds(1.5));
        fixture.Clock.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(slow.Completion.Task.IsCompleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheResponseBudgetHoldsWithWeakerLyricsInHandAndForAppsToldAboutLaterOnes(bool weaker)
    {
        var slow = new Source("lyricsplus");
        var fast = new Source("lrclib", weaker ? Result("lrclib", false) : None("lrclib"));
        await using var fixture = new Fixture(slow, fast);
        var pending = fixture.FindAsync(new ProtocolLyricsSources { WaitForFirstLyrics = weaker });
        await StartAsync(pending, fast);
        await slow.WaitForCallsAsync(1);
        await fixture.Clock.WaitForTimersAsync(TimeSpan.FromSeconds(1.5));
        fixture.Clock.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Equal(weaker ? "lrclib" : null, (await pending.WaitAsync(TimeSpan.FromSeconds(5)))?.Source);
    }
}
