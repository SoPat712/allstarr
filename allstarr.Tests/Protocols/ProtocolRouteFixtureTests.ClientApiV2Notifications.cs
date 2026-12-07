using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string NotificationPath = "/allstarr/v1/me/preferences/notifications";

    [Fact]
    public async Task ClientApiV2_NotificationChannelsBelongToTheListenerAndNeverShowTheirDestination()
    {
        using var factory = ClientMeFactory();
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await factory.Services.GetRequiredService<allstarr.Core.Secrets.FileSecretKeyRingProvider>().CreateIfMissingAsync(false);
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            db.ProblemAlertConfigurations.Add(new() { Id = 1, AllowedAuthoritiesJson = """["hooks.example.test"]""", Revision = 1 });
            await db.SaveChangesAsync();
        }
        var empty = await ReadClientLyricsJsonAsync(client, NotificationPath);
        Assert.Empty(empty["channels"]!.AsArray());
        Assert.Contains(empty["kinds"]!.AsArray(), kind => kind!.GetValue<string>() == "telegram");
        Assert.Contains(empty["events"]!.AsArray(), item => item!["kind"]!.GetValue<string>() == "weekly-mixes-ready" && item["defaultOn"]!.GetValue<bool>());

        using var refused = await client.PostAsJsonAsync(NotificationPath + "/channels",
            new { name = "Phone", kind = "ntfy", destination = "https://elsewhere.example.test/topic" });
        await AssertClientApiError(refused, 400, "invalid_request");
        using var added = await client.PostAsJsonAsync(NotificationPath + "/channels", new
        {
            name = "Phone",
            kind = "ntfy",
            destination = "https://hooks.example.test/private-topic",
            events = new Dictionary<string, bool> { ["playlist-changed"] = false },
            quietHours = new { enabled = true, start = "22:00", end = "07:00", timeZoneId = "UTC" }
        });
        var text = await added.Content.ReadAsStringAsync();
        Assert.True(added.StatusCode == HttpStatusCode.Created, text);
        Assert.DoesNotContain("private-topic", text);
        var channel = JsonNode.Parse(text)!;
        Assert.False(channel["events"]!["playlist-changed"]!.GetValue<bool>());
        Assert.True(channel["events"]!["weekly-mixes-ready"]!.GetValue<bool>());
        Assert.Equal("22:00", channel["quietHours"]!["start"]!.GetValue<string>());
        var id = channel["id"]!.GetValue<string>();

        using var stale = await client.PatchAsJsonAsync($"{NotificationPath}/channels/{id}", new { name = "Phone", kind = "ntfy", enabled = false, expectedRevision = 0 });
        await AssertClientApiError(stale, 409, "conflict");
        using var test = await client.PostAsync($"{NotificationPath}/channels/{id}/test?kind=weekly-mixes-ready", null);
        Assert.Equal(HttpStatusCode.Accepted, test.StatusCode);
        using var patched = await client.PatchAsJsonAsync($"{NotificationPath}/channels/{id}",
            new { name = "Phone", kind = "ntfy", enabled = false, expectedRevision = channel["revision"]!.GetValue<long>() });
        patched.EnsureSuccessStatusCode();
        var current = await ReadClientLyricsJsonAsync(client, NotificationPath);
        var listed = Assert.Single(current["channels"]!.AsArray())!;
        Assert.False(listed["enabled"]!.GetValue<bool>());
        Assert.Equal("weekly-mixes-ready", listed["lastDelivery"]!["event"]!.GetValue<string>());
        Assert.DoesNotContain("private-topic", current.ToJsonString());
        await AssertV2ResourceRead(client, NotificationPath, current);

        client.DefaultRequestHeaders.Authorization = new("Bearer", "other-token");
        using var foreign = await client.PatchAsJsonAsync($"{NotificationPath}/channels/{id}", new { name = "Mine", kind = "ntfy", expectedRevision = 2 });
        await AssertClientApiError(foreign, 404, "not_found");
        Assert.Empty((await ReadClientLyricsJsonAsync(client, NotificationPath))["channels"]!.AsArray());
    }
}
