using Mono.Cecil;
using Mono.Cecil.Cil;

namespace RimcpV3.Probe;

/// <summary>One code assembly to include in the merged static graph pass.</summary>
public sealed record CodeAssemblyInput(
    string Path,
    string SourceId,
    bool PublicApiOnly,
    bool GameNamespacesOnly,
    bool IncludeNonPublicTypes,
    bool IncludeNestedTypes);

/// <summary>
/// Cross-assembly static graph pass (phase 12). Re-reads all indexed code
/// assemblies with a shared Mono.Cecil resolver and emits intra- and
/// cross-assembly inherits/implements/calls/references edges into the same
/// edges table. Resolution is restricted to indexed assemblies; framework and
/// unindexed dependency references are intentionally ignored.
/// </summary>
public static class CrossAssemblyGraph
{
    public static List<IndexedEdge> Build(IReadOnlyList<CodeAssemblyInput> inputs, IEnumerable<string> searchDirectories)
    {
        var edges = new List<IndexedEdge>();
        if (inputs.Count == 0) return edges;

        var resolver = new DefaultAssemblyResolver();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in inputs)
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(input.Path));
            if (!string.IsNullOrWhiteSpace(dir)) dirs.Add(dir);
        }
        foreach (string d in searchDirectories)
            if (!string.IsNullOrWhiteSpace(d)) dirs.Add(Path.GetFullPath(d));
        foreach (string d in dirs) resolver.AddSearchDirectory(d);

        var loaded = new List<LoadedAssembly>();
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            var asm = AssemblyDefinition.ReadAssembly(input.Path, new ReaderParameters
            {
                AssemblyResolver = resolver,
                ReadSymbols = false,
            });
            var indexer = new CodeIndexer(input.Path, input.SourceId, input.PublicApiOnly, input.GameNamespacesOnly,
                input.IncludeNonPublicTypes, includeNestedTypes: input.IncludeNestedTypes);
            var selected = indexer.GetSelectedTypes(asm.MainModule);
            var map = indexer.BuildRefTokenMap(asm, selected);
            string assemblyName = asm.Name.Name;
            foreach (var kv in map) targets[assemblyName + ":" + kv.Key] = kv.Value;
            loaded.Add(new LoadedAssembly(asm, selected, map));
        }
        var indexedNames = new HashSet<string>(loaded.Select(l => l.Asm.Name.Name), StringComparer.OrdinalIgnoreCase);

        string ScopeAssemblyName(TypeReference reference)
        {
            TypeReference t = reference;
            while (t is TypeSpecification spec) t = spec.ElementType;
            return t.Scope switch
            {
                AssemblyNameReference anr => anr.Name,
                ModuleDefinition md => md.Assembly.Name.Name,
                ModuleReference mr => Path.GetFileNameWithoutExtension(mr.Name),
                _ => t.Scope?.Name ?? string.Empty,
            };
        }

        string? TypeTarget(TypeReference tr)
        {
            try
            {
                string scopeName = ScopeAssemblyName(tr);
                if (!indexedNames.Contains(scopeName)) return null;
                var def = tr.Resolve();
                if (def is null) return null;
                string asmName = def.Module.Assembly.Name.Name;
                return targets.TryGetValue(asmName + ":" + def.MetadataToken.ToInt32(), out string? r) ? r : null;
            }
            catch { return null; }
        }

        string? MethodTarget(MethodReference mr)
        {
            try
            {
                if (!indexedNames.Contains(ScopeAssemblyName(mr.DeclaringType))) return null;
                MethodReference element = mr is GenericInstanceMethod gim ? gim.ElementMethod : mr;
                var def = element.Resolve();
                if (def is null) return null;
                string asmName = def.Module.Assembly.Name.Name;
                return targets.TryGetValue(asmName + ":" + def.MetadataToken.ToInt32(), out string? r) ? r : null;
            }
            catch { return null; }
        }

        string? FieldTarget(FieldReference fr)
        {
            try
            {
                if (!indexedNames.Contains(ScopeAssemblyName(fr.DeclaringType))) return null;
                var def = fr.Resolve();
                if (def is null) return null;
                string asmName = def.Module.Assembly.Name.Name;
                return targets.TryGetValue(asmName + ":" + def.MetadataToken.ToInt32(), out string? r) ? r : null;
            }
            catch { return null; }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddEdge(string fromRef, string? toRef, string kind, string? evidence)
        {
            if (string.IsNullOrEmpty(toRef) || fromRef == toRef) return;
            if (!seen.Add(fromRef + "\n" + toRef + "\n" + kind)) return;
            edges.Add(new IndexedEdge(fromRef, toRef, kind, evidence));
        }

        foreach (var la in loaded)
        {
            var module = la.Asm.MainModule;
            foreach (var type in la.Selected)
            {
                if (!la.Map.TryGetValue(type.MetadataToken.ToInt32(), out string? typeRef)) continue;
                if (type.BaseType is not null) AddEdge(typeRef, TypeTarget(type.BaseType), "inherits", "metadata");
                foreach (var iface in type.Interfaces)
                    AddEdge(typeRef, TypeTarget(iface.InterfaceType), "implements", "metadata");
            }
            foreach (var type in la.Selected)
            {
                foreach (var method in type.Methods)
                {
                    if (!method.HasBody)
                        continue;
                    if (method.IsConstructor || method.IsCompilerControlled || method.Name.StartsWith("<", StringComparison.Ordinal))
                        continue;
                    if (!la.Map.TryGetValue(method.MetadataToken.ToInt32(), out string? fromRef))
                        continue;
                    foreach (var instruction in method.Body.Instructions)
                    {
                        switch (instruction.OpCode.Code)
                        {
                            case Code.Call:
                            case Code.Callvirt:
                                if (instruction.Operand is MethodReference call && MethodTarget(call) is { } callRef)
                                {
                                    string edgeKind = callRef.Contains("#method:", StringComparison.Ordinal) ? "calls" : "references";
                                    AddEdge(fromRef, callRef, edgeKind, $"IL_{instruction.Offset:X4}");
                                }
                                break;
                            case Code.Ldftn:
                            case Code.Ldvirtftn:
                                if (instruction.Operand is MethodReference fn && MethodTarget(fn) is { } fnRef)
                                    AddEdge(fromRef, fnRef, "references", $"IL_{instruction.Offset:X4}");
                                break;
                            case Code.Ldfld:
                            case Code.Ldflda:
                            case Code.Stfld:
                            case Code.Ldsfld:
                            case Code.Ldsflda:
                            case Code.Stsfld:
                                if (instruction.Operand is FieldReference fieldRef && FieldTarget(fieldRef) is { } fieldTarget)
                                    AddEdge(fromRef, fieldTarget, "references", $"IL_{instruction.Offset:X4}");
                                break;
                        }
                    }
                }
            }
        }
        foreach (var la in loaded) la.Asm.Dispose();
        return edges;
    }

    private sealed record LoadedAssembly(
        AssemblyDefinition Asm,
        List<TypeDefinition> Selected,
        Dictionary<int, string> Map);
}
