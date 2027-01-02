using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace allstarr.Core.Playlists.Smart;

public enum SmartFieldType { Text, Tags, Number, Date, Boolean }

/// <summary>A song fact a rule can test, with the operators that make sense for it.</summary>
public sealed record SmartField(string Name, SmartFieldType Type, string Label, IReadOnlyList<string> Operators, bool Sortable,
    IReadOnlyList<string> Aliases)
{
    public string? Unit => Name switch { "duration" => "seconds", "dateAdded" or "lastPlayed" or "dateLoved" => "days or YYYY-MM-DD", _ => null };
}

/// <summary>A parsed rule tree. Groups hold rules or further groups; "all" needs every one, "any" needs one.</summary>
public abstract record SmartCriteria;

public sealed record SmartGroup(bool All, IReadOnlyList<SmartCriteria> Items) : SmartCriteria;

/// <summary>One test of one field. Ranges keep both ends; dates are UTC midnights; relative dates count days.</summary>
public sealed record SmartCondition(string Operator, string Field, string? Text = null, double? Number = null, double? Upper = null,
    DateTimeOffset? Date = null, DateTimeOffset? UpperDate = null, int? Days = null, bool? Flag = null) : SmartCriteria;

/// <summary>
/// Smart playlist rules in the JSON shape Navidrome uses for its .nsp files, so rules written for it, or by an editor
/// such as Feishin's, carry over: <c>{"all": [{"is": {"loved": true}}, {"notInTheLast": {"lastPlayed": 90}}]}</c>.
/// Field names are matched without regard to case, and Navidrome's spellings (albumartist, dateadded, playcount,
/// lastplayed) are accepted.
/// </summary>
public static class SmartRules
{
    public const int MaximumConditions = 50, MaximumDepth = 5, MaximumTextLength = 200, MaximumLimit = 1000, MaximumDays = 36600;

    private static readonly string[] TextOperators = ["is", "isNot", "contains", "notContains", "startsWith", "endsWith"];
    private static readonly string[] TagOperators = ["is", "isNot", "contains", "notContains"];
    private static readonly string[] NumberOperators = ["is", "isNot", "gt", "lt", "inTheRange"];
    private static readonly string[] DateOperators = ["before", "after", "inTheLast", "notInTheLast", "inTheRange"];
    private static readonly string[] BooleanOperators = ["is", "isNot"];
    public static readonly string[] PlaylistOperators = ["inPlaylist", "notInPlaylist"];

    public static readonly IReadOnlyList<SmartField> Fields =
    [
        new("title", SmartFieldType.Text, "Title", TextOperators, true, []),
        new("artist", SmartFieldType.Text, "Artist", TextOperators, true, []),
        new("albumArtist", SmartFieldType.Text, "Album artist", TextOperators, true, ["albumartist"]),
        new("album", SmartFieldType.Text, "Album", TextOperators, true, []),
        new("genre", SmartFieldType.Tags, "Genre", TagOperators, false, ["genres"]),
        new("year", SmartFieldType.Number, "Year", NumberOperators, true, ["releaseyear"]),
        new("duration", SmartFieldType.Number, "Length", NumberOperators, true, []),
        new("dateAdded", SmartFieldType.Date, "Added", DateOperators, true, ["dateadded", "added"]),
        new("playCount", SmartFieldType.Number, "Plays", NumberOperators, true, ["playcount", "plays"]),
        new("lastPlayed", SmartFieldType.Date, "Last played", DateOperators, true, ["lastplayed"]),
        new("loved", SmartFieldType.Boolean, "Hearted", BooleanOperators, false, ["hearted", "starred", "favorite"]),
        new("dateLoved", SmartFieldType.Date, "Hearted on", DateOperators, true, ["dateloved", "datehearted"]),
        new("explicit", SmartFieldType.Boolean, "Explicit", BooleanOperators, false, []),
        new("source", SmartFieldType.Text, "Source", ["is", "isNot"], false, []),
        new("version", SmartFieldType.Tags, "Version", TagOperators, false, [])
    ];

    public static readonly IReadOnlyList<string> SortFields = [.. Fields.Where(field => field.Sortable).Select(field => field.Name), "random"];

    public static SmartField? Field(string name) => Fields.FirstOrDefault(field =>
        field.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
        field.Aliases.Any(alias => alias.Equals(name, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Reads and checks a rule tree. Throws <see cref="ArgumentException"/> with a reason a listener can act on.</summary>
    public static SmartCriteria Parse(JsonElement rules)
    {
        var count = 0;
        var parsed = Criteria(rules, 0, ref count) as SmartGroup ?? throw new ArgumentException("Rules start with an \"all\" or \"any\" group.");
        if (count == 0) throw new ArgumentException("Add at least one rule.");
        return parsed;
    }

    private static SmartCriteria Criteria(JsonElement node, int depth, ref int count)
    {
        if (node.ValueKind != JsonValueKind.Object) throw new ArgumentException("Each rule is a JSON object.");
        var properties = node.EnumerateObject().ToArray();
        if (properties.Length != 1) throw new ArgumentException("Each rule names exactly one operator or group.");
        var property = properties[0];
        if (property.Name is "all" or "any")
        {
            if (depth >= MaximumDepth) throw new ArgumentException($"Groups nest at most {MaximumDepth} deep.");
            if (property.Value.ValueKind != JsonValueKind.Array) throw new ArgumentException("A group holds a list of rules.");
            var items = new List<SmartCriteria>();
            foreach (var item in property.Value.EnumerateArray()) items.Add(Criteria(item, depth + 1, ref count));
            return new SmartGroup(property.Name == "all", items);
        }
        if (++count > MaximumConditions) throw new ArgumentException($"Use at most {MaximumConditions} rules.");
        return Condition(property.Name, property.Value);
    }

    private static SmartCondition Condition(string op, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new ArgumentException($"\"{op}\" needs a field and a value.");
        var pairs = body.EnumerateObject().ToArray();
        if (pairs.Length != 1) throw new ArgumentException($"\"{op}\" tests exactly one field.");
        var (name, value) = (pairs[0].Name, pairs[0].Value);
        if (PlaylistOperators.Contains(op))
        {
            if (!name.Equals("id", StringComparison.OrdinalIgnoreCase) || value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(value.GetString()) || value.GetString()!.Length > MaximumTextLength)
                throw new ArgumentException($"\"{op}\" names a playlist: {{\"id\": \"…\"}}.");
            return new(op, "playlist", Text: value.GetString()!.Trim());
        }
        var field = Field(name) ?? throw new ArgumentException($"Unknown field \"{name}\".");
        var canonical = field.Operators.FirstOrDefault(item => item.Equals(op, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"{field.Label} can't use \"{op}\".");
        return field.Type switch
        {
            SmartFieldType.Text or SmartFieldType.Tags => new(canonical, field.Name, Text: TextValue(value, field)),
            SmartFieldType.Boolean => new(canonical, field.Name, Flag: value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String when bool.TryParse(value.GetString(), out var flag) => flag,
                _ => throw new ArgumentException($"{field.Label} is true or false.")
            }),
            SmartFieldType.Number when canonical == "inTheRange" => NumberRange(canonical, field, value),
            SmartFieldType.Number => new(canonical, field.Name, Number: NumberValue(value, field)),
            SmartFieldType.Date when canonical is "inTheLast" or "notInTheLast" => new(canonical, field.Name, Days: DaysValue(value, field)),
            SmartFieldType.Date when canonical == "inTheRange" => DateRange(canonical, field, value),
            _ => new(canonical, field.Name, Date: DateValue(value, field))
        };
    }

    private static string TextValue(JsonElement value, SmartField field)
    {
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumTextLength || text.Any(char.IsControl))
            throw new ArgumentException($"{field.Label} needs text of 1–{MaximumTextLength} characters.");
        return text.Trim();
    }

    private static double NumberValue(JsonElement value, SmartField field) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) ? number
        : value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number) ? number
        : throw new ArgumentException($"{field.Label} needs a number.");

    private static SmartCondition NumberRange(string op, SmartField field, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2) throw new ArgumentException($"{field.Label} needs a range of two numbers.");
        var low = NumberValue(value[0], field);
        var high = NumberValue(value[1], field);
        return new(op, field.Name, Number: Math.Min(low, high), Upper: Math.Max(low, high));
    }

    private static int DaysValue(JsonElement value, SmartField field)
    {
        var days = NumberValue(value, field);
        if (days is < 1 or > MaximumDays || days != Math.Floor(days)) throw new ArgumentException($"{field.Label} needs a whole number of days.");
        return (int)days;
    }

    private static DateTimeOffset DateValue(JsonElement value, SmartField field) =>
        value.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(value.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
        // Some rules look at the day after.
        date < DateOnly.MaxValue
            ? new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : throw new ArgumentException($"{field.Label} needs a date written YYYY-MM-DD.");

    private static SmartCondition DateRange(string op, SmartField field, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2) throw new ArgumentException($"{field.Label} needs two dates.");
        var from = DateValue(value[0], field);
        var to = DateValue(value[1], field);
        return new(op, field.Name, Date: from <= to ? from : to, UpperDate: from <= to ? to : from);
    }

    /// <summary>The playlist ids a rule tree refers to, so they can be read once before evaluating.</summary>
    public static IEnumerable<string> Playlists(SmartCriteria criteria) => criteria switch
    {
        SmartGroup group => group.Items.SelectMany(Playlists),
        SmartCondition { Field: "playlist", Text: { } id } => [id],
        _ => []
    };

    public static IEnumerable<SmartCondition> Conditions(SmartCriteria criteria) => criteria switch
    {
        SmartGroup group => group.Items.SelectMany(Conditions),
        SmartCondition condition => [condition],
        _ => []
    };

    /// <summary>Checks a sort written as Navidrome writes it: one field or several separated by commas, "-" for descending.</summary>
    public static IReadOnlyList<(string Field, bool Descending)> Sort(string? sort, string? order)
    {
        var flip = order?.Trim().ToLowerInvariant() switch
        {
            null or "" or "asc" => false,
            "desc" => true,
            _ => throw new ArgumentException("Order is \"asc\" or \"desc\".")
        };
        if (string.IsNullOrWhiteSpace(sort)) return [("artist", flip), ("album", flip), ("title", flip)];
        var result = new List<(string, bool)>();
        foreach (var part in sort.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var descending = part.StartsWith('-');
            var name = part.TrimStart('+', '-');
            var field = name.Equals("random", StringComparison.OrdinalIgnoreCase) ? "random"
                : Field(name) is { Sortable: true } known ? known.Name : throw new ArgumentException($"Can't sort by \"{name}\".");
            result.Add((field, descending ^ flip));
        }
        if (result.Count is 0 or > 5) throw new ArgumentException("Sort by one to five fields.");
        return result;
    }

    /// <summary>The rules written back in a stable shape with canonical field names, for storing and for editors.</summary>
    public static JsonNode ToJson(SmartCriteria criteria) => criteria switch
    {
        SmartGroup group => new JsonObject { [group.All ? "all" : "any"] = new JsonArray(group.Items.Select(ToJson).ToArray()) },
        SmartCondition condition => new JsonObject { [condition.Operator] = new JsonObject { [condition.Field == "playlist" ? "id" : condition.Field] = Value(condition) } },
        _ => throw new ArgumentException($"Unknown smart rule type {criteria.GetType().Name}.", nameof(criteria))
    };

    private static JsonNode? Value(SmartCondition condition) => condition switch
    {
        { Flag: { } flag } => flag,
        { Days: { } days } => days,
        { Operator: "inTheRange", Number: { } low, Upper: { } high } => new JsonArray(low, high),
        { Operator: "inTheRange", Date: { } from, UpperDate: { } to } => new JsonArray(Day(from), Day(to)),
        { Number: { } number } => number,
        { Date: { } date } => Day(date),
        _ => condition.Text
    };

    private static string Day(DateTimeOffset date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A short sentence for the rules, shown as the playlist's description in apps.</summary>
    public static string Describe(SmartCriteria criteria, Func<string, string?>? playlistName = null)
    {
        var text = Phrase(criteria, playlistName, true);
        return text.Length == 0 ? "Songs chosen by your rules" : char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static string Phrase(SmartCriteria criteria, Func<string, string?>? names, bool top) => criteria switch
    {
        SmartGroup { Items.Count: 1 } group => Phrase(group.Items[0], names, top),
        SmartGroup group => (top ? "" : "(") + string.Join(group.All ? ", and " : ", or ", group.Items.Select(item => Phrase(item, names, false))) + (top ? "" : ")"),
        SmartCondition condition => Phrase(condition, names),
        _ => ""
    };

    private static string Phrase(SmartCondition condition, Func<string, string?>? names)
    {
        if (condition.Field == "playlist")
        {
            var name = names?.Invoke(condition.Text!) is { } known ? $"\"{known}\"" : "another playlist";
            return (condition.Operator == "inPlaylist" ? "in " : "not in ") + name;
        }
        var field = Field(condition.Field)!;
        var label = field.Label.ToLowerInvariant();
        if (field.Type == SmartFieldType.Boolean)
        {
            var yes = condition.Flag == (condition.Operator == "is");
            return field.Name == "loved" ? yes ? "hearted" : "not hearted" : yes ? label : "not " + label;
        }
        if (field.Name == "source" && condition.Text is { } source)
        {
            var place = source.Equals("library", StringComparison.OrdinalIgnoreCase) ? "your library" : source;
            return condition.Operator == "is" ? "from " + place : "not from " + place;
        }
        var number = condition.Number?.ToString("0.##", CultureInfo.InvariantCulture);
        var upper = condition.Upper?.ToString("0.##", CultureInfo.InvariantCulture);
        return condition.Operator switch
        {
            "is" => $"{label} is {Quote(condition, number)}",
            "isNot" => $"{label} isn't {Quote(condition, number)}",
            "contains" => $"{label} contains \"{condition.Text}\"",
            "notContains" => $"{label} doesn't contain \"{condition.Text}\"",
            "startsWith" => $"{label} starts with \"{condition.Text}\"",
            "endsWith" => $"{label} ends with \"{condition.Text}\"",
            "gt" => $"{label} over {number}",
            "lt" => $"{label} under {number}",
            "inTheRange" when condition.Date is { } from => $"{label} between {Day(from)} and {Day(condition.UpperDate!.Value)}",
            "inTheRange" => $"{label} {number}–{upper}",
            "before" => $"{label} before {Day(condition.Date!.Value)}",
            "after" => $"{label} after {Day(condition.Date!.Value)}",
            "inTheLast" => $"{label} in the last {condition.Days} days",
            "notInTheLast" => $"{label} not in the last {condition.Days} days",
            _ => label
        };
    }

    private static string Quote(SmartCondition condition, string? number) => condition.Text is { } text ? $"\"{text}\"" : number ?? "";
}
