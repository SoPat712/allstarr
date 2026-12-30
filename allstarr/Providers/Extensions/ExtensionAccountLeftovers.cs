using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Providers.Extensions;

/// <summary>
/// Finds connections no installed extension uses: from an earlier catalog, a removed connection or an uninstalled extension.
/// Checks and renewals skip them. Those Allstarr made itself are removed when the extension starts, the rest by a person.
/// </summary>
public static class ExtensionAccountLeftovers
{
    public const string OlderCatalog = "older-catalog";
    public const string RemovedConnection = "removed-connection";
    public const string ExtensionUninstalled = "extension-uninstalled";

    internal const string SessionSourceSetting = "__extensionSessionSource";
    internal const string SessionRemovedSetting = "__extensionSessionRemoved";

    public sealed record Package(string ExtensionId, ExtensionPackageState State, Guid? RegistryId, bool UsesSignedSession,
        DateTimeOffset? ActivatedAt, DateTimeOffset StagedAt);

    public static async Task<IReadOnlyDictionary<Guid, string>> FindAsync(AllstarrDbContext db,
        IReadOnlyCollection<ProviderAccountRecord> accounts, CancellationToken cancellationToken)
    {
        if (accounts.Count == 0) return new Dictionary<Guid, string>();
        var providers = accounts.Select(item => item.ProviderId).Distinct(StringComparer.Ordinal).ToArray();
        var rows = await db.ExtensionPackages.AsNoTracking().Where(item => providers.Contains(item.ExtensionId))
            .Select(item => new { item.ExtensionId, item.State, item.RegistryId, item.ManifestJson, item.ActivatedAt, item.StagedAt })
            .ToListAsync(cancellationToken);
        return Find(accounts, rows.Select(item => new Package(item.ExtensionId, item.State, item.RegistryId,
            UsesSignedSession(item.ManifestJson), item.ActivatedAt, item.StagedAt)).ToArray());
    }

    public static IReadOnlyDictionary<Guid, string> Find(IReadOnlyCollection<ProviderAccountRecord> accounts,
        IReadOnlyCollection<Package> packages)
    {
        var result = new Dictionary<Guid, string>();
        foreach (var account in accounts)
        {
            if (Reason(account, packages) is { } reason) result[account.Id] = reason;
        }
        return result;
    }

    private static string? Reason(ProviderAccountRecord account, IReadOnlyCollection<Package> packages)
    {
        if (ProviderAccountSettings.IsRemoved(account) || ReadFlag(account.SettingsJson, SessionRemovedSetting)) return RemovedConnection;
        var own = packages.Where(item => item.ExtensionId == account.ProviderId).ToArray();
        // Built-in sources have no package rows.
        if (own.Length == 0) return null;
        var installed = own.Where(item => item.State == ExtensionPackageState.Active).OrderByDescending(item => item.ActivatedAt)
            .Concat(own.Where(item => item.State == ExtensionPackageState.Disabled).OrderByDescending(item => item.ActivatedAt ?? item.StagedAt))
            .FirstOrDefault();
        if (installed == null)
            return own.All(item => item.State is ExtensionPackageState.Uninstalled or ExtensionPackageState.RolledBack)
                ? ExtensionUninstalled : null;
        if (!installed.UsesSignedSession) return null;
        // A connection without a source predates sources (or was added by hand) and stays in use.
        var source = ProviderAccountSettings.ReadText(account.SettingsJson, SessionSourceSetting);
        return source == null || source == SessionSource(installed.RegistryId) ? null : OlderCatalog;
    }

    internal static string SessionSource(Guid? registryId) => registryId?.ToString("N") ?? "local";

    /// <summary>A connection Allstarr made to hold an extension's sign-in, until a person configures it.</summary>
    public static bool IsAutomatic(ProviderAccountRecord account) =>
        account.CreatedByUserId == null && account.SecretReferenceId == null &&
        ProviderAccountSettings.ReadText(account.SettingsJson, SessionSourceSetting) != null;

    private static bool ReadFlag(string settingsJson, string key)
    {
        try
        {
            using var document = JsonDocument.Parse(settingsJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    internal static bool UsesSignedSession(string manifestJson)
    {
        try
        {
            using var document = JsonDocument.Parse(manifestJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("signedSession", out var value) && value.ValueKind == JsonValueKind.Object) return true;
            return root.TryGetProperty("spotiflacManifest", out var original) && original.ValueKind == JsonValueKind.Object &&
                original.TryGetProperty("signedSession", out value) && value.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }
}
