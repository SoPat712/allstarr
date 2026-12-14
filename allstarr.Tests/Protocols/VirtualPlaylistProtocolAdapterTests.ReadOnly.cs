using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Protocols.Jellyfin;
using allstarr.Core.Protocols.Subsonic;
using allstarr.Services.Subsonic;
using Microsoft.AspNetCore.Mvc;

namespace allstarr.Tests;

public sealed partial class VirtualPlaylistProtocolAdapterTests
{
    [Theory]
    [InlineData("Mix", true)]
    [InlineData("Smart", true)]
    [InlineData("Yours", false)]
    [InlineData("Feed", false)]
    [InlineData(null, false)]
    public void JellyfinPlaylistItem_MarksOnlyMixesAndSmartPlaylistsReadOnly(string? kind, bool readOnly)
    {
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(new StubVirtualizationService(Model()), new StubJellyfinMutationResolver(null));
        var item = adapter.ToItem(Model() with { PlaylistKind = kind });
        Assert.Equal(readOnly, item.ContainsKey("AllstarrReadOnly"));
        if (readOnly)
        {
            Assert.Equal(true, item["AllstarrReadOnly"]);
            Assert.Equal(false, item["CanDelete"]);
            Assert.Equal(kind, item["AllstarrPlaylistKind"]);
        }
        else Assert.False(item.ContainsKey("CanDelete"));
    }

    [Theory]
    [InlineData("Mix", true)]
    [InlineData("Smart", true)]
    [InlineData("Yours", false)]
    public async Task SubsonicPlaylist_ReportsOpenSubsonicReadonlyForMixesAndSmartPlaylists(string kind, bool readOnly)
    {
        var model = Model() with { PlaylistKind = kind };
        var adapter = new SubsonicVirtualPlaylistProtocolAdapter(new StubVirtualizationService(model), new StubMutationResolver(null));

        var read = Assert.IsType<JsonResult>(await adapter.ReadAsync(Context(ProtocolKind.Subsonic), ProtocolId, "json", default));
        using (var json = JsonDocument.Parse(JsonSerializer.Serialize(read.Value)))
            AssertReadonly(json.RootElement.GetProperty("subsonic-response").GetProperty("playlist"));
        var readXml = Assert.IsType<ContentResult>(await adapter.ReadAsync(Context(ProtocolKind.Subsonic), ProtocolId, "xml", default));
        AssertReadonlyXml(XDocument.Parse(readXml.Content!).Root!.Elements().Single());

        var nativeJson = new SubsonicProxyResponse(
            Encoding.UTF8.GetBytes("""{"subsonic-response":{"status":"ok","version":"1.16.1","playlists":{"playlist":[{"id":"native","name":"Native","owner":"backend","public":false,"songCount":1}]}}}"""),
            "application/json", System.Net.HttpStatusCode.OK, new Dictionary<string, string[]>());
        var list = await adapter.ListAsync(Context(ProtocolKind.Subsonic), "json", nativeJson, default);
        using (var json = JsonDocument.Parse(list.Body))
        {
            var rows = json.RootElement.GetProperty("subsonic-response").GetProperty("playlists").GetProperty("playlist");
            Assert.False(rows[0].TryGetProperty("readonly", out _));
            AssertReadonly(rows[1]);
        }

        var nativeXml = new SubsonicProxyResponse(
            Encoding.UTF8.GetBytes("""<subsonic-response xmlns="http://subsonic.org/restapi" status="ok" version="1.16.1"><playlists><playlist id="native" name="Native" owner="backend" public="false" songCount="1"/></playlists></subsonic-response>"""),
            "application/xml", System.Net.HttpStatusCode.OK, new Dictionary<string, string[]>());
        var listXml = await adapter.ListAsync(Context(ProtocolKind.Subsonic), "xml", nativeXml, default);
        var playlists = XDocument.Parse(Encoding.UTF8.GetString(listXml.Body)).Descendants().Where(item => item.Name.LocalName == "playlist").ToArray();
        Assert.Null(playlists[0].Attribute("readonly"));
        AssertReadonlyXml(playlists[1]);

        void AssertReadonly(JsonElement playlist)
        {
            Assert.Equal("allstarr", playlist.GetProperty("owner").GetString());
            Assert.Equal(readOnly, playlist.TryGetProperty("readonly", out var value));
            if (readOnly) Assert.True(value.GetBoolean());
        }

        void AssertReadonlyXml(XElement playlist)
        {
            Assert.Equal("playlist", playlist.Name.LocalName);
            Assert.Equal(readOnly ? "true" : null, playlist.Attribute("readonly")?.Value);
        }
    }
}
