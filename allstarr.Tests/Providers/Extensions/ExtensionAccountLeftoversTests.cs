using allstarr.Providers.Extensions;
using allstarr.Core.Storage;

namespace allstarr.Tests;

public sealed class ExtensionAccountLeftoversTests
{
    private const string Extension = "fixture-signed";
    private const string OldCatalog = "0123456789abcdef0123456789abcdef";
    private static readonly Guid CurrentCatalog = Guid.Parse("fedcba98-7654-3210-fedc-ba9876543210");

    [Fact]
    public void ConnectionsFromAnOlderCatalogAndRemovedOnesAreLeftovers()
    {
        var current = Account($$"""{"__extensionSessionSource":"{{CurrentCatalog:N}}"}""");
        var older = Account($$"""{"__extensionSessionSource":"{{OldCatalog}}"}""");
        var unsourced = Account("{}");
        var removed = Account("""{"__extensionSessionRemoved":true,"__extensionSessionSource":"local"}""");
        var hidden = Account($$"""{"__removed":true,"__extensionSessionSource":"{{CurrentCatalog:N}}"}""");

        var leftovers = ExtensionAccountLeftovers.Find([current, older, unsourced, removed, hidden],
            [Package(ExtensionPackageState.Active, CurrentCatalog, signed: true)]);

        Assert.False(leftovers.ContainsKey(current.Id));
        // A connection without a source (older installs, or one added by hand) stays in use.
        Assert.False(leftovers.ContainsKey(unsourced.Id));
        Assert.Equal(ExtensionAccountLeftovers.OlderCatalog, leftovers[older.Id]);
        Assert.Equal(ExtensionAccountLeftovers.RemovedConnection, leftovers[removed.Id]);
        Assert.Equal(ExtensionAccountLeftovers.RemovedConnection, leftovers[hidden.Id]);
    }

    [Fact]
    public void DisabledExtensionsKeepTheirConnectionAndUninstalledOnesLeaveThemBehind()
    {
        var current = Account("""{"__extensionSessionSource":"local"}""");

        Assert.Empty(ExtensionAccountLeftovers.Find([current],
            [Package(ExtensionPackageState.Disabled, null, signed: true)]));
        Assert.Equal(ExtensionAccountLeftovers.ExtensionUninstalled, ExtensionAccountLeftovers.Find([current],
            [Package(ExtensionPackageState.Uninstalled, null, signed: true)])[current.Id]);
        // A new version still waiting for review does not decide anything yet.
        Assert.Empty(ExtensionAccountLeftovers.Find([current],
            [Package(ExtensionPackageState.ReviewRequired, CurrentCatalog, signed: true)]));
    }

    [Fact]
    public void BuiltInSourcesAndExtensionsWithoutASignInAreLeftAlone()
    {
        var builtIn = Account("{}", provider: "deezer");
        var plain = Account($$"""{"__extensionSessionSource":"{{OldCatalog}}"}""");

        Assert.Empty(ExtensionAccountLeftovers.Find([builtIn, plain],
            [Package(ExtensionPackageState.Active, CurrentCatalog, signed: false)]));
    }

    [Fact]
    public async Task FindAsync_ReadsTheInstalledPackage()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var current = Account("""{"__extensionSessionSource":"local"}""");
        var older = Account($$"""{"__extensionSessionSource":"{{OldCatalog}}"}""");
        await using (var db = new AllstarrDbContext(database.Options))
        {
            db.ProviderAccounts.AddRange(current, older);
            db.ExtensionPackages.Add(new ExtensionPackageRecord
            {
                Id = Guid.CreateVersion7(),
                ExtensionId = Extension,
                DisplayName = "Fixture signed",
                Version = "1.0.0",
                SdkVersion = "1",
                Sha256 = new string('a', 64),
                ContentSha256 = new string('b', 64),
                PackagePath = "/fixture/packages/signed",
                ManifestJson = """{"spotiflacManifest":{"signedSession":{"namespace":"fixture","baseUrl":"https://api.example.test/"}}}""",
                State = ExtensionPackageState.Active,
                StagedAt = DateTimeOffset.UtcNow,
                ActivatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        await using var read = new AllstarrDbContext(database.Options);
        var leftovers = await ExtensionAccountLeftovers.FindAsync(read, [current, older], default);

        var leftover = Assert.Single(leftovers);
        Assert.Equal(older.Id, leftover.Key);
        Assert.Equal(ExtensionAccountLeftovers.OlderCatalog, leftover.Value);
    }

    private static ProviderAccountRecord Account(string settings, string provider = Extension) => new()
    {
        Id = Guid.CreateVersion7(),
        ProviderId = provider,
        DisplayName = "Fixture",
        Enabled = true,
        Revision = 1,
        SettingsJson = settings,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private static ExtensionAccountLeftovers.Package Package(ExtensionPackageState state, Guid? registryId, bool signed) =>
        new(Extension, state, registryId, signed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
}
