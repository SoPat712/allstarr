using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using allstarr.Core.Capabilities;
using allstarr.Core.Extensions;
using allstarr.Services.Common;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

/// <summary>Runs the example extension in docs/extensions/hooks.md, which authors are told to copy.</summary>
public sealed class ExtensionHooksGuideTests
{
    [Fact]
    public async Task TheExampleExtensionSearchesReadsAndStreams()
    {
        var guide = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "extensions", "hooks.md"));
        var manifestJson = FirstBlock(guide, "json");
        var manifest = ExtensionSdkV1.ParseManifest(manifestJson);
        var root = Path.Combine(Path.GetTempPath(), "allstarr-hooks-guide", Guid.NewGuid().ToString("N"));
        var origins = manifest.Permissions.Where(item => item.Kind == ExtensionPermissionKind.Network).Select(item => item.Value);
        var sandbox = new ExtensionSandbox(root, manifestJson, FirstBlock(guide, "js"), new Factory(), NullLogger.Instance,
            new ExtensionRuntimePermissionSet(origins.ToHashSet(), new HashSet<string>(), new HashSet<string>()), Path.Combine(root, "runtime"));
        try
        {
            var metadata = new ExtensionMetadataCapabilityAdapter(sandbox, manifest);
            var page = (await metadata.SearchTracksAsync(Context(manifest.Id), new("harbour & lights", new(5, "next-page")))).RequireValue();
            var found = Assert.Single(page.Items);
            Assert.Equal("Harbour Lights", found.Title);
            Assert.Equal("The Example Band", Assert.Single(found.Artists).Name);
            Assert.Equal(TimeSpan.FromSeconds(215), found.Duration);
            Assert.Equal("Evening Ferry", found.AlbumTitle);

            var track = (await metadata.GetTrackAsync(Context(manifest.Id), new(found.Id))).RequireValue();
            Assert.Equal(found.Id, track.Id);

            var streaming = new ExtensionStreamingCapabilityAdapter(sandbox, manifest);
            var lease = (await streaming.GetStreamLeaseAsync(Context(manifest.Id), new(found.Id))).RequireValue();
            Assert.Equal("https://media.example.com/song.flac", lease.ProtectedSourceUri.AbsoluteUri);
            Assert.True(lease.SupportsByteRanges);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static string FirstBlock(string guide, string language) =>
        Regex.Match(guide, $"```{language}\n(.*?)```", RegexOptions.Singleline).Groups[1].Value;

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "allstarr.sln"))) return directory.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static ProviderExecutionContext Context(string provider) => new(
        new ProviderActorContext(ProviderActorKind.User, Guid.CreateVersion7(), new ProviderBackendPrincipal("jellyfin", "fixture", "user")),
        provider, null,
        new ProviderExecutionPolicy(new ProviderQualityPolicy(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
            ProviderExplicitContentPolicy.Allow, true, false, true, [provider]),
        "hooks-guide", "hooks-guide", DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None, "hooks-guide");

    private sealed class Factory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ExampleCatalog());
    }

    /// <summary>The made-up service the example talks to.</summary>
    private sealed class ExampleCatalog : HttpMessageHandler
    {
        private const string Song = """
            {"id":7,"name":"Harbour Lights","seconds":215,"isrc":"ZZEXA2600001","artist":{"id":3,"name":"The Example Band"},
             "album":{"id":5,"name":"Evening Ferry","cover":"https://media.example.com/cover.jpg"}}
            """;

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.PathAndQuery switch
            {
                "/v1/search?q=harbour%20%26%20lights&limit=5&after=next-page" => $$"""{"songs":[{{Song}}],"next":null}""",
                "/v1/songs/7" => Song,
                "/v1/songs/7/file" => """{"token":"file-7","url":"https://media.example.com/song.flac","expires":"2099-01-01T00:00:00Z"}""",
                _ => null
            };
            return new(body == null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
            {
                Content = new StringContent(body ?? "", Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(Send(request, cancellationToken));
    }
}
