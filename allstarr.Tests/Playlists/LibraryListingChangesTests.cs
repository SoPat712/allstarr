using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Models.Settings;
using Moq;

namespace allstarr.Tests;

/// <summary>The regular library refresh asks the media server whether anything changed before it lists the library again.</summary>
public sealed class LibraryListingChangesTests
{
    private readonly ManualClock _clock = new();
    private readonly MediaServer _server;
    private readonly Mock<ILibraryIndexService> _index = new();

    public LibraryListingChangesTests() => _server = new MediaServer(_clock);

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task AnUnchangedLibraryIsNotListedAgain(ProtocolKind protocol)
    {
        var scanner = Scanner(protocol);
        var listedAt = _clock.UtcNow;
        var first = await ScanAsync(scanner, protocol);
        Assert.Equal((2, 2, 1), (first.Seen, first.Indexed, first.Pages));
        Assert.Equal(1, _server.Listings);

        _clock.UtcNow += TimeSpan.FromMinutes(15);
        var second = await ScanAsync(scanner, protocol);
        Assert.Equal(1, _server.Listings);
        Assert.Equal((2, 2, 0), (second.Seen, second.Indexed, second.Pages));
        _index.Verify(index => index.KeepListedAsync(It.IsAny<ProtocolExecutionContext>(), "music", listedAt, It.IsAny<CancellationToken>()), Times.Once);

        // Somebody who asks for a refresh gets one, whatever the server says.
        await ScanAsync(scanner, protocol, onlyIfChanged: false);
        Assert.Equal(2, _server.Listings);
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin, "edited")]
    [InlineData(ProtocolKind.Jellyfin, "added")]
    [InlineData(ProtocolKind.Jellyfin, "removed")]
    [InlineData(ProtocolKind.Subsonic, "edited")]
    public async Task AChangedLibraryIsListedAgain(ProtocolKind protocol, string change)
    {
        var scanner = Scanner(protocol);
        await ScanAsync(scanner, protocol);
        _clock.UtcNow += TimeSpan.FromMinutes(15);
        if (change == "removed") _server.Songs.RemoveAt(1);
        else if (change == "added") _server.Songs.Add(_clock.UtcNow);
        else _server.Songs[0] = _clock.UtcNow;
        _clock.UtcNow += TimeSpan.FromMinutes(5);

        await ScanAsync(scanner, protocol);
        Assert.Equal(2, _server.Listings);

        _clock.UtcNow += TimeSpan.FromMinutes(15);
        await ScanAsync(scanner, protocol);
        Assert.Equal(2, _server.Listings);
    }

    [Fact]
    public async Task ASongAddedAndDeletedAgainIsNotKeptByAnEarlierListingOfAsManySongs()
    {
        var scanner = Scanner(ProtocolKind.Jellyfin);
        await ScanAsync(scanner, ProtocolKind.Jellyfin);
        // A listener who sees fewer songs has a listing of their own, which the change makes just as old.
        _server.HiddenFrom = "second";
        await ScanAsync(scanner, ProtocolKind.Jellyfin, principal: "second");
        _clock.UtcNow += TimeSpan.FromMinutes(15);
        _server.Songs.Add(_clock.UtcNow);
        _clock.UtcNow += TimeSpan.FromMinutes(5);
        await ScanAsync(scanner, ProtocolKind.Jellyfin);
        Assert.Equal(3, _server.Listings);

        _server.Songs.RemoveAt(2);
        _clock.UtcNow += TimeSpan.FromMinutes(15);
        await ScanAsync(scanner, ProtocolKind.Jellyfin);
        Assert.Equal(4, _server.Listings);
        await ScanAsync(scanner, ProtocolKind.Jellyfin, principal: "second");
        Assert.Equal(5, _server.Listings);
        _index.Verify(index => index.KeepListedAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("scanning", 2)]
    [InlineData("silent", 2)]
    [InlineData("placeholder", 2)]
    [InlineData("more songs", 2)]
    [InlineData("idle", 1)]
    public async Task ASubsonicListingStandsOnlyWhileTheServersScanIsDone(string server, int listings)
    {
        if (server == "scanning") _server.Scanning = true;
        if (server == "silent") _server.SaysScanState = false;
        if (server == "placeholder") _server.LastModified = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        if (server == "more songs") _server.LastModified = _clock.UtcNow.AddDays(-1);
        var scanner = Scanner(ProtocolKind.Subsonic);
        await ScanAsync(scanner, ProtocolKind.Subsonic);
        if (server == "more songs") _server.Songs.Add(_clock.UtcNow);
        _clock.UtcNow += TimeSpan.FromMinutes(15);
        await ScanAsync(scanner, ProtocolKind.Subsonic);
        Assert.Equal(listings, _server.Listings);
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task ALibraryIsListedOnceADayWhateverItsServerSays(ProtocolKind protocol)
    {
        var scanner = Scanner(protocol);
        await ScanAsync(scanner, protocol);
        _clock.UtcNow += JsonLibraryCatalogScanner.ListAgainAfter;
        await ScanAsync(scanner, protocol);
        Assert.Equal(2, _server.Listings);
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task AServerThatCannotSayGetsItsSongsListedEveryTime(ProtocolKind protocol)
    {
        _server.SaysWhatChanged = false;
        var scanner = Scanner(protocol);
        await ScanAsync(scanner, protocol);
        _clock.UtcNow += TimeSpan.FromMinutes(15);
        await ScanAsync(scanner, protocol);
        Assert.Equal(2, _server.Listings);
    }

    [Fact]
    public async Task ListenersWhoSeeTheSameJellyfinLibraryShareOneListing()
    {
        var scanner = Scanner(ProtocolKind.Jellyfin);
        await ScanAsync(scanner, ProtocolKind.Jellyfin, principal: "first");
        await ScanAsync(scanner, ProtocolKind.Jellyfin, principal: "second");
        Assert.Equal(1, _server.Listings);

        // A listener with fewer songs in view gets a listing of their own.
        _server.HiddenFrom = "third";
        await ScanAsync(scanner, ProtocolKind.Jellyfin, principal: "third");
        Assert.Equal(2, _server.Listings);
    }

    private static Task<LibraryCatalogScanResult> ScanAsync(IBackendLibraryCatalogScanner scanner, ProtocolKind protocol,
        bool onlyIfChanged = true, string principal = "first") =>
        scanner.ScanAsync(new ProtocolExecutionContext(protocol, "primary", principal,
                new AllstarrPrincipal(Guid.CreateVersion7(), protocol.ToString().ToLowerInvariant(), "primary", principal, "Listener", false),
                "listing-changes", DateTimeOffset.UtcNow.AddMinutes(1), default),
            new(null, protocol == ProtocolKind.Subsonic ? Guid.CreateVersion7() : null, OnlyIfChanged: onlyIfChanged), default);

    private IBackendLibraryCatalogScanner Scanner(ProtocolKind protocol)
    {
        if (protocol == ProtocolKind.Jellyfin)
            return new JellyfinLibraryCatalogScanner(new HttpClient(_server), new JellyfinSettings { Url = "https://jellyfin.test", ApiKey = "fixture" },
                _index.Object, _clock);
        var authentication = new Mock<IBackendPlaylistAuthenticationResolver>();
        authentication.Setup(item => item.ResolveAsync(It.IsAny<BackendPlaylistTargetContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendPlaylistAuthentication(new Dictionary<string, string>(), [new("u", "listener")]));
        return new SubsonicLibraryCatalogScanner(new HttpClient(_server), new SubsonicSettings { Url = "https://navidrome.test" },
            authentication.Object, _index.Object, _clock);
    }

    private sealed class ManualClock : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 7, 12, 2, 0, 0, TimeSpan.Zero);
    }

    /// <summary>One music library whose songs are the times they were last saved.</summary>
    private sealed class MediaServer(ManualClock clock) : HttpMessageHandler
    {
        // A media server's clock is its own; the answers carry it.
        private static readonly TimeSpan ClockOffset = TimeSpan.FromHours(-3);
        public List<DateTimeOffset> Songs { get; } = [clock.UtcNow.AddDays(-1), clock.UtcNow.AddDays(-1)];
        public bool SaysWhatChanged { get; set; } = true;
        public string? HiddenFrom { get; set; }
        public bool Scanning { get; set; }
        public bool SaysScanState { get; set; } = true;
        public DateTimeOffset? LastModified { get; set; }
        public int Listings { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            object body = request.RequestUri.AbsolutePath.Split('/')[^1] switch
            {
                "UserViews" => new { Items = new[] { new { Id = "music", CollectionType = "music" } } },
                "Items" => Items(query),
                "getMusicFolders.view" => Envelope(new { status = "ok", musicFolders = new { musicFolder = new[] { new { id = "music" } } } }),
                "getIndexes.view" => SaysWhatChanged
                    ? Envelope(new { status = "ok", indexes = new { lastModified = (LastModified ?? Songs.Max()).ToUnixTimeMilliseconds() } })
                    : Envelope(new { status = "failed", error = new { code = 0 } }),
                "getScanStatus.view" => SaysScanState
                    ? Envelope(new { status = "ok", scanStatus = new { scanning = Scanning, count = Songs.Count } })
                    : Envelope(new { status = "failed", error = new { code = 0 } }),
                _ => Search()
            };
            await Task.CompletedTask;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
            response.Headers.Date = clock.UtcNow + ClockOffset;
            return response;
        }

        private object Items(string query)
        {
            var visible = Songs.Skip(HiddenFrom != null && query.Contains("UserId=" + HiddenFrom, StringComparison.Ordinal) ? 1 : 0).ToArray();
            if (!query.Contains("Limit=1&", StringComparison.Ordinal))
            {
                Listings++;
                return new
                {
                    Items = visible.Select((saved, at) => new { Id = $"song-{at}", Name = $"Song {at}", Path = $"/music/{at}.flac", Artists = new[] { "Artist" }, DateCreated = saved }),
                    TotalRecordCount = visible.Length
                };
            }
            var since = query.Split("MinDateLastSaved=") is [_, var time] && SaysWhatChanged
                ? DateTimeOffset.Parse(time, CultureInfo.InvariantCulture) : DateTimeOffset.MinValue;
            return new { Items = Array.Empty<object>(), TotalRecordCount = visible.Count(saved => saved + ClockOffset >= since) };
        }

        private object Search()
        {
            Listings++;
            return Envelope(new
            {
                status = "ok",
                searchResult3 = new { song = Songs.Select((saved, at) => new { id = $"song-{at}", title = $"Song {at}", artist = "Artist", path = $"{at}.flac", created = saved }) }
            });
        }

        private static Dictionary<string, object> Envelope(object answer) => new() { ["subsonic-response"] = answer };
    }
}
