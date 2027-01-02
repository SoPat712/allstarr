using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace allstarr.Core.ListeningHistory;

/// <summary>
/// Reads the plays of a JSON export one by one, so neither a large file nor a single oversized play is held in memory.
/// The plays are the list the file consists of or, with a field name, the list in that field of its one object.
/// </summary>
internal sealed class JsonRecords(Stream source, string? field = null)
{
    // A page of a Last.fm export holds up to a thousand plays and is the largest record there is.
    public const int MaximumRecordBytes = 8 * 1024 * 1024;
    private const int MaximumHeaderFields = 64;
    private static ReadOnlySpan<byte> ByteOrderMark => [0xEF, 0xBB, 0xBF];

    private readonly Dictionary<string, string?> _header = new(StringComparer.Ordinal);
    private JsonReaderState _state = new(new JsonReaderOptions { MaxDepth = 16 });
    private string? _name;
    private bool _started;
    private bool _inRecords;

    /// <summary>Whether the list of plays was there, even if it was empty.</summary>
    public bool Found { get; private set; }

    /// <summary>A text field of the object that came before its plays; null when there was none.</summary>
    public string? Header(string name) => _header.GetValueOrDefault(name);

    /// <summary>Throws <see cref="JsonException"/> for anything that isn't valid JSON or has a play that is too long.</summary>
    public async IAsyncEnumerable<JsonElement> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var records = new List<JsonElement>();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var length = 0;
        try
        {
            for (var ended = false; !ended;)
            {
                if (length == buffer.Length) buffer = Grow(buffer);
                var read = await source.ReadAsync(buffer.AsMemory(length), cancellationToken);
                length += read;
                ended = read == 0;
                var used = Advance(buffer.AsSpan(0, length), ended, records);
                buffer.AsSpan(used, length - used).CopyTo(buffer);
                length -= used;
                foreach (var record in records) yield return record;
                records.Clear();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static byte[] Grow(byte[] buffer)
    {
        if (buffer.Length >= MaximumRecordBytes) throw new JsonException("A record of the file is too long.");
        var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
        buffer.CopyTo(larger, 0);
        ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        return larger;
    }

    // Takes every whole record out of the bytes read so far and returns how many bytes are done with.
    private int Advance(ReadOnlySpan<byte> bytes, bool ended, List<JsonElement> records)
    {
        var skipped = 0;
        if (!_started)
        {
            if (bytes.Length < ByteOrderMark.Length && !ended) return 0;
            if (bytes.StartsWith(ByteOrderMark)) skipped = ByteOrderMark.Length;
            _started = true;
        }
        var reader = new Utf8JsonReader(bytes[skipped..], ended, _state);
        while (true)
        {
            var before = reader;
            if (!reader.Read()) break;
            if (!_inRecords)
            {
                ReadHeader(ref reader);
                continue;
            }
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                _inRecords = false;
                continue;
            }
            var record = reader;
            if (!record.TrySkip())
            {
                reader = before;
                break;
            }
            records.Add(JsonElement.ParseValue(ref reader));
        }
        _state = reader.CurrentState;
        return skipped + (int)reader.BytesConsumed;
    }

    private void ReadHeader(ref Utf8JsonReader reader)
    {
        if (reader.CurrentDepth == 0 && reader.TokenType is not (JsonTokenType.EndArray or JsonTokenType.EndObject))
        {
            if (reader.TokenType != (field == null ? JsonTokenType.StartArray : JsonTokenType.StartObject))
                throw new JsonException("The file isn't the expected kind of JSON.");
            Found = _inRecords = field == null;
            return;
        }
        if (reader.CurrentDepth != 1) return;
        if (reader.TokenType == JsonTokenType.PropertyName) _name = reader.GetString();
        else if (reader.TokenType == JsonTokenType.StartArray && _name == field) Found = _inRecords = true;
        else if (reader.TokenType == JsonTokenType.String && _header.Count < MaximumHeaderFields) _header[_name!] = reader.GetString();
    }
}
