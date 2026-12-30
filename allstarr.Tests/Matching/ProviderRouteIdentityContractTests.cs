namespace allstarr.Tests;

public sealed class ProviderRouteIdentityContractTests
{
    [Fact]
    public void AdminSourceRoutes_AreStableAndOriginQualified()
    {
        var providers = File.ReadAllText(FindRepositoryFile(
            "allstarr",
            "Services",
            "Admin",
            "AdminUiProviders.cs"));

        Assert.Contains("provider.ImplementationOrigin ??= \"built_in\";", providers, StringComparison.Ordinal);
        Assert.Contains("provider.RouteId ??= $\"builtin:{provider.Id}\";", providers, StringComparison.Ordinal);
        Assert.Contains("RouteId = $\"{item.Origin.ToString().ToLowerInvariant()}:{item.Id}\"", providers, StringComparison.Ordinal);
        Assert.DoesNotContain("RouteId = item.Id,", providers, StringComparison.Ordinal);
    }

    private static string FindRepositoryFile(params string[] path)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine([current.FullName, .. path]);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"Could not locate {Path.Combine(path)}");
    }
}
