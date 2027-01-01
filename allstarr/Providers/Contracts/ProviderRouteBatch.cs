using System.Collections.Concurrent;
using allstarr.Core.Storage;

namespace allstarr.Providers.Contracts;

/// <summary>
/// What the routes of one listing share: the accounts and the recordings' linked sources, read once instead of per song.
/// It belongs to one listener's request.
/// </summary>
public sealed class ProviderRouteBatch(IReadOnlyCollection<Guid> recordings)
{
    private readonly ConcurrentDictionary<(string, ProviderCapabilityKind, Guid?, bool, bool, string), Lazy<Task<ProviderRouteAccountResolution?>>> accounts = new();
    private readonly object sync = new();
    private Task<IReadOnlyDictionary<Guid, IReadOnlySet<string>>>? links;

    internal Task<ProviderRouteAccountResolution?> AccountAsync(ProviderRouteAccountRequest request,
        Func<Task<ProviderRouteAccountResolution?>> read) => accounts.GetOrAdd(
        (request.ProviderId, request.Capability, request.RequestedAccountId, request.AllowSharedAccount, request.EvenSignedOut,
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
