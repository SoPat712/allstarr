namespace allstarr.Services.Common;

/// <summary>
/// What a stream that is only read forward refuses to do. A stream that can seek, knows its length or ignores a flush
/// overrides that member.
/// </summary>
internal abstract class ReadOnlyStream : Stream
{
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
