using System.Net;
using System.Text;
using System.Text.Json;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string FileQuery = "id=native-42&u=listener&t=fixture-hash&s=fixture-salt&v=1.16.1&c=Feishin&f=json";
    private static readonly TimeSpan FileWait = TimeSpan.FromSeconds(20);

    // The rest of the file is held back until the app has its first bytes: a relay that collects the file first never
    // answers here, and with real files it fills the server's memory.
    [Theory]
    [InlineData("/rest/download.view")]
    [InlineData("/rest/getTranscodeStream.view")]
    public async Task NativeSubsonicFile_ReachesTheAppWhileItStillArrives(string path)
    {
        var rest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? range = null, ifRange = null;
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/rest/ping.view") return DownloadAuthentication("Subsonic");
            Assert.Equal(path, request.RequestUri.AbsolutePath);
            range = request.Headers.Range?.ToString();
            ifRange = request.Headers.IfRange?.ToString();
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(new HeldBackFile(rest.Task)) };
            response.Content.Headers.ContentType = new("audio/flac");
            response.Content.Headers.ContentLength = 8;
            response.Content.Headers.ContentRange = new(4, 11, 1000);
            response.Content.Headers.ContentDisposition = new("attachment") { FileName = "native.flac" };
            response.Headers.AcceptRanges.Add("bytes");
            return response;
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path + "?" + FileQuery);
        request.Headers.Range = new(4, 11);
        request.Headers.IfRange = new(new System.Net.Http.Headers.EntityTagHeaderValue("\"file-v1\""));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).WaitAsync(FileWait);
            Assert.Equal(("bytes=4-11", "\"file-v1\""), (range, ifRange));
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal(("audio/flac", 8L, "bytes 4-11/1000", "native.flac"), (response.Content.Headers.ContentType?.MediaType,
                response.Content.Headers.ContentLength, response.Content.Headers.ContentRange?.ToString(),
                response.Content.Headers.ContentDisposition?.FileName));
            await using var body = await response.Content.ReadAsStreamAsync();
            var first = new byte[4];
            await body.ReadExactlyAsync(first).AsTask().WaitAsync(FileWait);
            Assert.False(rest.Task.IsCompleted);
            rest.SetResult();
            var last = new byte[4];
            await body.ReadExactlyAsync(last).AsTask().WaitAsync(FileWait);
            Assert.Equal((byte[])[1, 2, 3, 4, 5, 6, 7, 8], (byte[])[.. first, .. last]);
        }
        finally { rest.TrySetResult(); }
    }

    [Theory]
    [InlineData(404, 70)]
    [InlineData(null, 0)]
    public async Task NativeSubsonicDownload_FailureStaysASubsonicError(int? status, int code)
    {
        const string missing = """{"subsonic-response":{"status":"failed","version":"1.16.1","error":{"code":70,"message":"Data not found"}}}""";
        using var factory = new ProtocolFactory("Subsonic", request => request.RequestUri!.AbsolutePath == "/rest/ping.view"
            ? DownloadAuthentication("Subsonic")
            : status is { } answered ? Json(answered, missing) : throw new HttpRequestException("Connection refused"));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/rest/download.view?" + FileQuery);

        Assert.Equal(status ?? 502, (int)response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var envelope = document.RootElement.GetProperty("subsonic-response");
        Assert.Equal("failed", envelope.GetProperty("status").GetString());
        Assert.Equal(code, envelope.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Theory]
    [InlineData("/rest/stream.view", "stream")]
    [InlineData("/rest/download.view", "download.view")]
    public async Task NativeSubsonicHead_ChecksTheSignInAndDescribesTheFile(string path, string method)
    {
        var accepted = true;
        var asked = new List<string>();
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            var ping = request.RequestUri!.AbsolutePath == "/rest/ping.view";
            if (!ping) asked.Add($"{request.Method} {request.RequestUri.AbsolutePath}");
            var response = !ping ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1000]) }
                : accepted ? DownloadAuthentication("Subsonic")
                : Json(200, """{"subsonic-response":{"status":"failed","version":"1.16.1","error":{"code":40,"message":"Wrong username or password"}}}""");
            if (!ping)
            {
                response.Content.Headers.ContentType = new("audio/flac");
                response.Headers.AcceptRanges.Add("bytes");
            }
            // A server's answer to HEAD keeps the headers and has no body.
            if (request.Method == HttpMethod.Head)
            {
                var described = new ByteArrayContent([]);
                foreach (var header in response.Content.Headers) described.Headers.TryAddWithoutValidation(header.Key, header.Value);
                described.Headers.ContentLength = response.Content.Headers.ContentLength;
                response.Content = described;
            }
            return response;
        });
        using var client = factory.CreateClient();

        using var described = await client.SendAsync(new(HttpMethod.Head, path + "?" + FileQuery));
        Assert.Equal(HttpStatusCode.OK, described.StatusCode);
        Assert.Equal(("audio/flac", 1000L), (described.Content.Headers.ContentType?.MediaType, described.Content.Headers.ContentLength));
        Assert.Equal("bytes", Assert.Single(described.Headers.AcceptRanges));
        Assert.Empty(await described.Content.ReadAsByteArrayAsync());
        Assert.Equal($"HEAD /rest/{method}", Assert.Single(asked));

        accepted = false;
        using var refused = await client.SendAsync(new(HttpMethod.Head, path + "?" + FileQuery.Replace("fixture-hash", "wrong-hash")));
        Assert.Equal("application/json", refused.Content.Headers.ContentType?.MediaType);
        Assert.Single(asked);
    }

    [Theory]
    [InlineData("Subsonic", "/rest/stream.view?" + FileQuery)]
    [InlineData("Subsonic", "/rest/download.view?" + FileQuery)]
    [InlineData("Jellyfin", "/Audio/native-42/stream?static=true&api_key=fixture-key")]
    public async Task NativeFile_ARangePastTheEndNamesTheFileSize(string backend, string path)
    {
        using var factory = new ProtocolFactory(backend, request =>
        {
            if (request.RequestUri!.AbsolutePath is "/Users/Me" or "/rest/ping.view") return DownloadAuthentication(backend);
            if (IsItemLookup(request, "native-42")) return ItemLookup("{\"Id\":\"native-42\",\"Type\":\"Audio\"}");
            var response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
            { Content = new StringContent("invalid range: failed to overlap", Encoding.UTF8, "text/plain") };
            response.Content.Headers.ContentRange = new(1000);
            return response;
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Range = new(5000, null);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
        Assert.Equal("bytes */1000", response.Content.Headers.ContentRange?.ToString());
    }

    private sealed class HeldBackFile(Task rest) : Stream
    {
        private int position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (position >= 4) await rest.WaitAsync(cancellationToken);
            var count = Math.Min(4, Math.Min(buffer.Length, 8 - position));
            for (var index = 0; index < count; index++) buffer.Span[index] = (byte)++position;
            return count;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, default).GetAwaiter().GetResult();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
