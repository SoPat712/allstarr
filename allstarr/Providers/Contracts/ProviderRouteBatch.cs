using System.Collections.Concurrent;
using allstarr.Core.Capabilities;
using allstarr.Core.Storage;

namespace allstarr.Core.Routing;

/// <summary>
/// What the routes of one listing share. A page plans a route for every song it names, and each plan would read the same
/// accounts again and ask every source for a link that most recordings do not have. The batch reads the accounts once
/// and the recordings' linked sources in one step. It belongs to a single listener's request and is dropped with it.
/// </summary>
public sealed class ProviderRouteBatch(IReadOnlyCollection<Guid> recordings)
{
    private readonly ConcurrentDictionary<(string, ProviderCapabilityKind, Guid?, bool, string), Lazy<Task<ProviderRouteAccountResolution?>>> accounts = new();
    private readonly object sync = new();
    private Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>>? links;

    internal Task<ProviderRouteAccountResolution?> AccountAsync(ProviderRouteAccountRequest request,
        Func<Task<ProviderRouteAccountResolution?>> read) => accounts.GetOrAdd(
        (request.ProviderId, request.Capability, request.RequestedAccountId, request.AllowSharedAccount,
            string.Join(',', (request.AllowedScopes ?? Array.Empty<ProviderAccountScope>()).Order())),
        _ => new(read)).Value;

    /// <summary>Whether this recording is known to have no link at the source, so there is nothing to ask for.</summary>
    internal async Task<bool> HasNoLinkAsync(Guid recording, string provider,
        Func<IReadOnlyCollection<Guid>, Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>>> read)
    {
        Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>> reading;
        lock (sync) reading = links ??= read(recordings);
        return (await reading).TryGetValue(recording, out var linked) && !linked.Contains(provider);
    }
}
