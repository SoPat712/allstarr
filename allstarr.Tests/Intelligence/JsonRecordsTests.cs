using System.Text;
using System.Text.Json;
using allstarr.Core.ListeningHistory;

namespace allstarr.Tests;

public sealed class JsonRecordsTests
{
    [Theory]
    [InlineData(null, """[{"song":"Beyoncé","tags":[1,{"x":[2]}]}, 3, "four", []]""")]
    [InlineData("listens", """{"version":"1","other":["skipped"],"listens":[{"song":"Beyoncé","tags":[1,{"x":[2]}]}, 3, "four", []],"after":{"listens":[5]}}""")]
    public async Task EveryRecordIsReadHoweverTheFileArrives(string? field, string json)
    {
        byte[] file = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(json)];
        foreach (var source in new Stream[] { new MemoryStream(file), new OneByteAtATime(file) })
        {
            var records = new JsonRecords(source, field);

            var read = await ReadAsync(records);

            Assert.Equal(["""{"song":"Beyoncé","tags":[1,{"x":[2]}]}""", "3", "\"four\"", "[]"], read);
            Assert.True(records.Found);
            Assert.Equal(field == null ? null : "1", records.Header("version"));
        }
    }

    [Fact]
    public async Task ARecordLargerThanTheFirstReadIsKeptWhole()
    {
        var song = new string('a', 300_000);

        Assert.Equal([$"\"{song}\"", "1"], await ReadAsync(new(new MemoryStream(Encoding.UTF8.GetBytes($"[\"{song}\",1]")))));
    }

    [Theory]
    [InlineData("""{"listens":[1]}""")]
    [InlineData("[1,2")]
    [InlineData("not json")]
    [InlineData("")]
    public async Task AnythingElseIsInvalid(string json) =>
        await Assert.ThrowsAnyAsync<JsonException>(() => ReadAsync(new(new MemoryStream(Encoding.UTF8.GetBytes(json)))));

    [Fact]
    public async Task AnEndlessRecordStopsAtTheLimit()
    {
        var source = new MemoryStream(Encoding.UTF8.GetBytes("[\"" + new string('a', 3 * JsonRecords.MaximumRecordBytes)));

        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(new(source)));

        Assert.InRange(source.Position, 1, 2 * JsonRecords.MaximumRecordBytes);
    }

    [Fact]
    public async Task AnObjectWithoutTheListHasNoRecords()
    {
        var records = new JsonRecords(new MemoryStream("""{"version":"1"}"""u8.ToArray()), "listens");

        Assert.Empty(await ReadAsync(records));
        Assert.False(records.Found);
    }

    private static async Task<List<string>> ReadAsync(JsonRecords records)
    {
        var read = new List<string>();
        await foreach (var record in records.ReadAsync(CancellationToken.None)) read.Add(record.GetRawText());
        return read;
    }

    private sealed class OneByteAtATime(byte[] content) : MemoryStream(content)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..1], cancellationToken);
    }
}
