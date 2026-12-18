using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using allstarr.Services.Subsonic;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace allstarr.Filters;

/// <summary>
/// Gives every subsonic-response envelope the media server's <c>openSubsonic</c>, <c>type</c> and <c>serverVersion</c>
/// when the answer lacks them: answers Allstarr builds itself, merged search results included. Relayed answers already
/// carry them and pass unchanged. Runs last, after every filter that rewrites the answer.
/// </summary>
public sealed class SubsonicEnvelopeResultFilter(SubsonicServerEnvelope envelope, IOptions<JsonOptions>? json = null) : IResultFilter, IOrderedFilter
{
    private const string EnvelopeName = "subsonic-response";

    public int Order => int.MaxValue;

    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (envelope.Current == null) return;
        try
        {
            switch (context.Result)
            {
                case JsonResult result:
                    var root = result.Value as JsonNode ?? JsonSerializer.SerializeToNode(result.Value,
                        result.SerializerSettings as JsonSerializerOptions ?? json?.Value.JsonSerializerOptions);
                    if (root?[EnvelopeName] is JsonObject target && envelope.AddTo(target)) result.Value = root;
                    break;
                case ContentResult { Content.Length: > 0 } result:
                    var type = result.ContentType?.Split(';')[0].Trim();
                    if (type is "application/json" or "text/json") result.Content = AddToJson(result.Content!) ?? result.Content;
                    else if (type is "application/xml" or "text/xml") result.Content = AddToXml(result.Content!) ?? result.Content;
                    break;
            }
        }
        catch (Exception exception) when (exception is JsonException or XmlException or NotSupportedException)
        {
            // An answer that cannot be read is sent as it is.
        }
    }

    public void OnResultExecuted(ResultExecutedContext context) { }

    // The envelope's own fields are added at its start; the rest of the text, item ids and number formats included,
    // stays exactly as it was.
    internal string? AddToJson(string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (!reader.ValueTextEquals(EnvelopeName))
            {
                reader.Read();
                reader.Skip();
                continue;
            }
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            var start = (int)reader.BytesConsumed;
            var present = new JsonObject();
            var empty = true;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                empty = false;
                present[reader.GetString()!] = null;
                reader.Read();
                reader.Skip();
            }
            if (!envelope.AddTo(present)) return null;
            var added = string.Join(",", present.Where(item => item.Value != null)
                .Select(item => JsonSerializer.Serialize(item.Key) + ":" + item.Value!.ToJsonString()));
            var at = Encoding.UTF8.GetCharCount(bytes, 0, start);
            return content.Insert(at, empty ? added : added + ",");
        }
        return null;
    }

    internal string? AddToXml(string content)
    {
        XElement root;
        using (var reader = XmlReader.Create(new StringReader(content), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
        {
            if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != EnvelopeName) return null;
            // Only the names matter here: which of the fields the envelope already has.
            root = new XElement(EnvelopeName);
            for (var more = reader.MoveToFirstAttribute(); more; more = reader.MoveToNextAttribute())
                if (reader.Prefix.Length == 0 && reader.LocalName != "xmlns") root.SetAttributeValue(reader.LocalName, reader.Value);
        }
        var before = root.Attributes().Select(item => item.Name).ToHashSet();
        if (!envelope.AddTo(root)) return null;
        var added = string.Concat(root.Attributes().Where(item => !before.Contains(item.Name)).Select(item => " " + item));
        var open = content.IndexOf("<" + EnvelopeName, StringComparison.Ordinal);
        if (open < 0) return null;
        // The start tag ends at the first '>' outside an attribute value.
        char? quote = null;
        for (var index = open + EnvelopeName.Length + 1; index < content.Length; index++)
        {
            var character = content[index];
            if (quote != null) { if (character == quote) quote = null; continue; }
            if (character is '"' or '\'') { quote = character; continue; }
            if (character != '>') continue;
            return content.Insert(index > 0 && content[index - 1] == '/' ? index - 1 : index, added);
        }
        return null;
    }
}
