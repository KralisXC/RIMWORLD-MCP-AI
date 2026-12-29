using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RimcpV3.Probe;

public static class XmlIndexer
{
    private static readonly Regex DefNameDouble = new(@"defName\s*=\s*""([^""]+)""", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DefNameSingle = new(@"defName\s*=\s*'([^']+)'", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DefType = new(@"([A-Za-z_][A-Za-z0-9_]*Def)\s*\[", RegexOptions.Compiled);

    public static XmlFileParseResult ParseFile(string fullPath, string relPath, string sourceId)
    {
        var result = new XmlFileParseResult();
        XDocument doc;
        try
        {
            doc = XmlUtil.Load(fullPath);
        }
        catch (Exception ex)
        {
            result.Warnings.Add($"{relPath}: XML parse failed: {ex.Message}");
            return result;
        }

        var root = doc.Root;
        if (root is null)
        {
            result.Warnings.Add($"{relPath}: empty XML document");
            return result;
        }

        if (root.Name.LocalName.Equals("Patch", StringComparison.OrdinalIgnoreCase))
        {
            ParsePatch(root, fullPath, relPath, sourceId, result);
            return result;
        }

        var seenRefs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var element in root.Elements())
        {
            string defType = element.Name.LocalName;
            if (!defType.EndsWith("Def", StringComparison.OrdinalIgnoreCase)) continue;
            ParseDef(element, defType, relPath, sourceId, seenRefs, result);
        }
        return result;
    }

    private static void ParseDef(
        XElement element,
        string defType,
        string relPath,
        string sourceId,
        HashSet<string> seenRefs,
        XmlFileParseResult result)
    {
        string? defName = XmlUtil.ChildValue(element, "defName") ?? XmlUtil.ChildValue(element, "DefName");
        bool usesNameAttribute = false;
        if (string.IsNullOrWhiteSpace(defName))
        {
            defName = element.Attribute("Name")?.Value.Trim();
            usesNameAttribute = !string.IsNullOrWhiteSpace(defName);
        }
        if (string.IsNullOrWhiteSpace(defName))
        {
            // Some non-def containers in Defs folders have neither defName nor Name.
            return;
        }

        // Occurrence identity includes the source file. The same defName can
        // occur in several XML files of one loaded source; keeping the file in
        // the ref prevents a UNIQUE collision while staying independent of line
        // numbers unless a file itself contains a duplicate.
        string baseRef = $"xml:{sourceId}!{defType}:{defName}@{relPath}";
        int? line = XmlUtil.Line(element);
        string reference = baseRef;
        if (!seenRefs.Add(reference))
            reference = $"{baseRef}:L{line}";
        seenRefs.Add(reference);

        string content = element.ToString(SaveOptions.DisableFormatting);
        string? parentName = element.Attribute("ParentName")?.Value;
        bool isAbstract = string.Equals(element.Attribute("Abstract")?.Value, "true", StringComparison.OrdinalIgnoreCase);
        string metadata = JsonSerializer.Serialize(new
        {
            defType,
            defName,
            usesNameAttribute,
            parentName,
            isAbstract,
            relPath,
        });

        result.Symbols.Add(new IndexedSymbol(
            Ref: reference,
            Kind: "XmlDef",
            SourceId: sourceId,
            Name: defName,
            QName: defType,
            Signature: $"{defType}:{defName}",
            File: relPath,
            LineStart: line,
            LineEnd: null,
            ParentRef: null,
            MetadataJson: metadata,
            ContentText: content,
            FtsBody: content));
    }

    private static void ParsePatch(
        XElement root,
        string fullPath,
        string relPath,
        string sourceId,
        XmlFileParseResult result)
    {
        int index = 0;
        string pathHash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(relPath)))[..10];
        foreach (var operation in root.Elements())
        {
            if (!operation.Name.LocalName.Equals("Operation", StringComparison.OrdinalIgnoreCase)) continue;
            string opClass = operation.Attribute("Class")?.Value.Trim() ?? "PatchOperation";
            string xpath = XmlUtil.ChildValue(operation, "xpath") ?? string.Empty;
            (string? targetDefType, string? targetDefName) = ExtractTarget(xpath);
            string content = operation.ToString(SaveOptions.DisableFormatting);
            int? line = XmlUtil.Line(operation);
            string reference = $"xml:{sourceId}!patch:{pathHash}:{index}";
            string metadata = JsonSerializer.Serialize(new
            {
                opClass,
                xpath,
                targetDefType,
                targetDefName,
                relPath,
                operationIndex = index,
            });
            result.Symbols.Add(new IndexedSymbol(
                Ref: reference,
                Kind: "XmlPatch",
                SourceId: sourceId,
                Name: targetDefName ?? opClass,
                QName: "Patch",
                Signature: $"Patch[{opClass}] {xpath}",
                File: relPath,
                LineStart: line,
                LineEnd: null,
                ParentRef: null,
                MetadataJson: metadata,
                ContentText: content,
                FtsBody: content));
            index++;
        }
    }

    public static (string? DefType, string? DefName) ExtractTarget(string xpath)
    {
        if (string.IsNullOrWhiteSpace(xpath)) return (null, null);
        Match typeMatch = DefType.Match(xpath);
        string? defType = typeMatch.Success ? typeMatch.Groups[1].Value : null;
        Match nameMatch = DefNameDouble.Match(xpath);
        if (!nameMatch.Success) nameMatch = DefNameSingle.Match(xpath);
        string? defName = nameMatch.Success ? nameMatch.Groups[1].Value.Trim() : null;
        return (defType, defName);
    }
}
