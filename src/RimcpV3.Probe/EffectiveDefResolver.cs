using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RimcpV3.Probe;

/// <summary>
/// Phase-3 static Effective Def view. It loads raw XML Defs from all active
/// sources in ModsConfig order, applies a deliberately small set of XML patch
/// operations, then resolves ParentName inheritance. It is not a RimWorld
/// runtime and never claims unsupported C#/conditional patches were applied.
/// </summary>
public static class EffectiveDefResolver
{
    private static readonly Regex PredicateCondition = new(
        @"(defName|@Name)\s*=\s*(?:""([^""]*)""|'([^']*)')",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static EffectiveDefResult Resolve(CatalogStore store, string defType, string name,
        IReadOnlyList<string>? activeOrderOverride = null)
    {
        defType = defType.Trim();
        name = name.Trim();
        List<string> activeOrder;
        if (activeOrderOverride is not null && activeOrderOverride.Count > 0)
        {
            activeOrder = activeOrderOverride
                .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();
        }
        else
        {
            string? orderJson = store.GetMeta("active_order");
            if (string.IsNullOrWhiteSpace(orderJson))
                throw new InvalidOperationException("Catalog has no active_order metadata. Rebuild the catalog with the current build command first.");
            activeOrder = JsonSerializer.Deserialize<List<string>>(orderJson) ?? new List<string>();
        }
        var orderIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < activeOrder.Count; i++) orderIndex.TryAdd(activeOrder[i], i);

        var xmlRows = store.GetXmlSymbols();
        var defs = new List<LoadedDef>();
        var patches = new List<LoadedPatch>();
        foreach (var row in xmlRows)
        {
            if (!orderIndex.TryGetValue(row.SourceId, out int srcOrder)) continue;
            try
            {
                var el = XElement.Parse(row.ContentText, LoadOptions.None);
                if (row.Kind == "XmlDef")
                {
                    string dt = el.Name.LocalName;
                    string? defName = ChildValue(el, "defName") ?? ChildValue(el, "DefName");
                    string? nameAttr = el.Attribute("Name")?.Value;
                    string? identity = !string.IsNullOrWhiteSpace(defName) ? defName : nameAttr;
                    if (string.IsNullOrWhiteSpace(identity)) continue;
                    defs.Add(new LoadedDef
                    {
                        Id = row.Id, Ref = row.Ref, SourceId = row.SourceId, SourceOrder = srcOrder, File = row.File, LineStart = row.LineStart,
                        DefType = dt, DefName = defName, NameAttr = nameAttr, IdentityName = identity,
                        IsAbstract = string.Equals(el.Attribute("Abstract")?.Value, "true", StringComparison.OrdinalIgnoreCase),
                        RawElement = new XElement(el), Element = el,
                    });
                }
                else if (row.Kind == "XmlPatch")
                {
                    patches.Add(new LoadedPatch
                    {
                        Id = row.Id, SourceId = row.SourceId, SourceOrder = srcOrder, File = row.File, LineStart = row.LineStart,
                        Element = el,
                        OpClass = el.Attribute("Class")?.Value.Trim() ?? "PatchOperation",
                    });
                }
            }
            catch (Exception ex)
            {
                // A malformed stored XML row is reported as an issue by the caller
                // only if it relates to the query; keep loading other rows.
                Console.Error.WriteLine($"[effective] skipped malformed XML row {row.Ref}: {ex.Message}");
            }
        }
        defs = defs.OrderBy(d => d.SourceOrder).ThenBy(d => d.Id).ToList();
        patches = patches.OrderBy(p => p.SourceOrder).ThenBy(p => p.Id).ToList();

        var patchLogs = new List<EffectivePatchRecord>();
        var unsupported = new List<EffectiveIssue>();

        foreach (var patch in patches)
            ApplyOperation(patch.Element, patch, defs, patchLogs, unsupported, 0);

        var result = new EffectiveDefResult
        {
            DefType = defType,
            Name = name,
            Semantics = "Static view for current ModsConfig load order: raw Defs from active sources are loaded in order; supported XML patches are applied in order; ParentName inheritance is merged afterwards. Not runtime state; unsupported C#/conditional patch operations are not evaluated.",
        };

        var candidates = defs.Where(d => d.DefType.Equals(defType, StringComparison.OrdinalIgnoreCase)
                                      && (string.Equals(d.DefName, name, StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(d.NameAttr, name, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(d => d.SourceOrder).ThenBy(d => d.Id).ToList();
        if (candidates.Count == 0)
        {
            result.Status = "not_found";
            result.Issues.Add(new EffectiveIssue("def_not_found", $"No active source defines {defType}:{name}."));
            AddGlobalUnsupported(result, unsupported);
            return result;
        }
        var chosen = candidates.LastOrDefault(d => !d.IsAbstract) ?? candidates.Last();
        if (candidates.Count > 1)
            result.Issues.Add(new EffectiveIssue("multiple_raw_definitions", $"{candidates.Count} raw high-order definitions matched; selected the last non-abstract occurrence from {chosen.SourceId}."));

        result.SourceId = chosen.SourceId;
        result.File = chosen.File;
        result.LineStart = chosen.LineStart;

        var chain = new List<LoadedDef>();
        var cache = new Dictionary<LoadedDef, ResolveNode>();
        var stack = new HashSet<LoadedDef>();
        ResolveNode resolved = ResolveDef(chosen, defs, cache, stack, result.Issues);
        result.EffectiveXml = resolved.Element.ToString();
        var chainNodes = new List<LoadedDef>();
        var p = resolved.Parent;
        while (p is not null)
        {
            result.ParentChain.Add(new EffectiveParentLink(p.Self.DefType, p.Self.IdentityName, p.Self.SourceId, p.Self.File, p.Self.LineStart));
            chainNodes.Add(p.Self);
            p = p.Parent;
        }

        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { $"{chosen.DefType}:{chosen.IdentityName}" };
        foreach (var link in result.ParentChain) identities.Add($"{link.DefType}:{link.Name}");
        var relevant = patchLogs.Where(l => identities.Contains(l.TargetDef)).ToList();
        result.Patches = relevant;

        // Approximate top-level provenance: base raw def, then parent templates,
        // then the latest relevant successful patch that touched the top-level field.
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attr in resolved.Element.Attributes()) fields.Add("@" + attr.Name.LocalName);
        foreach (var child in resolved.Element.Elements()) fields.Add(child.Name.LocalName);
        foreach (string key in fields)
        {
            string bare = key.StartsWith("@", StringComparison.Ordinal) ? key[1..] : key;
            if (HasTopLevel(chosen.RawElement, key))
                result.TopLevelOrigin[key] = Origin(chosen, "definition");
            else
            {
                foreach (var parent in chainNodes)
                {
                    if (HasTopLevel(parent.Element, key))
                    {
                        result.TopLevelOrigin[key] = Origin(parent, $"parent template {parent.DefType}:{parent.IdentityName}");
                        break;
                    }
                }
            }
            foreach (var log in relevant.Where(l => l.Status == "applied"))
            {
                if (log.TopLevelFields.Any(f => f.Equals(bare, StringComparison.OrdinalIgnoreCase)))
                    result.TopLevelOrigin[key] = $"{log.SourceId} | {log.File}:{log.LineStart} | {log.OpClass}";
            }
            if (!result.TopLevelOrigin.ContainsKey(key))
                result.TopLevelOrigin[key] = Origin(chosen, "definition (fallback)");
        }

        AddGlobalUnsupported(result, unsupported);
        result.Status = "resolved";
        return result;
    }

    private static void AddGlobalUnsupported(EffectiveDefResult result, List<EffectiveIssue> unsupported)
    {
        if (unsupported.Count == 0) return;
        result.Issues.Add(new EffectiveIssue(
            "unsupported_patch_ops",
            $"{unsupported.Count} active XML patch operations used unsupported xpath/op shapes and were not evaluated; this static view may miss effects from them."));
        foreach (var s in unsupported.Take(5))
            result.Issues.Add(new EffectiveIssue("unsupported_patch_example", s.Message, s.SourceId, s.File));
    }

    private static bool HasTopLevel(XElement def, string key)
    {
        if (key.StartsWith("@", StringComparison.Ordinal))
        {
            string attr = key[1..];
            return def.Attributes().Any(a => a.Name.LocalName.Equals(attr, StringComparison.OrdinalIgnoreCase));
        }
        return def.Elements().Any(e => e.Name.LocalName.Equals(key, StringComparison.OrdinalIgnoreCase));
    }

    private static string Origin(LoadedDef def, string reason)
        => $"{def.SourceId} | {def.File}:{def.LineStart} | {reason}";

    private static ResolveNode ResolveDef(LoadedDef def, List<LoadedDef> all, Dictionary<LoadedDef, ResolveNode> cache,
        HashSet<LoadedDef> stack, List<EffectiveIssue> issues)
    {
        if (cache.TryGetValue(def, out var cached)) return cached;
        if (!stack.Add(def))
        {
            issues.Add(new EffectiveIssue("inheritance_cycle", $"ParentName cycle detected at {def.DefType}:{def.IdentityName}."));
            return new ResolveNode(new XElement(def.Element), def, null);
        }

        LoadedDef? parentDef = null;
        string? parentName = def.Element.Attribute("ParentName")?.Value;
        if (!string.IsNullOrWhiteSpace(parentName))
        {
            var matches = all.Where(d => d.DefType.Equals(def.DefType, StringComparison.OrdinalIgnoreCase)
                                      && (string.Equals(d.DefName, parentName, StringComparison.OrdinalIgnoreCase)
                                          || string.Equals(d.NameAttr, parentName, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(d => d.SourceOrder).ThenBy(d => d.Id).ToList();
            parentDef = matches.LastOrDefault();
            if (parentDef is null)
                issues.Add(new EffectiveIssue("missing_parent", $"Parent {def.DefType}:{parentName} was not found among active Defs.", def.SourceId, def.File));
        }

        ResolveNode? parentNode = parentDef is null ? null : ResolveDef(parentDef, all, cache, stack, issues);
        XElement merged;
        if (parentNode is null)
        {
            merged = new XElement(def.Element);
        }
        else
        {
            merged = new XElement(parentNode.Element);
            // Root template attributes belong to the parent definition, not the child.
            RemoveRootIdentityAttributes(merged);
            MergeInto(merged, def.Element);
        }
        CleanEffective(merged);
        stack.Remove(def);
        var node = new ResolveNode(merged, def, parentNode);
        cache[def] = node;
        return node;
    }

    private static void RemoveRootIdentityAttributes(XElement root)
    {
        foreach (string name in new[] { "Name", "Abstract", "ParentName" })
        {
            var attr = root.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
            attr?.Remove();
        }
    }

    private static void CleanEffective(XElement root)
    {
        RemoveRootIdentityAttributes(root);
        foreach (var el in root.DescendantsAndSelf())
        {
            foreach (var attr in el.Attributes().Where(a => a.Name.LocalName.Equals("Inherit", StringComparison.OrdinalIgnoreCase)).ToList())
                attr.Remove();
        }
    }

    private static void MergeInto(XElement target, XElement source)
    {
        // target and source are roots of their own defs; root template attrs were
        // already stripped from target and must not be inherited from source.
        foreach (var attr in source.Attributes())
        {
            if (attr.Name.LocalName is "Name" or "Abstract" or "ParentName") continue;
            target.SetAttributeValue(attr.Name, attr.Value);
        }
        foreach (var child in source.Elements().ToList())
            MergeChild(target, child);
    }

    private static void MergeChild(XElement target, XElement child)
    {
        string name = child.Name.LocalName;
        bool inheritFalse = child.Attributes().Any(a => a.Name.LocalName.Equals("Inherit", StringComparison.OrdinalIgnoreCase)
                                                     && a.Value.Equals("false", StringComparison.OrdinalIgnoreCase));
        var existing = target.Elements().Where(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();

        if (name.Equals("li", StringComparison.OrdinalIgnoreCase))
        {
            target.Add(CleanClone(child));
            return;
        }
        if (inheritFalse)
        {
            foreach (var item in existing) item.Remove();
            target.Add(CleanClone(child));
            return;
        }
        if (existing.Count == 0)
        {
            target.Add(CleanClone(child));
            return;
        }

        var dest = existing[0];
        if (!child.HasElements)
        {
            var clone = CleanClone(child);
            dest.ReplaceWith(clone);
            foreach (var extra in existing.Skip(1)) extra.Remove();
            return;
        }

        foreach (var attr in child.Attributes())
        {
            if (attr.Name.LocalName.Equals("Inherit", StringComparison.OrdinalIgnoreCase)) continue;
            dest.SetAttributeValue(attr.Name, attr.Value);
        }
        foreach (var sub in child.Elements().ToList())
            MergeChild(dest, sub);
    }

    private static XElement CleanClone(XElement source)
    {
        var clone = new XElement(source);
        foreach (var el in clone.DescendantsAndSelf())
        {
            foreach (var attr in el.Attributes().Where(a => a.Name.LocalName.Equals("Inherit", StringComparison.OrdinalIgnoreCase)).ToList())
                attr.Remove();
        }
        return clone;
    }

    private static void ApplyOperation(XElement op, LoadedPatch patch, List<LoadedDef> defs, List<EffectivePatchRecord> logs,
        List<EffectiveIssue> unsupported, int depth)
    {
        if (depth > 16)
        {
            unsupported.Add(new EffectiveIssue("patch_depth", "PatchOperationSequence nested too deeply.", patch.SourceId, patch.File));
            return;
        }
        string opClass = op.Attribute("Class")?.Value.Trim() ?? "PatchOperation";
        if (opClass.Equals("PatchOperationSequence", StringComparison.OrdinalIgnoreCase))
        {
            var operations = Child(op, "operations");
            if (operations is not null)
                foreach (var nested in operations.Elements().Where(e => e.Name.LocalName.Equals("Operation", StringComparison.OrdinalIgnoreCase)))
                    ApplyOperation(nested, patch, defs, logs, unsupported, depth + 1);
            return;
        }

        string xpath = ChildValue(op, "xpath") ?? string.Empty;
        var spec = ParseXPath(xpath);
        if (spec is null)
        {
            var rec = new EffectivePatchRecord(patch.SourceId, patch.File, patch.LineStart, opClass, xpath, "", "unsupported_xpath",
                "XPath shape is outside this static view's supported subset.", Array.Empty<string>());
            logs.Add(rec);
            unsupported.Add(new EffectiveIssue("unsupported_xpath", $"{patch.SourceId} {patch.File}:{patch.LineStart} {opClass} {xpath}", patch.SourceId, patch.File));
            return;
        }
        var targets = defs.Where(d => spec.Matches(d)).ToList();
        if (targets.Count == 0)
        {
            logs.Add(new EffectivePatchRecord(patch.SourceId, patch.File, patch.LineStart, opClass, xpath,
                $"{spec.DefType}:?", "target_not_found", "No currently loaded Def matched this xpath.", Array.Empty<string>()));
            return;
        }
        foreach (var def in targets)
        {
            var (status, reason, fields) = ApplyLeaf(op, opClass, spec, def);
            var rec = new EffectivePatchRecord(patch.SourceId, patch.File, patch.LineStart, opClass, xpath,
                $"{def.DefType}:{def.IdentityName}", status, reason, fields);
            logs.Add(rec);
            if (status is "unsupported_op" or "failed")
                unsupported.Add(new EffectiveIssue(status, $"{patch.SourceId} {patch.File}:{patch.LineStart} {opClass} -> {def.DefType}:{def.IdentityName}: {reason}", patch.SourceId, patch.File));
        }
    }

    private static (string Status, string? Reason, IReadOnlyList<string> Fields) ApplyLeaf(
        XElement op, string opClass, XPathSpec spec, LoadedDef def)
    {
        var fields = DetermineFieldsWithAttr(opClass, spec, op);
        XElement? target = def.Element;
        foreach (string segment in spec.PathSegments)
        {
            target = target?.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(segment, StringComparison.OrdinalIgnoreCase));
            if (target is null) return ("failed", $"Target path segment '{segment}' was not found.", fields);
        }
        if (target is null) return ("failed", "Target element was not found.", fields);

        var value = Child(op, "value");
        switch (opClass.ToLowerInvariant())
        {
            case "patchoperationadd":
                if (value is null || !value.HasElements)
                    return ("unsupported_op", "Add without child elements is not statically supported.", fields);
                foreach (var child in value.Elements())
                    target.Add(new XElement(child));
                return ("applied", null, fields);
            case "patchoperationreplace":
                if (target == def.Element)
                    return ("unsupported_op", "Replacing a whole Def root is not supported by this static view.", fields);
                if (value is null) return ("failed", "Replace has no value element.", fields);
                var parent = target.Parent;
                if (parent is null) return ("failed", "Replace target has no parent.", fields);
                var replacements = value.HasElements
                    ? value.Elements().Select(e => new XElement(e)).ToList()
                    : new List<XElement> { new(target.Name, value.Value) };
                target.Remove();
                parent.Add(replacements);
                return ("applied", null, fields);
            case "patchoperationremove":
                if (target == def.Element) return ("unsupported_op", "Removing a whole Def root is not supported by this static view.", fields);
                target.Remove();
                return ("applied", null, fields);
            case "patchoperationattributeset":
                string? attrSet = ChildValue(op, "attribute");
                if (string.IsNullOrWhiteSpace(attrSet) || value is null) return ("failed", "AttributeSet needs attribute/value.", fields);
                target.SetAttributeValue(attrSet, value.Value);
                return ("applied", null, fields);
            case "patchoperationattributeadd":
                string? attrAdd = ChildValue(op, "attribute");
                if (string.IsNullOrWhiteSpace(attrAdd) || value is null) return ("failed", "AttributeAdd needs attribute/value.", fields);
                if (target.Attributes().Any(a => a.Name.LocalName.Equals(attrAdd, StringComparison.OrdinalIgnoreCase)))
                    return ("failed", $"Attribute '{attrAdd}' already exists.", fields);
                target.SetAttributeValue(attrAdd, value.Value);
                return ("applied", null, fields);
            case "patchoperationattributeremove":
                string? attrRemove = ChildValue(op, "attribute");
                if (string.IsNullOrWhiteSpace(attrRemove)) return ("failed", "AttributeRemove needs attribute.", fields);
                target.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(attrRemove, StringComparison.OrdinalIgnoreCase))?.Remove();
                return ("applied", null, fields);
            default:
                return ("unsupported_op", $"Patch operation class '{opClass}' is not statically supported by this view.", fields);
        }
    }

    private static IReadOnlyList<string> DetermineFieldsWithAttr(string opClass, XPathSpec spec, XElement op)
    {
        var fields = new List<string>();
        if (opClass.StartsWith("PatchOperationAttribute", StringComparison.OrdinalIgnoreCase))
        {
            string? attr = ChildValue(op, "attribute");
            if (!string.IsNullOrWhiteSpace(attr)) fields.Add(attr);
        }
        if (spec.PathSegments.Count > 0)
            fields.Add(spec.PathSegments[0]);
        else if (!opClass.StartsWith("PatchOperationAttribute", StringComparison.OrdinalIgnoreCase))
        {
            var value = Child(op, "value");
            if (value is not null) fields.AddRange(value.Elements().Select(e => e.Name.LocalName));
        }
        return fields.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static XPathSpec? ParseXPath(string xpath)
    {
        string s = (xpath ?? string.Empty).Trim();
        if (s.Length == 0) return null;
        s = s.TrimStart('/');
        if (s.StartsWith("*/", StringComparison.Ordinal)) s = s[2..];
        if (s.StartsWith("Defs/", StringComparison.OrdinalIgnoreCase)) s = s[5..];

        int bracket = s.IndexOf('[');
        if (bracket <= 0) return null;
        string before = s[..bracket];
        int lastSlash = before.LastIndexOf('/');
        string defType = (lastSlash >= 0 ? before[(lastSlash + 1)..] : before).Trim();
        if (defType.Length == 0) return null;
        int close = s.IndexOf(']', bracket + 1);
        if (close < 0) return null;
        string predicate = s[(bracket + 1)..close];
        var conditions = new List<XPathCondition>();
        foreach (Match m in PredicateCondition.Matches(predicate))
        {
            string value = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            conditions.Add(new XPathCondition(m.Groups[1].Value.StartsWith("@", StringComparison.Ordinal), value.Trim()));
        }
        if (conditions.Count == 0) return null;
        string residual = PredicateCondition.Replace(predicate, string.Empty);
        residual = Regex.Replace(residual, @"\b(or|and)\b", string.Empty, RegexOptions.IgnoreCase).Replace("(", "").Replace(")", "").Trim();
        if (residual.Length > 0) return null;

        string rest = s[(close + 1)..].Trim('/');
        var segments = new List<string>();
        if (rest.Length > 0)
        {
            foreach (string seg in rest.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                string t = seg.Trim();
                if (!Regex.IsMatch(t, @"^[A-Za-z_][A-Za-z0-9_]*$")) return null;
                segments.Add(t);
            }
        }
        return new XPathSpec(defType, conditions, segments);
    }

    private static XElement? Child(XElement parent, string localName)
        => parent.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase));

    private static string? ChildValue(XElement parent, string localName)
        => Child(parent, localName)?.Value.Trim();

    private sealed class LoadedDef
    {
        public long Id { get; init; }
        public required string Ref { get; init; }
        public required string SourceId { get; init; }
        public int SourceOrder { get; init; }
        public string? File { get; init; }
        public int? LineStart { get; init; }
        public required string DefType { get; init; }
        public string? DefName { get; init; }
        public string? NameAttr { get; init; }
        public required string IdentityName { get; init; }
        public bool IsAbstract { get; init; }
        public required XElement RawElement { get; init; }
        public required XElement Element { get; set; }
    }

    private sealed class LoadedPatch
    {
        public long Id { get; init; }
        public required string SourceId { get; init; }
        public int SourceOrder { get; init; }
        public string? File { get; init; }
        public int? LineStart { get; init; }
        public required XElement Element { get; init; }
        public required string OpClass { get; init; }
    }

    private sealed class ResolveNode
    {
        public XElement Element { get; }
        public LoadedDef Self { get; }
        public ResolveNode? Parent { get; }
        public ResolveNode(XElement element, LoadedDef self, ResolveNode? parent)
        {
            Element = element; Self = self; Parent = parent;
        }
    }

    private sealed record XPathCondition(bool IsNameAttribute, string Value);
    private sealed class XPathSpec
    {
        public string DefType { get; }
        public IReadOnlyList<XPathCondition> Conditions { get; }
        public IReadOnlyList<string> PathSegments { get; }
        public XPathSpec(string defType, IReadOnlyList<XPathCondition> conditions, IReadOnlyList<string> pathSegments)
        {
            DefType = defType; Conditions = conditions; PathSegments = pathSegments;
        }
        public bool Matches(LoadedDef def)
        {
            if (!def.DefType.Equals(DefType, StringComparison.OrdinalIgnoreCase)) return false;
            return Conditions.Any(c => c.IsNameAttribute
                ? string.Equals(def.NameAttr, c.Value, StringComparison.OrdinalIgnoreCase)
                : string.Equals(def.DefName, c.Value, StringComparison.OrdinalIgnoreCase));
        }
    }
}
