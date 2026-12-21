using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using SkiaSharp;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // An invented NetEase picture key and id; QQ Music's hit names no album, so it has no cover.
    private const string ServiceLyricsCoverKey = "AbCdEfGhIjKlMnOpQrStUv==", ServiceLyricsCoverId = "109951100000000001";

    [Fact]
    public async Task ClientApi_ServiceLyricsResultsCarryTheServiceCoverOnBothAnswers()
    {
        var outbound = new ConcurrentQueue<Uri>();
        var image = ServiceLyricsCoverImage();
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(),
            It.IsAny<int>(), It.IsAny<string?>())).ReturnsAsync(new SearchResult());
        gateway.Setup(item => item.SearchPlayableSongsWithinAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(),
            It.IsAny<TimeSpan>())).ReturnsAsync(Array.Empty<Song>());
        using var factory = ClientApiFactory(request =>
        {
            outbound.Enqueue(request.RequestUri!);
            return request.RequestUri!.Host switch
            {
                "music.163.com" => Json(200, $$$"""
                    {"result":{"songs":[{"name":"Walk","ar":[{"name":"Example Artist"}],
                      "al":{"name":"Example Album","picUrl":"http://p3.music.126.net/{{{ServiceLyricsCoverKey}}}/{{{ServiceLyricsCoverId}}}.jpg"},
                      "lyrics":["<b>something in the way that you walk</b>"]}]}}
                    """),
                "c.y.qq.com" => Json(200, """
                    {"data":{"lyric":{"list":[{"songname":"Dreamstate","singer":[{"name":"Invented Band"}],
                      "content":"Dreamstate\\n Something in the way that you walk and talk"}]}}}
                    """),
                "p1.music.126.net" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(image) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }
                },
                _ => request.RequestUri.AbsolutePath == "/Users/Me"
                    ? Json(200, """{"Id":"listener","Policy":{"IsAdministrator":false}}""")
                    : Json(200, """{"Items":[],"TotalRecordCount":0}""")
            };
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        const string path = "/allstarr/v1/search/lyrics/services?q=something%20in%20the%20way%20that%20you%20walk";

        string? coverUrl = null;
        foreach (var resolve in new[] { false, true })
        {
            using var response = await client.GetAsync(resolve ? path : path + "&resolve=false");
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, body);
            using var json = JsonDocument.Parse(body);
            Assert.Equal(resolve, json.RootElement.GetProperty("resolved").GetBoolean());
            var results = json.RootElement.GetProperty("results").EnumerateArray().ToDictionary(item => item.GetProperty("title").GetString()!);
            Assert.Equal(["Dreamstate", "Walk"], results.Keys.Order());
            var url = results["Walk"].GetProperty("artwork").GetProperty("url").GetString()!;
            Assert.StartsWith("/allstarr/v1/search/lyrics/services/art/", url);
            Assert.DoesNotContain("126.net", url);
            Assert.True(coverUrl == null || coverUrl == url, "Both answers name the same cover.");
            coverUrl = url;
            Assert.Equal(JsonValueKind.Null, results["Dreamstate"].GetProperty("artwork").ValueKind);
        }

        using (var art = await client.GetAsync(coverUrl + "?w=300"))
        {
            Assert.Equal(HttpStatusCode.OK, art.StatusCode);
            Assert.Equal("image/png", art.Content.Headers.ContentType?.MediaType);
            Assert.NotEmpty(await art.Content.ReadAsByteArrayAsync());
            Assert.NotNull(art.Headers.ETag);
        }
        // Allstarr builds the service's address from the picture id; the hit's own address is never fetched.
        var fetched = Assert.Single(outbound, uri => uri.Host.EndsWith(".music.126.net", StringComparison.Ordinal));
        Assert.Equal($"https://p1.music.126.net/{ServiceLyricsCoverKey}/{ServiceLyricsCoverId}.jpg?param=800y800", fetched.AbsoluteUri);

        using var invalid = await client.GetAsync("/allstarr/v1/search/lyrics/services/art/" + Convert.ToBase64String("qqlyrics\n../x"u8.ToArray()).TrimEnd('='));
        Assert.Equal(HttpStatusCode.NotFound, invalid.StatusCode);
        using var anonymous = await factory.CreateClient().GetAsync(coverUrl);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    private static byte[] ServiceLyricsCoverImage()
    {
        using var bitmap = new SKBitmap(64, 64);
        bitmap.Erase(SKColors.SteelBlue);
        using var picture = SKImage.FromBitmap(bitmap);
        using var encoded = picture.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }
}
