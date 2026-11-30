using System.Text.RegularExpressions;

namespace allstarr.Tests;

/// <summary>Reads the "- Section__Key=${LEGACY_NAME:-default}" lines of the saved version 2 compose file.</summary>
internal static partial class LegacyComposeFixture
{
    public static IReadOnlyList<(string Variable, string LegacyKey, string Default)> Variables()
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository != null && !File.Exists(Path.Combine(repository.FullName, "allstarr.sln"))) repository = repository.Parent;
        return File.ReadLines(Path.Combine(repository!.FullName, "allstarr.Tests/Fixtures/LegacyV2/docker-compose.yml"))
            .Select(line => ComposeLine().Match(line))
            .Where(match => match.Success)
            .Select(match => (match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value))
            .ToArray();
    }

    // What the container sees when every variable is left at its compose default.
    public static Dictionary<string, string> DefaultEnvironment() =>
        Variables().ToDictionary(item => item.Variable, item => item.Default, StringComparer.Ordinal);

    [GeneratedRegex(@"^\s*-\s*([A-Za-z][A-Za-z0-9]*(?:__[A-Za-z][A-Za-z0-9]*)+)=\$\{([A-Z][A-Z0-9_]*)(?::-([^}]*))?\}\s*$")]
    private static partial Regex ComposeLine();
}
