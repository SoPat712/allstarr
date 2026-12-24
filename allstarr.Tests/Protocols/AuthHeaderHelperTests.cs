using allstarr.Core.Identity;
using Microsoft.AspNetCore.Http;

namespace allstarr.Tests;

public class AuthHeaderHelperTests
{
    [Fact]
    public void ForwardAuthHeaders_ShouldPreferModernAuthorization()
    {
        var headers = new HeaderDictionary
        {
            ["X-Emby-Authorization"] = "MediaBrowser Token=\"abc\"",
            ["Authorization"] = "Bearer xyz"
        };

        using var request = new HttpRequestMessage();
        var forwarded = AuthHeaderHelper.ForwardAuthHeaders(headers, request);

        Assert.True(forwarded);
        Assert.True(request.Headers.TryGetValues("Authorization", out var values));
        // The Authorization header's token wins, sent in the form the media server reads.
        Assert.Equal("MediaBrowser Token=\"xyz\"", Assert.Single(values));
        Assert.False(request.Headers.Contains("X-Emby-Authorization"));
    }

    [Fact]
    public void BuildForwardedAuthorization_ShouldPreferModernAuthorization()
    {
        var headers = new HeaderDictionary
        {
            ["Authorization"] = "MediaBrowser DeviceId=\"modern\", Token=\"new\"",
            ["X-Emby-Authorization"] = "MediaBrowser DeviceId=\"legacy\", Token=\"old\""
        };

        Assert.Equal(
            "MediaBrowser DeviceId=\"modern\", Token=\"new\"",
            AuthHeaderHelper.BuildForwardedAuthorization(headers));
        Assert.Equal("modern", AuthHeaderHelper.ExtractDeviceId(headers));
    }

    [Fact]
    public void BuildForwardedAuthorization_ShouldNormalizeLegacyAuthorization()
    {
        var headers = new HeaderDictionary
        {
            ["X-Emby-Authorization"] =
                "MediaBrowser DeviceId=\"legacy-device\", Token=\"legacy-token\""
        };

        Assert.Equal(
            "MediaBrowser DeviceId=\"legacy-device\", Token=\"legacy-token\"",
            AuthHeaderHelper.BuildForwardedAuthorization(headers));
    }

    [Fact]
    public void ForwardAuthHeaders_ShouldPreserveMediaBrowserAuthorization()
    {
        var headers = new HeaderDictionary
        {
            ["Authorization"] = "MediaBrowser Client=\"Feishin\", Token=\"abc\""
        };

        using var request = new HttpRequestMessage();
        var forwarded = AuthHeaderHelper.ForwardAuthHeaders(headers, request);

        Assert.True(forwarded);
        Assert.True(request.Headers.TryGetValues("Authorization", out var values));
        Assert.Contains("MediaBrowser Client=\"Feishin\", Token=\"abc\"", values);
        Assert.False(request.Headers.Contains("X-Emby-Authorization"));
        Assert.False(request.Headers.Contains("X-Emby-Token"));
    }

    [Fact]
    public void ExtractToken_ShouldReadMediaBrowserAuthorizationUsedByNativePlayers()
    {
        var headers = new HeaderDictionary
        {
            ["Authorization"] = "MediaBrowser Client=\"Finer\", Device=\"iPhone\", Token=\"player-token\""
        };

        Assert.Equal("player-token", AuthHeaderHelper.ExtractToken(headers));
    }

    [Fact]
    public void ForwardAuthHeaders_WithoutClientHeaders_AddsNothing()
    {
        using var request = new HttpRequestMessage();
        Assert.False(AuthHeaderHelper.ForwardAuthHeaders(null, request));
        Assert.False(AuthHeaderHelper.ForwardAuthHeaders(new HeaderDictionary(), request));
        Assert.Empty(request.Headers);
    }

    [Fact]
    public void ForwardAuthHeaders_ShouldUpgradeXEmbyToken()
    {
        var headers = new HeaderDictionary
        {
            ["X-Emby-Token"] = "abc"
        };

        using var request = new HttpRequestMessage();
        var forwarded = AuthHeaderHelper.ForwardAuthHeaders(headers, request);

        Assert.True(forwarded);
        Assert.True(request.Headers.TryGetValues("Authorization", out var values));
        Assert.Contains(values, value => value.Contains("Token=\"abc\"", StringComparison.Ordinal));
        Assert.False(request.Headers.Contains("X-Emby-Token"));
    }

    [Fact]
    public void BuildForwardedAuthorization_ShouldUpgradeTokenWithCallerDeviceId()
    {
        var headers = new HeaderDictionary
        {
            ["X-Emby-Token"] = "abc"
        };

        var authorization = AuthHeaderHelper.BuildForwardedAuthorization(headers, "client-device");

        Assert.NotNull(authorization);
        Assert.StartsWith("MediaBrowser ", authorization, StringComparison.Ordinal);
        Assert.Contains("DeviceId=\"client-device\"", authorization, StringComparison.Ordinal);
        Assert.Contains($"Version=\"{allstarr.AppVersion.Version}\"", authorization, StringComparison.Ordinal);
        Assert.Contains("Token=\"abc\"", authorization, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("X-Emby-Authorization")]
    public void Forwarded_authorization_rewrites_the_Emby_scheme_to_MediaBrowser(string header)
    {
        var headers = new HeaderDictionary
        {
            [header] = "Emby Client=\"Old Player\", DeviceId=\"device-1\", Token=\"abc\""
        };

        Assert.Equal(
            "MediaBrowser Client=\"Old Player\", DeviceId=\"device-1\", Token=\"abc\"",
            AuthHeaderHelper.BuildForwardedAuthorization(headers));
        Assert.Equal("device-1", AuthHeaderHelper.ExtractDeviceId(headers));
        Assert.Equal("Old Player", AuthHeaderHelper.ExtractClientName(headers));
    }

    [Fact]
    public void MediaBrowser_token_header_is_honoured_like_the_Emby_token_header()
    {
        var headers = new HeaderDictionary
        {
            ["X-MediaBrowser-Token"] = "abc"
        };

        Assert.True(AuthHeaderHelper.HasAuthentication(headers));
        Assert.Equal("abc", AuthHeaderHelper.ExtractToken(headers));
        using var request = new HttpRequestMessage();
        Assert.True(AuthHeaderHelper.ForwardAuthHeaders(headers, request));
        Assert.True(request.Headers.TryGetValues("Authorization", out var values));
        Assert.Contains(values, value =>
            value.StartsWith("MediaBrowser ", StringComparison.Ordinal) &&
            value.Contains("Token=\"abc\"", StringComparison.Ordinal));
        Assert.False(request.Headers.Contains("X-MediaBrowser-Token"));
    }

    [Fact]
    public void Token_upgrade_keeps_the_client_name_the_session_reported()
    {
        var headers = new HeaderDictionary { ["X-Emby-Token"] = "abc" };

        var authorization = AuthHeaderHelper.BuildForwardedAuthorization(headers, "device-1", "Player", "Phone", "2.0");

        Assert.Equal(
            "MediaBrowser Client=\"Player\", Device=\"Phone\", DeviceId=\"device-1\", Version=\"2.0\", Token=\"abc\"",
            authorization);
    }

    [Fact]
    public void ForwardAuthHeaders_ShouldForwardStandardAuthorization()
    {
        var headers = new HeaderDictionary
        {
            ["Authorization"] = "Bearer xyz"
        };

        using var request = new HttpRequestMessage();
        var forwarded = AuthHeaderHelper.ForwardAuthHeaders(headers, request);

        Assert.True(forwarded);
        // The media server reads no Bearer token, so it gets the same token in its own form.
        Assert.Equal("MediaBrowser Token=\"xyz\"", Assert.Single(request.Headers.GetValues("Authorization")));
    }

    [Theory]
    [InlineData("Bearer abc.DEF-123_x", "MediaBrowser Token=\"abc.DEF-123_x\"")]
    [InlineData("bearer abc", "MediaBrowser Token=\"abc\"")]
    [InlineData("Bearer a\"b", "Bearer a\"b")]
    [InlineData("Bearer ", "Bearer ")]
    public void Forwarded_authorization_sends_a_Bearer_token_in_the_media_server_form(string header, string expected)
    {
        Assert.Equal(expected, AuthHeaderHelper.BuildForwardedAuthorization(new HeaderDictionary { ["Authorization"] = header }));
    }

    [Fact]
    public void Token_only_requests_have_one_device_per_token()
    {
        // An app that signs every request with only its token, as client API apps do with Bearer, is one device: its
        // stream and its later read of that stream's status agree, whichever token header it used.
        static string? Device(string name, string value)
        {
            var context = new DefaultHttpContext();
            context.Request.Headers[name] = value;
            return AuthHeaderHelper.ExtractDeviceId(context.Request);
        }
        var bearer = Device("Authorization", "Bearer abc");
        Assert.StartsWith("token-", bearer);
        Assert.DoesNotContain("abc", bearer);
        Assert.Equal(bearer, Device("Authorization", "MediaBrowser Token=\"abc\""));
        Assert.Equal(bearer, Device("X-Emby-Token", "abc"));
        var query = new DefaultHttpContext();
        query.Request.QueryString = new("?api_key=abc");
        Assert.Equal(bearer, AuthHeaderHelper.ExtractDeviceId(query.Request));
        Assert.NotEqual(bearer, Device("Authorization", "Bearer other"));
        // A device the app names itself still wins.
        Assert.Equal("phone", Device("Authorization", "MediaBrowser DeviceId=\"phone\", Token=\"abc\""));
    }

    [Fact]
    public void ExtractDeviceIdAndClientName_ShouldParseMediaBrowserHeader()
    {
        var headers = new HeaderDictionary
        {
            ["X-Emby-Authorization"] =
                "MediaBrowser Client=\"Feishin\", Device=\"Desktop\", DeviceId=\"dev-123\", Version=\"1.0\", UserId=\"user-7\", Token=\"abc\""
        };

        Assert.Equal("dev-123", AuthHeaderHelper.ExtractDeviceId(headers));
        Assert.Equal("Feishin", AuthHeaderHelper.ExtractClientName(headers));
        Assert.Equal("user-7", AuthHeaderHelper.ExtractUserId(headers));
    }

    [Fact]
    public void CreateAuthHeader_ShouldBuildMediaBrowserString()
    {
        var header = AuthHeaderHelper.CreateAuthHeader(
            token: "abc",
            client: "Feishin",
            device: "Desktop",
            deviceId: "dev-123",
            version: "1.0");

        Assert.Contains("MediaBrowser", header);
        Assert.Contains("Client=\"Feishin\"", header);
        Assert.Contains("Device=\"Desktop\"", header);
        Assert.Contains("DeviceId=\"dev-123\"", header);
        Assert.Contains("Version=\"1.0\"", header);
        Assert.Contains("Token=\"abc\"", header);
    }

    [Theory]
    [InlineData("MediaBrowser Client=\"App\", DeviceId=\"d\"", "separate", "MediaBrowser Client=\"App\", DeviceId=\"d\", Token=\"separate\"")]
    [InlineData("Emby Client=\"App\"", "separate", "MediaBrowser Client=\"App\", Token=\"separate\"")]
    [InlineData("MediaBrowser Client=\"App\", Token=\"own\"", "separate", "MediaBrowser Client=\"App\", Token=\"own\"")]
    [InlineData("MediaBrowser Client=\"App\"", "bad\" quote", "MediaBrowser Client=\"App\"")]
    public void A_token_in_its_own_header_joins_an_app_description_without_one(string authorization, string token, string expected)
    {
        var headers = new HeaderDictionary { ["Authorization"] = authorization, ["X-Emby-Token"] = token };

        Assert.Equal(expected, AuthHeaderHelper.BuildForwardedAuthorization(headers));
    }
}
