using System.Text.Json;
using allstarr.Services.Common;

namespace allstarr.Tests;

public sealed class JsonPropertiesTests
{
    [Theory]
    [InlineData("""{"title":"a"}""", "a")]
    [InlineData("""{"TITLE":"a"}""", "a")]
    [InlineData("""{"\u0054itle":"a"}""", "a")]
    [InlineData("""{"titles":"b","Title":"a","title":"c"}""", "a")]
    [InlineData("""{"Name":"a","Title":"b"}""", "a")]
    [InlineData("""{"title":null,"name":"b"}""", null)]
    [InlineData("""{"song":{"title":"b"}}""", null)]
    [InlineData("""{"títle":"b","tıtle":"b"}""", null)]
    [InlineData("""["title"]""", null)]
    [InlineData("null", null)]
    public void TheFirstPropertyWithOneOfTheNamesIsFoundInAnyCase(string json, string? expected)
    {
        using var document = JsonDocument.Parse(json);
        var value = document.RootElement.Property("Title", "Name");
        Assert.Equal(expected, value.ValueKind == JsonValueKind.String ? value.GetString() : null);
    }
}
