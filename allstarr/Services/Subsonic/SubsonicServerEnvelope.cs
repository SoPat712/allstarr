using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace allstarr.Services.Subsonic;

/// <summary>
/// The fields the media server puts on every subsonic-response envelope (OpenSubsonic's <c>openSubsonic</c>,
/// <c>type</c> and <c>serverVersion</c>), learned from its own answers. Answers Allstarr builds itself (merged search
/// results, its own errors and items) carry the same fields, so an app sees one server whichever answer it gets.
/// </summary>
public sealed class SubsonicServerEnvelope(TimeProvider? time = null)
{
    // A media-server upgrade changes its version; the fields are read again from an answer after this long.
    private static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(30);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private volatile Fields? _fields;

    public sealed record Fields(bool? OpenSubsonic, string? Type, string? ServerVersion, DateTimeOffset LearnedAt)
    {
        public bool Any => OpenSubsonic != null || Type != null || ServerVersion != null;
    }

    public Fields? Current => _fields is { Any: true } fields ? fields : null;

    /// <summary>Reads the envelope fields from a media-server answer, unless they were read recently.</summary>
    public void Remember(byte[] body, string? contentType)
    {
        if (body.Length == 0 || _fields is { } known && _time.GetUtcNow() - known.LearnedAt < RefreshAfter) return;
        try
        {
            var fields = LooksLikeJson(body, contentType) ? ReadJson(body) : ReadXml(body);
            if (fields is { Any: true }) _fields = fields;
        }
        catch (Exception exception) when (exception is JsonException or XmlException) { }
    }

    /// <summary>Adds the known fields an envelope lacks; an answer that has them, as relayed ones do, stays as it is.</summary>
    public bool AddTo(JsonObject envelope)
    {
        if (Current is not { } fields) return false;
        var changed = false;
        if (fields.OpenSubsonic is { } open && !envelope.ContainsKey("openSubsonic")) { envelope["openSubsonic"] = open; changed = true; }
        if (fields.Type is { } type && !envelope.ContainsKey("type")) { envelope["type"] = type; changed = true; }
        if (fields.ServerVersion is { } version && !envelope.ContainsKey("serverVersion")) { envelope["serverVersion"] = version; changed = true; }
        return changed;
    }

    public bool AddTo(XElement envelope)
    {
        if (Current is not { } fields) return false;
        var changed = false;
        if (fields.OpenSubsonic is { } open && envelope.Attribute("openSubsonic") == null)
        { envelope.SetAttributeValue("openSubsonic", open ? "true" : "false"); changed = true; }
        if (fields.Type is { } type && envelope.Attribute("type") == null) { envelope.SetAttributeValue("type", type); changed = true; }
        if (fields.ServerVersion is { } version && envelope.Attribute("serverVersion") == null)
        { envelope.SetAttributeValue("serverVersion", version); changed = true; }
        return changed;
    }

    private static bool LooksLikeJson(byte[] body, string? contentType)
    {
        if (contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true) return true;
        foreach (var value in body)
            if (!char.IsWhiteSpace((char)value)) return value == (byte)'{';
        return false;
    }

    // Only the envelope's own values are read; the reading stops at the first nested object, where the payload starts.
    private Fields? ReadJson(byte[] body)
    {
        var reader = new Utf8JsonReader(body);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (!reader.ValueTextEquals("subsonic-response"))
            {
                reader.Read();
                reader.Skip();
                continue;
            }
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            bool? open = null;
            string? type = null, version = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                if (!reader.Read() || reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) break;
                switch (name)
                {
                    case "openSubsonic" when reader.TokenType is JsonTokenType.True or JsonTokenType.False:
                        open = reader.GetBoolean();
                        break;
                    case "type" when reader.TokenType == JsonTokenType.String:
                        type = Bounded(reader.GetString());
                        break;
                    case "serverVersion" when reader.TokenType == JsonTokenType.String:
                        version = Bounded(reader.GetString());
                        break;
                }
            }
            return new(open, type, version, _time.GetUtcNow());
        }
        return null;
    }

    private Fields? ReadXml(byte[] body)
    {
        using var stream = new MemoryStream(body, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "subsonic-response") return null;
        var open = reader.GetAttribute("openSubsonic") is { } value && bool.TryParse(value, out var parsed) ? parsed : (bool?)null;
        return new(open, Bounded(reader.GetAttribute("type")), Bounded(reader.GetAttribute("serverVersion")), _time.GetUtcNow());
    }

    private static string? Bounded(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Length > 100 ? null : value;
}
