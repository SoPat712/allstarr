using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Controllers;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace allstarr.Tests;

public sealed class NewVersionCheckTests : IAsyncLifetime
{
    private const string Releases = "https://github.com/SoPat712/allstarr/releases";
    private SqliteTestDatabase _database = null!;
    private Factory _factory = null!;
    private readonly GitHub _gitHub = new();
    private readonly LogLines _log = new();

    public async Task InitializeAsync()
    {
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
    }

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Theory]
    [InlineData("3.0.0", "3.0.1")]
    [InlineData("3.0.1", null)]
    [InlineData("3.1.0", null)]
    [InlineData("3.0.0-beta.9", "3.1.0-beta.2")]
    [InlineData("3.1.0-beta.1", "3.1.0-beta.2")]
    [InlineData("3.1.0-rc.1", null)]
    public async Task AFinishedVersionHearsAboutFinishedVersionsAndABetaAboutBothKinds(string running, string? told)
    {
        _gitHub.Answer = Listing(("v3.1.0-beta.2", true), ("v3.0.1", false), ("v3.1.0-beta.1", true), ("v3.0.0", false),
            ("v3.0.0-beta.10", true));

        await Check(running).RunAsync(default);
        var status = await Check(running).StatusAsync();

        Assert.Equal(told != null, status.Notice);
        Assert.Equal(told != null, status.Newer);
        if (told != null) Assert.Equal((told, $"{Releases}/tag/v{told}"), (status.Newest, status.NewestUrl));
        else Assert.False(ReleaseVersion.IsNewer(status.Newest, running));
    }

    [Fact]
    public async Task AReleaseMarkedAsAPreReleaseIsOneWhateverItsNumberSaysAndDraftsDoNotCount()
    {
        _gitHub.Answer = Listing([("v3.3.0", false, true), ("v3.2.0", true, false), ("v3.0.1", false, false)]);

        await Check("3.0.0").RunAsync(default);

        Assert.Equal("3.0.1", (await Check("3.0.0").StatusAsync()).Newest);
        Assert.Equal("3.2.0", (await Check("3.0.0-rc.1").StatusAsync()).Newest);
    }

    [Fact]
    public async Task TheQuestionIsTheSameForEverybodyAndSaysNothingAboutThisInstallation()
    {
        _gitHub.Answer = Listing(("v3.0.1", false));

        await Check("3.0.0").RunAsync(default);
        await Check("3.0.0-beta.9").RunAsync(default);

        Assert.Equal(2, _gitHub.Requests.Count);
        Assert.All(_gitHub.Requests, request =>
        {
            Assert.Equal("GET https://api.github.com/repos/SoPat712/allstarr/releases?per_page=50", request.Line);
            Assert.Equal(["Accept: application/vnd.github+json", "User-Agent: Allstarr"], request.Headers);
        });
        // The registered client adds nothing either: no cookies, no trace header.
        var services = new ServiceCollection().AddNewVersionCheck().BuildServiceProvider();
        var handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(NewVersionCheck.HttpClientName);
        while (handler is DelegatingHandler { InnerHandler: { } inner }) handler = inner;
        var transport = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(transport.UseCookies);
        Assert.Null(transport.ActivityHeadersPropagator);
    }

    [Fact]
    public async Task NothingIsAskedOrSaidWhileTheSettingIsOff()
    {
        _gitHub.Answer = Listing(("v3.0.1", false));
        await Check("3.0.0").RunAsync(default);
        await Settings().ApplyBatchAsync([new(NewVersionCheck.EnabledKey, "false")], "fixture");
        _gitHub.Requests.Clear();

        await Check("3.0.0").RunAsync(default);

        Assert.Empty(_gitHub.Requests);
        var status = await Check("3.0.0").StatusAsync();
        Assert.Equal((false, false, null), (status.Enabled, status.Notice, status.Newest));

        await Settings().ApplyBatchAsync([new(NewVersionCheck.EnabledKey, "true", 1)], "fixture");
        Assert.True((await Check("3.0.0").StatusAsync()).Notice);
    }

    [Fact]
    public async Task NotNowHidesThatVersionForGoodAndALaterOneShowsAgain()
    {
        _gitHub.Answer = Listing(("v3.0.1", false), ("v3.0.0", false));
        await Check("3.0.0").RunAsync(default);

        Assert.True(await Check("3.0.0").HideAsync("3.0.1", null));
        Assert.False(await Check("3.0.0").HideAsync("9.9.9", null));
        Assert.False(await Check("3.0.0").HideAsync("<script>", null));

        await Check("3.0.0").RunAsync(default);
        var hidden = await Check("3.0.0").StatusAsync();
        Assert.False(hidden.Notice);
        // Settings, Health still names it.
        Assert.Equal((true, "3.0.1"), (hidden.Newer, hidden.Newest));

        _gitHub.Answer = Listing(("v3.0.2", false), ("v3.0.1", false), ("v3.0.0", false));
        await Check("3.0.0").RunAsync(default);
        Assert.Equal((true, "3.0.2"), ((await Check("3.0.0").StatusAsync()).Notice, (await Check("3.0.0").StatusAsync()).Newest));

        // A page opened earlier may still offer the older one; hiding it doesn't bring anything back.
        await Check("3.0.0").HideAsync("3.0.2", null);
        await Check("3.0.0").HideAsync("3.0.1", null);
        Assert.False((await Check("3.0.0").StatusAsync()).Notice);
    }

    [Theory]
    [InlineData("offline", "HttpRequestException")]
    [InlineData("slow", "TaskCanceledException")]
    [InlineData("403", "HTTP 403")]
    [InlineData("429", "HTTP 429")]
    [InlineData("503", "HTTP 503")]
    [InlineData("<html>Sign in to this network</html>", "JsonReaderException")]
    [InlineData("""{"message":"Not Found"}""", "InvalidOperationException")]
    [InlineData("""[{"name":"no tag"}]""", "KeyNotFoundException")]
    [InlineData("[]", "InvalidDataException")]
    public async Task ABadAnswerStaysSilentAndLeavesTheLastGoodOne(string answer, string reason)
    {
        _gitHub.Answer = Listing(("v3.0.1", false));
        await Check("3.0.0").RunAsync(default);
        _gitHub.Answer = answer;

        await Check("3.0.0").RunAsync(default);

        Assert.Equal("3.0.1", (await Check("3.0.0").StatusAsync()).Newest);
        Assert.Equal([$"Debug: The check for a new version got no usable answer ({reason})"], _log.Lines);
    }

    [Fact]
    public async Task TheSameAnswerIsNotWrittenAgain()
    {
        _gitHub.Answer = Listing(("v3.0.1", false));
        await Check("3.0.0").RunAsync(default);
        await Check("3.0.0").RunAsync(default);

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(1, (await db.RuntimeSettings.SingleAsync(item => item.Key == NewVersionCheck.PublishedKey)).Revision);
        Assert.Single(await db.AuditEvents.ToListAsync());
    }

    [Fact]
    public async Task TheReleaseNotesLinkOfAVersionThatWasNeverReleasedLeadsToAllReleases()
    {
        _gitHub.Answer = Listing(("v3.0.0", false));
        Assert.Equal(Releases, (await Check("3.0.0").StatusAsync()).RunningUrl);
        Assert.Null((await Check("3.0.0").StatusAsync()).Newest);

        await Check("3.0.0").RunAsync(default);

        Assert.Equal($"{Releases}/tag/v3.0.0", (await Check("3.0.0").StatusAsync()).RunningUrl);
        Assert.Equal(Releases, (await Check("3.0.1-beta.1").StatusAsync()).RunningUrl);
    }

    [Fact]
    public void ItRunsOnceADayThroughTheHousekeepingSchedules()
    {
        var schedule = UpkeepSchedules.Describe(Check("3.0.0").JobType)!;
        var first = DurableScheduleEngine.GetNextOccurrence(schedule.CronExpression, "UTC", new(2027, 1, 4, 12, 0, 0, TimeSpan.Zero))!.Value;
        Assert.Equal(first.AddDays(1), DurableScheduleEngine.GetNextOccurrence(schedule.CronExpression, "UTC", first));
    }

    [Fact]
    public async Task OnlyAdministratorsSeeOrHideIt()
    {
        _gitHub.Answer = Listing(("v99.0.0", false));
        await Check("3.0.0").RunAsync(default);

        Assert.IsType<UnauthorizedObjectResult>(await Controller(null).Get(default));
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(false).Get(default)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(false).Hide(new("99.0.0"), default)).StatusCode);
        Assert.True(Assert.IsType<NewVersionStatus>(Assert.IsType<OkObjectResult>(await Controller(true).Get(default)).Value).Notice);
        Assert.IsType<BadRequestObjectResult>(await Controller(true).Hide(new("1.2.3"), default));
        Assert.False(Assert.IsType<NewVersionStatus>(
            Assert.IsType<OkObjectResult>(await Controller(true).Hide(new("99.0.0"), default)).Value).Notice);
    }

    private NewVersionController Controller(bool? administrator)
    {
        var context = new DefaultHttpContext();
        if (administrator is { } value)
            context.Items[AdminAuthSessionService.HttpContextSessionItemKey] = new AdminAuthSession
            {
                SessionId = "session",
                UserId = "fixture",
                UserName = "Fixture",
                IsAdministrator = value,
                JellyfinAccessToken = "",
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            };
        return new(Check("3.0.0")) { ControllerContext = new() { HttpContext = context } };
    }

    private NewVersionCheck Check(string running) => new(_gitHub, Settings(), _log) { RunningVersion = running };

    private DurableRuntimeSettingsService Settings() =>
        new(_factory, new ConfigurationBuilder().Build(), new SystemPlatformClock(), new RuntimeSettingsChangeSignal());

    private static string Listing(params (string Tag, bool PreRelease)[] releases) =>
        Listing(releases.Select(item => (item.Tag, item.PreRelease, false)).ToArray());

    private static string Listing((string Tag, bool PreRelease, bool Draft)[] releases) =>
        JsonSerializer.Serialize(releases.Select(item => new
        {
            tag_name = item.Tag,
            prerelease = item.PreRelease,
            draft = item.Draft,
            html_url = "https://elsewhere.example.com/" + item.Tag,
            body = "Notes"
        }));

    private sealed class GitHub : HttpMessageHandler, IHttpClientFactory
    {
        public string Answer { get; set; } = "[]";
        public List<(string Line, string[] Headers)> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(($"{request.Method} {request.RequestUri}",
                request.Headers.Select(item => $"{item.Key}: {string.Join(' ', item.Value)}").Order(StringComparer.Ordinal).ToArray()));
            if (Answer == "offline") throw new HttpRequestException("No route to host");
            if (Answer == "slow") throw new TaskCanceledException("Timed out");
            return Task.FromResult(int.TryParse(Answer, out var status)
                ? new HttpResponseMessage((HttpStatusCode)status)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class LogLines : ILogger<NewVersionCheck>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add($"{logLevel}: {formatter(state, exception)}");
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AllstarrDbContext(options));
    }
}
