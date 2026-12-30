using System.Net;
using System.Net.Http.Headers;

namespace allstarr.Providers.Extensions;

/// <summary>
/// One file read range by range, for extensions that ask for it with <c>chunked</c>: some media servers slow down or
/// refuse a request for a whole song. A range that breaks off is asked for again from the byte it stopped at.
/// </summary>
internal sealed class ExtensionRangedDownload : Stream
{
    private const int Attempts = 3;
    private static readonly TimeSpan Stalled = TimeSpan.FromSeconds(15);
    private readonly long rangeSize;
    private readonly Func<RangeHeaderValue, EntityTagHeaderValue?, HttpResponseMessage> request;
    private readonly EntityTagHeaderValue? entityTag;
    private HttpResponseMessage? response;
    private Stream? body;
    private long position;
    private long rangeEnd;

    public ExtensionRangedDownload(HttpResponseMessage first, long rangeSize,
        Func<RangeHeaderValue, EntityTagHeaderValue?, HttpResponseMessage> request)
    {
        this.rangeSize = rangeSize;
        this.request = request;
        entityTag = first.Headers.ETag is { IsWeak: false } strong ? strong : null;
        TotalLength = first.Content.Headers.ContentRange?.Length ??
            throw new InvalidDataException("The first range did not say how long the file is.");
        Accept(first);
    }

    public long TotalLength { get; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; position < TotalLength; attempt++)
        {
            try
            {
                if (body == null || position > rangeEnd)
                {
                    EndRange();
                    Accept(request(new(position, Math.Min(position + rangeSize, TotalLength) - 1), entityTag));
                }
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                reading.CancelAfter(Stalled);
                var count = await body!.ReadAsync(buffer, reading.Token);
                if (count == 0) throw new IOException("A range ended before its last byte.");
                position += count;
                return count;
            }
            catch (Exception error) when (attempt < Attempts && !cancellationToken.IsCancellationRequested && MayPass(error))
            {
                EndRange();
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
            }
        }
        return 0;
    }

    private static bool MayPass(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } =>
            status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError,
        _ => error is IOException or HttpRequestException or OperationCanceledException
    };

    private void Accept(HttpResponseMessage answer)
    {
        response = answer;
        answer.EnsureSuccessStatusCode();
        var range = answer.Content.Headers.ContentRange;
        if (answer.StatusCode != HttpStatusCode.PartialContent || range?.From != position || range.To is not { } last ||
            range.Length != TotalLength)
            throw new InvalidDataException("The answer was not the range that was asked for.");
        rangeEnd = last;
        body = answer.Content.ReadAsStream();
    }

    private void EndRange()
    {
        response?.Dispose();
        response = null;
        body = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) EndRange();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => TotalLength;
    public override long Position { get => position; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
