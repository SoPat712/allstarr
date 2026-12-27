using System.Reflection;
using System.Text.RegularExpressions;
using allstarr.Controllers;
using allstarr.Filters;
using allstarr.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace allstarr.Tests;

/// <summary>
/// Every dashboard address is either open to listeners, who see only what is theirs, or named here as an administrator's.
/// A new one fails this test until somebody decides.
/// </summary>
public sealed class ListenerAccessTests
{
    // Areas that are an administrator's as a whole, apart from the addresses marked for listeners.
    private static readonly HashSet<string> AdministratorAreas =
    [
        "access", "album-links", "apple-download", "applemusic", "artist-links", "artistgrid", "auth", "cache", "challenge-solver", "config", "diagnostics",
        "downloads", "extensions", "health", "library", "media-probe", "migrations", "new-version", "onboarding",
        "playlist-readiness", "problem-reports", "provider-diagnostics", "provider-favorite-links", "providers",
        "similar-sources", "storage", "support-bundle"
    ];

    private static readonly HashSet<string> AdministratorAddresses =
    [
        "GET audiomuse/connection",
        "GET library-promotions/folders",
        "GET library-promotions/kept",
        "GET library-promotions/profiles/household",
        "GET library-promotions/requests/{id}/preview",
        "GET mixes/publish-setting",
        "GET playlist-links/{id}/source-update/preview",
        "GET preferences/users/{id}/clean-only-lock",
        "GET provider-accounts/tidal/sign-in",
        "GET scrobbling/status",
        "GET track-matches/rematch-all/preview",
        "GET ui/music-libraries",
        "GET ui/provider-summaries",
        "GET ui/users/value/avatar",
        "POST activity/tasks/lyrics/run",
        "POST alerts/deliveries/{id}/resend",
        "POST library-promotions/requests/{id}/approve",
        "POST library-promotions/requests/{id}/decline",
        "POST mixes/dry-run",
        "POST playlist-links/{id}/source-update/apply",
        "POST scrobbling/lastfm/test",
        "POST scrobbling/listenbrainz/test",
        "POST scrobbling/listenbrainz/validate",
        "POST scrobbling/local-tracks/update",
        "POST track-matches/rematch-all/apply",
        "PUT alerts/destinations",
        "PUT alerts/thresholds",
        "PUT audiomuse/connection",
        "PUT library-promotions/profiles/household",
        "PUT library-promotions/roots",
        "PUT mixes/publish-setting",
        "PUT preferences/users/{id}/clean-only-lock",
        "PUT provider-accounts/listeners/{id}/trust",
    ];

    private sealed record Address(string Method, string Path, bool Marked)
    {
        public string Name => $"{Method} {Path["/api/admin/".Length..]}";
    }

    [Fact]
    public void EveryDashboardAddressIsDecided()
    {
        var addresses = Addresses();
        Assert.True(addresses.Count > 300, $"Only {addresses.Count} dashboard addresses were found.");
        var refused = addresses.Where(address => !Open(address)).ToArray();

        Assert.Empty(refused.Where(address => !AdministratorAreas.Contains(address.Path.Split('/')[3]) &&
            !AdministratorAddresses.Contains(address.Name)).Select(address =>
                $"{address.Name}: mark it with [ListenerAccess], or name it here as an administrator's."));
        // What is named here still exists and is still refused.
        Assert.Empty(AdministratorAddresses.Except(refused.Select(address => address.Name)));
        Assert.Empty(AdministratorAreas.Except(refused.Select(address => address.Path.Split('/')[3])));
    }

    [Theory]
    [InlineData("GET smart-playlists")]
    [InlineData("GET wanted")]
    [InlineData("GET listeners/{id}/playlist-forks")]
    [InlineData("GET library-promotions/allowance")]
    [InlineData("GET alerts/notifications")]
    [InlineData("GET releases/labels")]
    [InlineData("GET releases/calendar")]
    [InlineData("PUT releases/artists/rule")]
    [InlineData("PUT taste/seasonal")]
    [InlineData("GET mixes/together")]
    [InlineData("POST playlist-links/file-preview")]
    [InlineData("POST playlist-links/{id}/unlink")]
    [InlineData("DELETE playlist-links/{id}/in-apps")]
    public void AListenersOwnPagesAreOpen(string name) =>
        Assert.True(Open(Assert.Single(Addresses(), address => address.Name == name)));

    private static bool Open(Address address)
    {
        var request = new DefaultHttpContext().Request;
        request.Method = address.Method;
        request.Path = address.Path.Replace("{id}", "018f1f6e-8e9c-77f5-9a79-3d8a494d60cd", StringComparison.Ordinal);
        return address.Marked || AdminAuthenticationMiddleware.IsAllowedForNonAdministrator(request);
    }

    private static List<Address> Addresses() =>
    [
        .. from controller in typeof(AdminAuthController).Assembly.GetTypes()
           where typeof(ControllerBase).IsAssignableFrom(controller) && !controller.IsAbstract
           from action in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
           from route in action.GetCustomAttributes<HttpMethodAttribute>()
           from method in route.HttpMethods
           from root in controller.GetCustomAttributes<RouteAttribute>().Select(root => root.Template).DefaultIfEmpty(null)
           let path = Path(root, route.Template)
           where path.StartsWith("/api/admin/", StringComparison.Ordinal)
           select new Address(method, path, action.IsDefined(typeof(ListenerAccessAttribute)) || controller.IsDefined(typeof(ListenerAccessAttribute)))
    ];

    private static string Path(string? controller, string? action)
    {
        var path = action?.StartsWith('/') == true ? action : "/" + string.Join('/', new[] { controller, action }.Where(part => !string.IsNullOrEmpty(part)));
        return Regex.Replace(Regex.Replace(path, @"\{[^}]*:guid[^}]*\}", "{id}"), @"\{(?!id\})[^}]*\}", "value");
    }
}
