using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using allstarr.Core.Capabilities;
using allstarr.Core.Operations;
using allstarr.Models.Domain;
using allstarr.Models.Settings;

namespace allstarr.Core.Settings;

public sealed record ProviderOrderPolicyDefinition(
    ProviderCapabilityKind Capability,
    string SettingKey,
    string BootstrapKey,
    string DefaultValue);

public static class ProviderOrderPolicyCatalog
{
    public static ImmutableArray<ProviderOrderPolicyDefinition> Definitions { get; } =
    [
        new(ProviderCapabilityKind.Metadata, "Providers:MetadataOrder", "MULTI_PROVIDER_METADATA_ORDER", "apple-download,deezer,qobuz"),
        new(ProviderCapabilityKind.Download, "Providers:DownloadOrder", "MULTI_PROVIDER_DOWNLOAD_ORDER", "apple-download,deezer,qobuz"),
        new(ProviderCapabilityKind.Streaming, "Providers:StreamingOrder", "MULTI_PROVIDER_STREAMING_ORDER", "apple-download,deezer,qobuz"),
        new(ProviderCapabilityKind.Playlist, "Providers:PlaylistOrder", "MULTI_PROVIDER_PLAYLIST_ORDER", "spotify,apple-download,deezer,qobuz"),
        new(ProviderCapabilityKind.Lyrics, "Providers:LyricsOrder", "MULTI_PROVIDER_LYRICS_ORDER", "backend,kept,spotify,apple-download,lrcred,lyricsplus,musixmatch,amll,zarzlrc,paxsenix,neteaselyrics,qqlyrics,kugoulyrics,lrcmux,lrclib,unison,genius,spicylyrics")
    ];

    public static ProviderOrderPolicyDefinition? Find(ProviderCapabilityKind capability) =>
        Definitions.FirstOrDefault(item => item.Capability == capability);

    internal static IReadOnlyList<string> NormalizeOrder(
        ProviderCapabilityKind capability, IEnumerable<string> configured)
    {
        var order = configured
            .Select(allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId)
            .Where(id => !RetiredProviderSettings.IsRetired(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return capability == ProviderCapabilityKind.Lyrics
            ? new[] { "backend", "kept" }.Where(item => !order.Contains(item, StringComparer.Ordinal))
                .Concat(order).ToArray()
            : order;
    }

}

public sealed record EffectiveProviderPolicySnapshot(
    ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>> ProviderOrders,
    ImmutableHashSet<string> DisabledProviders,
    string AudioQuality,
    double LocalPreferenceWindow)
{
    public Guid? UserId { get; init; }
    public ListeningPreferences Preferences { get; init; } = new();
    public string PreferenceRevision { get; init; } = string.Empty;
    public ImmutableDictionary<string, ProviderUseMode> ProviderModes { get; init; } =
        ImmutableDictionary<string, ProviderUseMode>.Empty;

    public ProviderUseMode GetProviderMode(string providerId)
    {
        var id = allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId(providerId);
        return RetiredProviderSettings.IsRetired(id) || DisabledProviders.Contains(id) ? ProviderUseMode.Off :
            ProviderModes.GetValueOrDefault(id, ProviderUseMode.Automatic);
    }

    public bool IsEnabled(string providerId) => GetProviderMode(providerId) != ProviderUseMode.Off;

    public bool IsAutomatic(string providerId) => GetProviderMode(providerId) == ProviderUseMode.Automatic;

    public IReadOnlyList<string> ApplyAutomaticProviderAvailability(
        ProviderCapabilityKind capability, IEnumerable<string> availableProviders) =>
        ApplyProviderAvailability(capability, availableProviders).Where(IsAutomatic).ToArray();

    public bool Includes(Song song) => ExplicitContentFilter.ShouldIncludeSong(song, ExplicitFilter);

    public bool Includes(int? explicitContent) => ExplicitContentFilter.ShouldInclude(explicitContent, ExplicitFilter);

    private ExplicitFilter ExplicitFilter => Enum.Parse<ExplicitFilter>(Preferences.ExplicitFilter);

    public IReadOnlyList<string> GetProviderOrder(ProviderCapabilityKind capability) =>
        ProviderOrders.TryGetValue(capability, out var order) ? order : [];

    public IReadOnlyList<string> ApplyProviderAvailability(
        ProviderCapabilityKind capability,
        IEnumerable<string> availableProviders)
    {
        var available = availableProviders
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId(item))
            .Where(IsEnabled)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var availableSet = available.ToHashSet(StringComparer.Ordinal);
        return ProviderOrderPolicyCatalog.NormalizeOrder(capability, GetProviderOrder(capability))
            .Where(availableSet.Contains)
            .Concat(available.OrderBy(id => capability == ProviderCapabilityKind.Streaming && id == "monochrome")
                .ThenBy(id => id, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }
}

public interface IEffectiveProviderPolicyResolver
{
    Task<EffectiveProviderPolicySnapshot> ResolveAsync(
        CancellationToken cancellationToken = default);

    Task<EffectiveProviderPolicySnapshot> ResolveForUserAsync(
        Guid userId, CancellationToken cancellationToken = default);
}

public sealed class EffectiveProviderPolicyResolver(IDurableRuntimeSettings settings, IProviderRegistry? registry = null,
    IRuntimeSettingsChangeSignal? changes = null)
    : IEffectiveProviderPolicyResolver
{
    private sealed record KeptPolicy(long Version, IReadOnlyList<ProviderDescriptor>? Providers, long At,
        Lazy<Task<EffectiveProviderPolicySnapshot>> Snapshot);
    // One search plans each source on its own, and every plan asks for the listener's settings. The change signal covers
    // the settings; the short time covers the account itself, which may be switched off meanwhile.
    private static readonly TimeSpan ListenerFor = TimeSpan.FromSeconds(2);
    private readonly ConcurrentDictionary<Guid, KeptPolicy> kept = new();
    private static readonly string[] Keys =
    [
        .. ProviderOrderPolicyCatalog.Definitions.Select(item => item.SettingKey),
        "Providers:Disabled",
        AudioQualityPolicy.SettingKey,
        "Matching:LocalPreferencePercent"
    ];

    public Task<EffectiveProviderPolicySnapshot> ResolveAsync(CancellationToken cancellationToken = default) =>
        KeptAsync(null, cancellationToken);

    public Task<EffectiveProviderPolicySnapshot> ResolveForUserAsync(
        Guid userId, CancellationToken cancellationToken = default) => KeptAsync(userId, cancellationToken);

    private async Task<EffectiveProviderPolicySnapshot> KeptAsync(Guid? userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (changes == null || userId == Guid.Empty) return await ResolveCoreAsync(userId, cancellationToken);
        var key = userId ?? Guid.Empty;
        KeptPolicy entry;
        while (true)
        {
            var known = kept.GetValueOrDefault(key);
            var version = changes.Version;
            var providers = registry?.Providers;
            if (known != null && known.Version == version && ReferenceEquals(known.Providers, providers) &&
                (userId == null || Stopwatch.GetElapsedTime(known.At) < ListenerFor) &&
                (!known.Snapshot.IsValueCreated || !known.Snapshot.Value.IsFaulted && !known.Snapshot.Value.IsCanceled))
            {
                RequestTiming.Current?.NoteCache(true);
                entry = known;
                break;
            }
            entry = new(version, providers, Stopwatch.GetTimestamp(), new(() => ResolveCoreAsync(userId, CancellationToken.None)));
            if (known == null ? kept.TryAdd(key, entry) : kept.TryUpdate(key, entry, known))
            {
                RequestTiming.Current?.NoteCache(false);
                break;
            }
        }
        return await entry.Snapshot.Value.WaitAsync(cancellationToken);
    }

    private async Task<EffectiveProviderPolicySnapshot> ResolveCoreAsync(
        Guid? userId, CancellationToken cancellationToken)
    {
        if (userId == Guid.Empty)
            throw new ArgumentException("A user is required.", nameof(userId));

        var values = await settings.GetManyAsync(Keys, cancellationToken);
        var preferences = await settings.GetPreferencesAsync(userId, cancellationToken);
        var orders = ProviderOrderPolicyCatalog.Definitions.ToImmutableDictionary(
            item => item.Capability,
            item => ((string[])values[item.SettingKey].Value).Select(allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId).Where(id => !RetiredProviderSettings.IsRetired(id)).Distinct(StringComparer.Ordinal).ToImmutableArray());
        if (preferences.Values.LyricsOrder is { } lyricsOrder)
            orders = orders.SetItem(ProviderCapabilityKind.Lyrics, lyricsOrder
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId)
                .Where(id => !RetiredProviderSettings.IsRetired(id))
                .Distinct(StringComparer.Ordinal).ToImmutableArray());
        var disabled = ((string[])values["Providers:Disabled"].Value)
            .Select(allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId)
            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

        return new EffectiveProviderPolicySnapshot(
            orders,
            disabled,
            AudioQualityPolicy.Lower((string)values[AudioQualityPolicy.SettingKey].Value, preferences.Values.QualityLimit),
            (int)values["Matching:LocalPreferencePercent"].Value / 100d)
        {
            UserId = userId,
            Preferences = preferences.Values,
            PreferenceRevision = preferences.Revision,
            ProviderModes = ResolveModes(preferences.Values.ProviderModes, preferences.HouseholdDefaults.ProviderModes)
        };
    }

    private ImmutableDictionary<string, ProviderUseMode> ResolveModes(IReadOnlyDictionary<string, string>? configured,
        IReadOnlyDictionary<string, string>? household)
    {
        var modes = (registry?.Providers ?? []).ToImmutableDictionary(
            provider => provider.Id, ProviderUsePolicy.DefaultMode, StringComparer.Ordinal).ToBuilder();
        foreach (var entry in configured ?? new Dictionary<string, string>())
        {
            var id = allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId(entry.Key);
            if (RetiredProviderSettings.IsRetired(id)) continue;
            var mode = ProviderUsePolicy.ParseMode(entry.Value);
            modes[id] = mode;
        }
        foreach (var entry in household ?? new Dictionary<string, string>())
        {
            if (!RetiredProviderSettings.IsRetired(entry.Key) && ProviderUsePolicy.ParseMode(entry.Value) == ProviderUseMode.Off)
                modes[allstarr.Core.Providers.AppleMusicKit.AppleMusicClient.NormalizeProviderId(entry.Key)] = ProviderUseMode.Off;
        }
        return modes.ToImmutable();
    }
}
