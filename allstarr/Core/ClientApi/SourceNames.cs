namespace allstarr.Core.ClientApi;

/// <summary>
/// Tells sources with one name apart in an answer: an extension that calls itself what another source there is called is
/// named as the extension. Its name stays its own everywhere else.
/// </summary>
internal static class SourceNames
{
    /// <summary>The names that differ from a source's own, by its id.</summary>
    internal static IReadOnlyDictionary<string, string> Apart(IEnumerable<(string Id, string Name)> sources, Func<string, bool> isExtension)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in sources.DistinctBy(source => source.Id, StringComparer.Ordinal)
            .GroupBy(source => source.Name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
        {
            var extensions = group.Where(source => isExtension(source.Id)).ToArray();
            foreach (var (id, name) in extensions)
                names[id] = extensions.Length == 1 ? $"{name} (extension)" : $"{name} (extension {id})";
        }
        return names;
    }
}
