using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace allstarr.Tests;

/// <summary>
/// The guides in docs/api describe the client API by hand, so these compare them with the checked-in OpenAPI file and
/// the code that names the session features and events. A route, parameter or field that changes fails here until its
/// guide says so.
/// </summary>
public sealed partial class ClientApiGuideTests
{
    private const string Prefix = "/allstarr/v1/";
    private static readonly string Guide = Read("docs", "api", "v1.md");
    private static readonly JsonObject Spec = JsonNode.Parse(Read("apis", "specifications", "allstarr", "client-v1.json"))!.AsObject();
    private static readonly JsonObject Schemas = Spec["components"]!["schemas"]!.AsObject();

    [Fact]
    public void EveryRouteHasOneSectionThatNamesItsQueryParameters()
    {
        var sections = RouteHeading().Matches(Guide).ToDictionary(match => match.Groups[1].Value, match =>
        {
            var next = AnyHeading().Match(Guide, match.Index + match.Length);
            return Guide[match.Index..(next.Success ? next.Index : Guide.Length)];
        }, StringComparer.Ordinal);
        var operations = Operations().ToArray();

        Assert.NotEmpty(operations);
        Assert.Equal(operations.Select(item => item.Name).Order(StringComparer.Ordinal), sections.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, _, operation) in operations)
            foreach (var parameter in QueryParameters(operation))
                Assert.True(Regex.IsMatch(sections[name], $@"\b{Regex.Escape(parameter)}\b"),
                    $"The section for {name} does not mention the query parameter '{parameter}'.");
    }

    [Fact]
    public void TheBatchTableMatchesTheReadsItLists()
    {
        var table = Guide[Guide.IndexOf("| Path | Query options |", StringComparison.Ordinal)..Guide.IndexOf("Everything else is excluded", StringComparison.Ordinal)];
        var reads = Operations().Where(item => item.Method == "GET").ToDictionary(item => item.Name[4..], item => item.Operation, StringComparer.Ordinal);
        var listed = 0;
        foreach (var row in table.Split('\n').Skip(2).Where(line => line.StartsWith('|')))
        {
            var cells = row.Split('|');
            var options = Code().Matches(cells[2]).Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal).ToArray();
            foreach (var path in Code().Matches(cells[1]).Select(match => match.Groups[1].Value))
            {
                Assert.True(reads.TryGetValue(path, out var operation), $"The batch table lists an unknown read: {path}");
                Assert.Equal(QueryParameters(operation!).Order(StringComparer.Ordinal), options);
                listed++;
            }
        }
        Assert.True(listed > 20);
    }

    [Fact]
    public void EverySessionFeatureAndEventIsListed()
    {
        var features = FeatureKey().Matches(Read("allstarr", "Core", "ClientApiV2", "V2SessionReader.cs"))
            .Select(match => match.Groups[1].Value).ToArray();
        Assert.NotEmpty(features);
        Assert.All(features, feature => Assert.Contains($"`{feature}`", Guide, StringComparison.Ordinal));

        // The hub's own name for a new loudness or transition measurement; apps receive it as track.updated.
        var events = EventName().Matches(Read("allstarr", "Core", "ClientEvents", "ClientEvent.cs") + Read("allstarr", "Core", "ClientApiV2", "V2EventStream.cs"))
            .Select(match => match.Groups[1].Value).Where(name => name != "loudness.updated").Distinct().ToArray();
        Assert.Contains("track.updated", events);
        Assert.All(events, name => Assert.Contains($"| `{name}` |", Guide, StringComparison.Ordinal));
    }

    [Fact]
    public void EveryWorkedExampleFitsItsSchema()
    {
        var examples = Example().Matches(Read("docs", "api", "examples.md"));
        Assert.True(examples.Count >= 6);
        foreach (var match in examples.Cast<Match>())
        {
            var name = match.Groups[1].Value;
            Check(JsonNode.Parse(match.Groups[2].Value), Schemas[name] ?? throw new InvalidOperationException($"Unknown schema {name}"), name);
        }
    }

    private static void Check(JsonNode? value, JsonNode schema, string at)
    {
        if (schema["$ref"] is { } reference) schema = Schemas[reference.GetValue<string>().Split('/')[^1]]!;
        if (value == null)
        {
            Assert.True(Types(schema).Contains("null") || Types(schema).Length == 0, $"{at} cannot be null.");
            return;
        }
        if ((schema["anyOf"] ?? schema["oneOf"])?.AsArray().FirstOrDefault(option => option!["$ref"] != null) is { } named)
        {
            Check(value, named, at);
            return;
        }
        if (Types(schema) is { Length: > 0 } types)
            Assert.True(types.Contains(value.GetValueKind() switch
            {
                System.Text.Json.JsonValueKind.Object => "object",
                System.Text.Json.JsonValueKind.Array => "array",
                System.Text.Json.JsonValueKind.String => "string",
                System.Text.Json.JsonValueKind.Number => types.Contains("integer") ? "integer" : "number",
                _ => "boolean"
            }), $"{at} has the wrong type.");
        if (value is JsonArray items && schema["items"] is { } item)
            foreach (var (child, index) in items.Select((child, index) => (child, index)))
                Check(child, item, $"{at}[{index}]");
        if (value is not JsonObject fields) return;
        foreach (var required in schema["required"]?.AsArray() ?? [])
            Assert.True(fields.ContainsKey(required!.GetValue<string>()), $"{at} is missing '{required}'.");
        foreach (var (key, child) in fields)
            if (schema["properties"]?[key] is { } property) Check(child, property, $"{at}.{key}");
            else if (schema["additionalProperties"] is JsonObject other) Check(child, other, $"{at}.{key}");
            else Assert.True(schema["properties"] == null, $"{at} has no field '{key}'.");
    }

    private static string[] Types(JsonNode schema) => schema["type"] switch
    {
        JsonArray several => several.Select(type => type!.GetValue<string>()).ToArray(),
        { } one => [one.GetValue<string>()],
        null => []
    };

    private static IEnumerable<(string Name, string Method, JsonObject Operation)> Operations() =>
        from path in Spec["paths"]!.AsObject()
        from operation in path.Value!.AsObject()
        where operation.Value is JsonObject && operation.Key is "get" or "put" or "post" or "patch" or "delete" or "head"
        select ($"{operation.Key.ToUpperInvariant()} {path.Key}", operation.Key.ToUpperInvariant(), operation.Value.AsObject());

    private static IEnumerable<string> QueryParameters(JsonObject operation) =>
        (operation["parameters"]?.AsArray() ?? []).Where(parameter => parameter!["in"]!.GetValue<string>() == "query")
            .Select(parameter => parameter!["name"]!.GetValue<string>());

    private static string Read(params string[] path)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "allstarr.sln")))
                return File.ReadAllText(Path.Combine([directory.FullName, .. path]));
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    [GeneratedRegex(@"^#{3,4} `([A-Z]+ " + Prefix + @"[^`]+)`$", RegexOptions.Multiline)]
    private static partial Regex RouteHeading();

    [GeneratedRegex(@"^#{2,4} ", RegexOptions.Multiline)]
    private static partial Regex AnyHeading();

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex Code();

    [GeneratedRegex(@"\[""(\w+)""\] =")]
    private static partial Regex FeatureKey();

    [GeneratedRegex(@"Create\(""([A-Za-z.]+)""")]
    private static partial Regex EventName();

    [GeneratedRegex(@"<!-- schema: (\w+) -->\s*```json\s*(.*?)```", RegexOptions.Singleline)]
    private static partial Regex Example();
}
