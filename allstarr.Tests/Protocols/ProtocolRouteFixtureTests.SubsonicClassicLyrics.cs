using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using allstarr.Providers.Contracts;
using allstarr.Core.Protocols;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Theory]
    [InlineData("json", false)]
    [InlineData("xml", false)]
    [InlineData("json", true)]
    [InlineData("xml", true)]
    public async Task SubsonicClassicLyricsFindAServiceSongsWordsByArtistAndTitle(string format, bool backendHasWords)
    {
        // getLyrics names a song by artist and title; the media server knows only its own library, so a service song
        // came back without words although getLyricsBySongId had them.
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Lyrics)).Returns(["lrclib"]);
        gateway.Setup(item => item.GetLyricsAsync(It.IsAny<ProtocolExecutionContext>(), "lrclib", It.IsAny<string>(),
                It.IsAny<ProviderLyricsFormat?>(), "Get Lucky", It.IsAny<IReadOnlyList<string>?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>()))
            .ReturnsAsync(new ProviderLyricsResult(ProviderLyricsAvailabilityState.Available, "lrclib", ProviderLyricsFormat.LineTimed,
                "[00:01.00]Like the legend of the phoenix\n[00:04.00]All ends with beginnings"));
        var words = backendHasWords ? "Library words" : "";
        var native = format == "json"
            ? """{"subsonic-response":{"status":"ok","version":"1.16.1","lyrics":LYRICS}}""".Replace("LYRICS", backendHasWords
                ? JsonSerializer.Serialize(new { artist = "Daft Punk", title = "Get Lucky", value = words }) : "{}", StringComparison.Ordinal)
            : """<subsonic-response xmlns="http://subsonic.org/restapi" status="ok" version="1.16.1">LYRICS</subsonic-response>""".Replace("LYRICS", backendHasWords
                ? $"<lyrics artist=\"Daft Punk\" title=\"Get Lucky\">{words}</lyrics>" : "<lyrics />", StringComparison.Ordinal);
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("ping", StringComparison.Ordinal)) return Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
            if (path.Contains("getLyrics", StringComparison.Ordinal))
            {
                Assert.Equal("Get Lucky", QueryHelpers.ParseQuery(request.RequestUri.Query)["title"]);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(native, Encoding.UTF8, format == "json" ? "application/json" : "application/xml")
                };
            }
            throw new InvalidOperationException("Unexpected fixture backend request");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync($"/rest/getLyrics.view?artist=Daft%20Punk&title=Get%20Lucky&u=listener&p=fixture&v=1.16.1&c=fixture&f={format}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        if (backendHasWords)
        {
            // The library's own words are answered unchanged, and no other source is asked.
            Assert.Equal(native, body);
            gateway.Verify(item => item.GetLyricsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<ProviderLyricsFormat?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>()), Times.Never);
            return;
        }
        string artist, title, value;
        if (format == "json")
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement.GetProperty("subsonic-response");
            Assert.Equal("ok", root.GetProperty("status").GetString());
            var lyrics = root.GetProperty("lyrics");
            (artist, title, value) = (lyrics.GetProperty("artist").GetString()!, lyrics.GetProperty("title").GetString()!, lyrics.GetProperty("value").GetString()!);
        }
        else
        {
            var lyrics = XDocument.Parse(body).Root!.Elements().Single(element => element.Name.LocalName == "lyrics");
            (artist, title, value) = (lyrics.Attribute("artist")!.Value, lyrics.Attribute("title")!.Value, lyrics.Value);
        }
        Assert.Equal(("Daft Punk", "Get Lucky"), (artist, title));
        Assert.Equal("Like the legend of the phoenix\nAll ends with beginnings", value);
    }
}
