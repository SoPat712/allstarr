using System.Xml;
using allstarr.Services.Common;

namespace allstarr.Tests;

public sealed class BoundedXmlTests
{
    [Fact]
    public void AnOrdinaryDocumentIsRead() =>
        Assert.Equal("Words", BoundedXml.Parse("<tt><body><p>Words</p></body></tt>", 1_000).Root!.Value);

    [Theory]
    [InlineData(50_000, 1)]
    [InlineData(1, BoundedXml.MaximumElements)]
    public void ADocumentThatIsTooDeepOrHasTooManyElementsIsRefused(int depth, int copies)
    {
        var element = string.Concat(Enumerable.Repeat("<a>", depth)) + string.Concat(Enumerable.Repeat("</a>", depth));
        var xml = $"<tt>{string.Concat(Enumerable.Repeat(element, copies))}</tt>";

        Assert.Throws<XmlException>(() => BoundedXml.Parse(xml, 2_000_000));
    }
}
