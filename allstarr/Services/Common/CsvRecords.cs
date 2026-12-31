using System.Text;

namespace allstarr.Services.Common;

internal static class CsvRecords
{
    /// <summary>
    /// The next RFC 4180 record, or null at the end: quoted fields may hold commas, doubled quotes and line breaks. A blank
    /// line is a record with one empty field. <paramref name="unclosedQuote"/> says the text ended inside a quoted field.
    /// </summary>
    public static string[]? Read(TextReader reader, out bool unclosedQuote)
    {
        unclosedQuote = false;
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var any = false;
        while (true)
        {
            var next = reader.Read();
            if (next < 0)
            {
                if (!any) return null;
                unclosedQuote = quoted;
                fields.Add(field.ToString());
                return fields.ToArray();
            }
            any = true;
            var character = (char)next;
            if (quoted)
            {
                if (character != '"') { field.Append(character); continue; }
                if (reader.Peek() == '"') { reader.Read(); field.Append('"'); continue; }
                quoted = false;
                continue;
            }
            switch (character)
            {
                case '"' when field.Length == 0:
                    quoted = true;
                    break;
                case ',':
                    fields.Add(field.ToString());
                    field.Clear();
                    break;
                case '\r':
                    if (reader.Peek() == '\n') reader.Read();
                    fields.Add(field.ToString());
                    return fields.ToArray();
                case '\n':
                    fields.Add(field.ToString());
                    return fields.ToArray();
                default:
                    field.Append(character);
                    break;
            }
        }
    }
}
