using System.Text;

namespace allstarr.Services.Common;

internal static class CsvRecords
{
    /// <summary>
    /// The next RFC 4180 record, or null at the end: quoted fields may hold commas, doubled quotes and line breaks. A blank
    /// line is a record with one empty field. <paramref name="unclosedQuote"/> says the text ended inside a quoted field.
    /// </summary>
    /// <exception cref="InvalidDataException">The record is longer than <paramref name="maximumLength"/> characters.</exception>
    public static string[]? Read(TextReader reader, out bool unclosedQuote, int maximumLength = int.MaxValue)
    {
        unclosedQuote = false;
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var any = false;
        var length = 0;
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
            if (++length > maximumLength) throw new InvalidDataException("A CSV record is too long.");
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
