using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.ClientApi;
using allstarr.Core.Enrichment;
using allstarr.Core.Jobs;
using allstarr.Core.Protocols;

namespace allstarr.Core.NewReleases;

/// <summary>Adds a followed artist's release to the listener's library through the ordinary album add, so household
/// approval, trusted listeners, naming and duplicate checks apply exactly as when the listener adds it by hand.</summary>
public sealed class ReleaseAdditionJob : IDurableJobHandler
{
    public const string Type = "releases.add";
    private readonly IBackendLibraryAccessResolver access;
    private readonly Func<ProtocolExecutionContext, AddClientLibraryItem, string, CancellationToken, Task<ClientLibraryAddition>> add;
    private readonly IReleaseNotifications? notifications;

    public ReleaseAdditionJob(IBackendLibraryAccessResolver access, ClientLibraryAdditions additions, IReleaseNotifications? notifications = null)
        : this(access, (context, item, key, token) => additions.AddAsync(context, item, token, requestKey: key), notifications) { }

    internal ReleaseAdditionJob(IBackendLibraryAccessResolver access,
        Func<ProtocolExecutionContext, AddClientLibraryItem, string, CancellationToken, Task<ClientLibraryAddition>> add,
        IReleaseNotifications? notifications = null) => (this.access, this.add, this.notifications) = (access, add, notifications);

    public string JobType => Type;

    // The same release always has the same key, so asking again replays the earlier add instead of starting another.
    public static string RequestKey(Guid owner, string providerId, string albumId) =>
        $"release-add:{owner:N}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(providerId + ":" + albumId)))[..32]}";

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext execution, CancellationToken token)
    {
        ReleaseNotice? release;
        try { release = execution.Claim.Payload.Deserialize<ReleaseNotice>(); }
        catch (JsonException) { release = null; }
        if (release == null || execution.Claim.OwnerUserId is not { } owner || release.OwnerUserId != owner ||
            string.IsNullOrWhiteSpace(release.ProviderId) || string.IsNullOrWhiteSpace(release.AlbumId))
            return DurableJobCompletion.Failure("release_add_invalid", "The saved release addition is invalid.");
        var resolved = await access.ResolveUserAsync(owner, token);
        if (resolved.Context is not { } context)
            return DurableJobCompletion.Defer("release_add_backend", "The media server is unavailable.", TimeSpan.FromMinutes(5));
        ClientLibraryAddition addition;
        try
        {
            addition = await add(context, new($"ext-{release.ProviderId}-album-{release.AlbumId}", "album"),
                RequestKey(owner, release.ProviderId, release.AlbumId), token);
        }
        catch (KeyNotFoundException) { return DurableJobCompletion.Failure("release_add_not_found", "No source lists this release's songs yet."); }
        catch (PromotionException exception) { return DurableJobCompletion.Failure("release_add_refused", exception.Message); }
        catch (UnauthorizedAccessException) { return DurableJobCompletion.Failure("release_add_not_allowed", "This listener cannot add to the library."); }
        catch (ArgumentException) { return DurableJobCompletion.Failure("release_add_invalid", "The saved release addition is invalid."); }
        if (notifications != null) await notifications.ReleaseAddedAsync(release, addition.Id, addition.State, token);
        return DurableJobCompletion.Success();
    }
}
