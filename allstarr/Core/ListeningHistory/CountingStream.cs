using allstarr.Services.Common;

namespace allstarr.Core.ListeningHistory;

/// <summary>
/// Reports every read to <paramref name="counted"/>, which throws once an importer has read more than it allows. The size
/// a zip gives for a file can be wrong, and a line has no size until it ends.
/// </summary>
internal sealed class CountingStream(Stream source, Action<int> counted) : ReadOnlyStream
{
    public override bool CanRead => source.CanRead;

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer) => Report(source.Read(buffer));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Report(await source.ReadAsync(buffer, cancellationToken));

    protected override void Dispose(bool disposing)
    {
        if (disposing) source.Dispose();
        base.Dispose(disposing);
    }

    private int Report(int read)
    {
        counted(read);
        return read;
    }
}
