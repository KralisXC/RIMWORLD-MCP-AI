using System.Xml;
using System.Xml.Linq;

namespace RimcpV3.Probe;

public static class XmlUtil
{
    public static XDocument Load(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = false,
            IgnoreWhitespace = false,
        });
        return XDocument.Load(reader, LoadOptions.SetLineInfo);
    }

    public static XElement? Child(XElement parent, string localName)
        => parent.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

    public static string? ChildValue(XElement parent, string localName)
        => Child(parent, localName)?.Value.Trim();

    public static int? Line(XObject node)
    {
        var info = node as IXmlLineInfo;
        return info is not null && info.HasLineInfo() ? info.LineNumber : null;
    }
}
