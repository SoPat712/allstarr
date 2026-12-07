using System.Text;
using System.Text.Json;
using allstarr.Core.ClientApiV2;
using Microsoft.AspNetCore.Http;

namespace allstarr.Tests;

public sealed class V2SearchStreamLineTests
{
    [Fact]
    public async Task ASnapshotLineIsWrittenWholeEvenWhenItsWriteIsCancelledPartWay()
    {
        // A large snapshot, and a body that cancels the write as soon as the first bytes arrive, as a deadline firing
        // during a write would. Whatever reached the app must be whole lines only.
        using var cancel = new CancellationTokenSource();
        var body = new CancellingBody(cancel);
        var http = new DefaultHttpContext();
        http.Response.Body = body;
        var value = new { revision = 1, done = true, items = Enumerable.Range(0, 2000).Select(index => new { id = $"trk_{index}", name = new string('x', 40) }).ToArray() };

        try { await V2SearchStream.WriteResponseAsync(http, value, cancel.Token); }
        catch (OperationCanceledException) { }

        var text = Encoding.UTF8.GetString(body.Written.ToArray());
        Assert.True(text.Length > 64 * 1024, "The snapshot was meant to be larger than one write buffer.");
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var line = Assert.Single(lines);
        using var parsed = JsonDocument.Parse(line);
        Assert.Equal(2000, parsed.RootElement.GetProperty("items").GetArrayLength());
    }

    // Cancels the token on the first write and refuses every write after that, as a cancelled response does.
    private sealed class CancellingBody(CancellationTokenSource cancel) : Stream
    {
        public MemoryStream Written { get; } = new();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Written.Length;
        public override long Position { get => Written.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) =>
            WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            Written.Write(buffer.Span);
            cancel.Cancel();
            return ValueTask.CompletedTask;
        }
    }
}
