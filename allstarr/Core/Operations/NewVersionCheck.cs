using System.Text.Json;
using allstarr.Core.Jobs;
using allstarr.Core.Settings;

namespace allstarr.Core.Operations;

/// <summary>One version GitHub lists: its release tag, and whether the release is marked as a pre-release.</summary>
internal sealed record PublishedRelease(string Tag, bool PreRelease);

/// <summary>
/// The running version and the newest one meant for it. <paramref name="Newest"/> is null until a check got an answer,
/// and while the check is off. <paramref name="Notice"/> says whether Home shows it.
/// </summary>
public sealed record NewVersionStatus(bool Enabled, string Running, string RunningUrl, string? Newest, string? NewestUrl,
    bool Newer, bool Notice);

/// <summary>
/// Asks GitHub once a day which versions of Allstarr are out, so administrators hear about a new one. The request is the
/// same for everybody and says nothing about this installation, and nothing is ever downloaded or installed. An answer
/// that can't be used leaves everything as it was.
/// </summary>
public sealed class NewVersionCheck(IHttpClientFactory clients, IDurableRuntimeSettings settings, ILogger<NewVersionCheck> logger)
    : IUpkeepTask
{
    public const string HttpClientName = "NewVersionCheck";
    public const string EnabledKey = "Updates:CheckEnabled";
    // What the last usable answer listed, and the version somebody answered with "Not now".
    public const string PublishedKey = "Updates:PublishedVersions";
    public const string HiddenKey = "Updates:HiddenVersion";
    public const int PublishedMaximumLength = 8192;

    // One request answers it for every installation, so the same one goes out whichever version is running.
    internal const string RequestUrl = "https://api.github.com/repos/SoPat712/allstarr/releases?per_page=50";
    // Not the usual user agent: that one names the running version.
    internal const string UserAgent = "Allstarr";
    private const string ReleasesPage = AppIdentity.RepositoryUrl + "/releases";
    private const int RememberedReleases = 50;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal string RunningVersion { get; init; } = AppVersion.Version;

    public string JobType => UpkeepSchedules.NewVersionJobType;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!(bool)(await settings.GetAsync(EnabledKey, cancellationToken)).Value) return;
        PublishedRelease[] releases;
        try { releases = await AskAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogDebug("The check for a new version got no usable answer ({Reason})",
                error is HttpRequestException { StatusCode: { } status } ? $"HTTP {(int)status}" : error.GetType().Name);
            return;
        }
        var saved = await settings.GetAsync(PublishedKey, cancellationToken);
        var value = JsonSerializer.Serialize(releases, JsonOptions);
        if (value == saved.NormalizedValue) return;
        await settings.ApplyBatchAsync([new(PublishedKey, value, saved.Revision)], "new-version-check", null, cancellationToken);
    }

    public async Task<NewVersionStatus> StatusAsync(CancellationToken cancellationToken = default)
    {
        var saved = await settings.GetManyAsync([EnabledKey, PublishedKey, HiddenKey], cancellationToken);
        var enabled = (bool)saved[EnabledKey].Value;
        var published = Published(saved[PublishedKey].NormalizedValue);
        var running = ReleaseVersion.Parse(RunningVersion);
        var current = published.FirstOrDefault(item => running != null && item.Version.CompareTo(running) == 0);
        var runningUrl = current.Release == null ? ReleasesPage : NotesUrl(current.Release);
        // A finished version hears about finished versions only; a beta or a candidate hears about both.
        var newest = published.FirstOrDefault(item => running is { IsPreRelease: true } ||
            !item.Release.PreRelease && !item.Version.IsPreRelease);
        if (!enabled || running == null || newest.Release == null)
            return new(enabled, RunningVersion, runningUrl, null, null, false, false);
        var newer = newest.Version.CompareTo(running) > 0;
        var hidden = ReleaseVersion.Parse(saved[HiddenKey].NormalizedValue);
        return new(true, RunningVersion, runningUrl, newest.Version.Text, NotesUrl(newest.Release), newer,
            newer && newest.Version.CompareTo(hidden) > 0);
    }

    /// <summary>Hides one version, and anything before it, from Home for good. False when no such version was listed.</summary>
    public async Task<bool> HideAsync(string? version, Guid? actorUserId, CancellationToken cancellationToken = default)
    {
        var saved = await settings.GetManyAsync([PublishedKey, HiddenKey], cancellationToken);
        if (ReleaseVersion.Parse(version) is not { } asked ||
            !Published(saved[PublishedKey].NormalizedValue).Any(item => item.Version.CompareTo(asked) == 0))
            return false;
        if (asked.CompareTo(ReleaseVersion.Parse(saved[HiddenKey].NormalizedValue)) > 0)
            await settings.ApplyBatchAsync([new(HiddenKey, asked.Text, saved[HiddenKey].Revision)], "admin-ui", actorUserId, cancellationToken);
        return true;
    }

    private async Task<PublishedRelease[]> AskAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, RequestUrl);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var client = clients.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken);
        var releases = document.RootElement.EnumerateArray()
            .Where(item => !item.GetProperty("draft").GetBoolean())
            .Select(item => new PublishedRelease(item.GetProperty("tag_name").GetString() ?? "", item.GetProperty("prerelease").GetBoolean()))
            .ToArray();
        var listed = Ordered(releases).Select(item => item.Release).Take(RememberedReleases).ToArray();
        return listed.Length > 0 ? listed : throw new InvalidDataException("No published version was listed.");
    }

    private static (PublishedRelease Release, ReleaseVersion Version)[] Published(string value)
    {
        try { return Ordered(JsonSerializer.Deserialize<PublishedRelease[]>(value, JsonOptions) ?? []); }
        catch (JsonException) { return []; }
    }

    // Newest first. Tags that name no version are left out.
    private static (PublishedRelease Release, ReleaseVersion Version)[] Ordered(IEnumerable<PublishedRelease> releases) => releases
        .Select(item => (Release: item, Version: ReleaseVersion.Parse(item.Tag)!))
        .Where(item => item.Version != null)
        .OrderByDescending(item => item.Version).ToArray();

    // Built here rather than taken from the answer, so the link always leads to this project's own releases.
    private static string NotesUrl(PublishedRelease release) => $"{ReleasesPage}/tag/{Uri.EscapeDataString(release.Tag)}";
}

public static class NewVersionCheckRegistration
{
    public static IServiceCollection AddNewVersionCheck(this IServiceCollection services)
    {
        services.AddUpkeepTask<NewVersionCheck>();
        services.AddHttpClient(NewVersionCheck.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseCookies = false,
            MaxAutomaticRedirections = 3,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            // No trace header either: the request carries nothing that could tell one installation from another.
            ActivityHeadersPropagator = null
        });
        return services;
    }
}
