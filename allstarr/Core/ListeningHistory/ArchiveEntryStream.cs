using allstarr.Services.Common;

namespace allstarr.Core.ListeningHistory;

/// <summary>
/// A file inside an uploaded zip. Every read is reported to <paramref name="unpacked"/>, which throws once the archive
/// has unpacked to more than the importer allows, because the size the zip gives for a file can be wrong.
/// </summary>
internal sealed class ArchiveEntryStream(Stream source, Action<int> unpacked) : ReadOnlyStream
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
        unpacked(read);
        return read;
    }
}
