using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace allstarr.Services.Common;

internal static class JsonProperties
{
    /// <summary>The first property with one of these ASCII names, in any case, or an undefined value.</summary>
    public static JsonElement Property(this JsonElement value, params ReadOnlySpan<string> names)
    {
        if (value.ValueKind != JsonValueKind.Object) return default;
        foreach (var property in value.EnumerateObject())
            foreach (var name in names)
                if (IsNamed(property, name)) return property.Value;
        return default;
    }

    // Stored descriptions are read by the thousand, and every property asked for its name makes a new string.
    private static bool IsNamed(JsonProperty property, string name)
    {
        var written = JsonMarshal.GetRawUtf8PropertyName(property);
        return written.Contains((byte)'\\') ? property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) : Ascii.EqualsIgnoreCase(written, name);
    }
}
