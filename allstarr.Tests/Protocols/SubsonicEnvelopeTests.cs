using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using allstarr.Filters;
using allstarr.Services.Subsonic;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;

namespace allstarr.Tests;

public sealed class SubsonicEnvelopeTests
{
    private const string Ping = """{"subsonic-response":{"status":"ok","version":"1.16.1","type":"navidrome","serverVersion":"0.65.0 (fixture)","openSubsonic":true}}""";

    [Fact]
    public void Envelope_IsLearnedFromTheMediaServersJsonOrXmlAnswer()
    {
        var json = new SubsonicServerEnvelope();
        json.Remember(Encoding.UTF8.GetBytes(Ping), "application/json");
        Assert.Equal((true, "navidrome", "0.65.0 (fixture)"), (json.Current!.OpenSubsonic, json.Current.Type, json.Current.ServerVersion));

        var xml = new SubsonicServerEnvelope();
        xml.Remember(Encoding.UTF8.GetBytes("""<subsonic-response xmlns="http://subsonic.org/restapi" status="ok" version="1.16.1" type="navidrome" serverVersion="0.65.0 (fixture)" openSubsonic="true"><song id="1"/></subsonic-response>"""), "text/xml");
        Assert.Equal((true, "navidrome", "0.65.0 (fixture)"), (xml.Current!.OpenSubsonic, xml.Current.Type, xml.Current.ServerVersion));

        // A plain Subsonic server says none of this, and nothing is invented for it.
        var plain = new SubsonicServerEnvelope();
        plain.Remember(Encoding.UTF8.GetBytes("""{"subsonic-response":{"status":"ok","version":"1.16.1"}}"""), "application/json");
        Assert.Null(plain.Current);
    }

    [Fact]
    public void AllstarrsOwnAnswers_GetTheServersFieldsWhileRelayedOnesStayByteForByte()
    {
        var envelope = Learned();
        var filter = new SubsonicEnvelopeResultFilter(envelope);

        var merged = """{"subsonic-response":{"status":"ok","version":"1.16.1","searchResult3":{"song":[{"id":"ext-fixture-1","track":1.0}]}}}""";
        var json = Assert.IsType<string>(filter.AddToJson(merged));
        Assert.StartsWith("""{"subsonic-response":{""", json);
        Assert.EndsWith(""","status":"ok","version":"1.16.1","searchResult3":{"song":[{"id":"ext-fixture-1","track":1.0}]}}}""", json);
        var response = JsonNode.Parse(json)!["subsonic-response"]!;
        Assert.Equal((true, "navidrome", "0.65.0 (fixture)"), (response["openSubsonic"]!.GetValue<bool>(), response["type"]!.GetValue<string>(), response["serverVersion"]!.GetValue<string>()));
        Assert.Null(filter.AddToJson(Ping));

        var xml = Assert.IsType<string>(filter.AddToXml("""<?xml version="1.0" encoding="UTF-8"?><subsonic-response xmlns="http://subsonic.org/restapi" status="failed" version="1.16.1"><error code="70" message="a &gt; b"/></subsonic-response>"""));
        var root = XDocument.Parse(xml).Root!;
        Assert.Equal(("true", "navidrome", "0.65.0 (fixture)"), (root.Attribute("openSubsonic")?.Value, root.Attribute("type")?.Value, root.Attribute("serverVersion")?.Value));
        Assert.Contains("""<error code="70" message="a &gt; b"/>""", xml, StringComparison.Ordinal);
        Assert.Contains(" type=\"navidrome\"", Assert.IsType<string>(filter.AddToXml("""<subsonic-response status="ok" version="1.16.1"/>""")), StringComparison.Ordinal);
        Assert.Null(filter.AddToXml("""<subsonic-response status="ok" version="1.16.1" type="navidrome" serverVersion="0.65.0 (fixture)" openSubsonic="true"/>"""));
    }

    [Fact]
    public void ABuiltJsonResult_GetsTheFieldsOnItsEnvelope()
    {
        var filter = new SubsonicEnvelopeResultFilter(Learned());
        var result = new JsonResult(new Dictionary<string, object> { ["subsonic-response"] = new { status = "ok", version = "1.16.1", searchResult3 = new { } } });
        var context = new ResultExecutingContext(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()),
            [], result, new object());

        filter.OnResultExecuting(context);

        var response = JsonSerializer.SerializeToNode(((JsonResult)context.Result).Value)!["subsonic-response"]!;
        Assert.Equal("ok", response["status"]!.GetValue<string>());
        Assert.Equal("navidrome", response["type"]!.GetValue<string>());
        Assert.Equal("0.65.0 (fixture)", response["serverVersion"]!.GetValue<string>());
        Assert.True(response["openSubsonic"]!.GetValue<bool>());
        Assert.NotNull(response["searchResult3"]);
    }

    private static SubsonicServerEnvelope Learned()
    {
        var envelope = new SubsonicServerEnvelope();
        envelope.Remember(Encoding.UTF8.GetBytes(Ping), "application/json");
        return envelope;
    }
}
