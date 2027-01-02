using System.Xml;
using System.Xml.Linq;

namespace allstarr.Services.Common;

/// <summary>Reads XML somebody else wrote, such as a lyrics file, without building a tree that costs more than it's worth.</summary>
internal static class BoundedXml
{
    public const int MaximumElements = 50_000;
    private const int MaximumDepth = 64;

    /// <summary>Throws <see cref="XmlException"/> when the document isn't valid, is too long or is nested too deeply.</summary>
    public static XDocument Parse(string xml, int maximumCharacters, LoadOptions options = LoadOptions.None)
    {
        // Adding to a tree takes longer the deeper it is, so the shape is checked before one is built.
        using (var shape = Read(xml, maximumCharacters))
        {
            var elements = 0;
            while (shape.Read())
                if (shape.Depth > MaximumDepth || shape.NodeType == XmlNodeType.Element && ++elements > MaximumElements)
                    throw new XmlException("The document has too many elements or nests them too deeply.");
        }
        using var reader = Read(xml, maximumCharacters);
        return XDocument.Load(reader, options);
    }

    private static XmlReader Read(string xml, int maximumCharacters) => XmlReader.Create(new StringReader(xml), new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = maximumCharacters
    });
}
