using System.Text.Json;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace RimcpV3.Probe;

/// <summary>
/// Reads current game-code metadata directly from the compiled assembly with
/// Mono.Cecil. Full C# source is decompiled lazily and cached by the catalog.
/// Phase 1 indexes top-level RimWorld/Verse/LudeonTK types (not nested types yet).
/// </summary>
public sealed class CodeIndexer
{
    private readonly string _dllPath;
    private readonly string _assemblyName;
    private readonly string _sourceId;
    private readonly bool _publicApiOnly;
    private readonly bool _gameNamespacesOnly;
    private readonly bool _includeNonPublicTypes;
    private readonly IReadOnlyList<string> _searchDirectories;
    private readonly bool _includeNestedTypes;

    public CodeIndexer(string dllPath, string? sourceId = null, bool publicApiOnly = false, bool gameNamespacesOnly = true,
        bool includeNonPublicTypes = false, IReadOnlyList<string>? searchDirectories = null, bool includeNestedTypes = false)
    {
        _dllPath = Path.GetFullPath(dllPath);
        using var asm = AssemblyDefinition.ReadAssembly(_dllPath, new ReaderParameters { ReadSymbols = false });
        _assemblyName = asm.Name.Name;
        _sourceId = sourceId ?? "game.assembly-csharp";
        _publicApiOnly = publicApiOnly;
        _gameNamespacesOnly = gameNamespacesOnly;
        _includeNonPublicTypes = includeNonPublicTypes;
        _searchDirectories = searchDirectories ?? Array.Empty<string>();
        _includeNestedTypes = includeNestedTypes;
    }

    public string AssemblyName => _assemblyName;
    public string SourceIdValue => _sourceId;

    public IEnumerable<IndexedSymbol> EnumerateSymbols()
    {
        using var asm = AssemblyDefinition.ReadAssembly(_dllPath, new ReaderParameters { ReadSymbols = false });
        foreach (var type in FlattenTypes(asm.MainModule.Types))
        {
            if (!IsSelectedType(type)) continue;

            string typeRef = TypeRef(type);
            string kind = TypeKind(type);
            string effectiveNamespace = EffectiveNamespace(type);
            string typeQName = type.IsNested ? (type.DeclaringType?.FullName ?? effectiveNamespace) : effectiveNamespace;
            string baseType = type.BaseType?.FullName ?? string.Empty;
            string typeSignature = $"{type.FullName} : {baseType}";
            string typeMeta = JsonSerializer.Serialize(new
            {
                assembly = _assemblyName,
                metadataToken = type.MetadataToken.ToInt32(),
                @namespace = effectiveNamespace,
                declaringType = type.DeclaringType?.FullName,
                baseType,
                isAbstract = type.IsAbstract,
                isSealed = type.IsSealed,
                isNested = type.IsNested,
                sourceKind = "decompiled_on_read",
            });
            yield return new IndexedSymbol(
                Ref: typeRef,
                Kind: kind,
                SourceId: _sourceId,
                Name: type.Name,
                QName: typeQName,
                Signature: typeSignature,
                File: null,
                LineStart: null,
                LineEnd: null,
                ParentRef: null,
                MetadataJson: typeMeta,
                ContentText: null,
                FtsBody: $"{type.FullName} {baseType} {type.Namespace}");

            foreach (var field in type.Fields)
            {
                if (!IncludeField(field)) continue;
                string accessibility = Accessibility(field);
                string modifiers = (field.IsStatic ? "static " : string.Empty) + (field.IsLiteral ? "const " : string.Empty) + (field.IsInitOnly ? "readonly " : string.Empty);
                string sig = $"{type.FullName}.{accessibility} {modifiers}{field.FieldType.FullName} {field.Name}";
                string meta = JsonSerializer.Serialize(new
                {
                    assembly = _assemblyName,
                    metadataToken = field.MetadataToken.ToInt32(),
                    declaringType = type.FullName,
                    fieldType = field.FieldType.FullName,
                    isStatic = field.IsStatic,
                    isLiteral = field.IsLiteral,
                    isInitOnly = field.IsInitOnly,
                    accessibility,
                });
                yield return new IndexedSymbol(
                    Ref: $"{typeRef}#field:{field.Name}",
                    Kind: "CsField",
                    SourceId: _sourceId,
                    Name: field.Name,
                    QName: type.FullName,
                    Signature: sig,
                    File: null,
                    LineStart: null,
                    LineEnd: null,
                    ParentRef: typeRef,
                    MetadataJson: meta,
                    ContentText: null,
                    FtsBody: sig);
            }

            foreach (var property in type.Properties)
            {
                if (!IncludeProperty(property)) continue;
                string accessibility = Accessibility(property.GetMethod ?? property.SetMethod);
                string modifiers = property.GetMethod?.IsStatic == true || property.SetMethod?.IsStatic == true ? "static " : string.Empty;
                string sig = $"{type.FullName}.{accessibility} {modifiers}{property.PropertyType.FullName} {property.Name}";
                string meta = JsonSerializer.Serialize(new
                {
                    assembly = _assemblyName,
                    metadataToken = property.MetadataToken.ToInt32(),
                    declaringType = type.FullName,
                    propertyType = property.PropertyType.FullName,
                    hasGetter = property.GetMethod is not null,
                    hasSetter = property.SetMethod is not null,
                    accessibility,
                });
                yield return new IndexedSymbol(
                    Ref: PropertyRef(type, property),
                    Kind: "CsProperty",
                    SourceId: _sourceId,
                    Name: property.Name,
                    QName: type.FullName,
                    Signature: sig,
                    File: null,
                    LineStart: null,
                    LineEnd: null,
                    ParentRef: typeRef,
                    MetadataJson: meta,
                    ContentText: null,
                    FtsBody: sig);
            }

            foreach (var method in type.Methods)
            {
                if (!IncludeMethod(method)) continue;
                string accessibility = Accessibility(method);
                string modifiers = (method.IsStatic ? "static " : string.Empty) + (method.IsAbstract ? "abstract " : string.Empty) + (method.IsVirtual ? "virtual " : string.Empty);
                string paramList = string.Join(",", method.Parameters.Select(p => p.ParameterType.FullName));
                string displayParams = string.Join(", ", method.Parameters.Select(p => $"{p.ParameterType.FullName} {p.Name}"));
                string sig = $"{type.FullName}.{accessibility} {modifiers}{method.ReturnType.FullName} {method.Name}({displayParams})";
                string meta = JsonSerializer.Serialize(new
                {
                    assembly = _assemblyName,
                    metadataToken = method.MetadataToken.ToInt32(),
                    declaringType = type.FullName,
                    returnType = method.ReturnType.FullName,
                    parameterTypes = method.Parameters.Select(p => p.ParameterType.FullName).ToArray(),
                    isStatic = method.IsStatic,
                    isVirtual = method.IsVirtual,
                    isAbstract = method.IsAbstract,
                    accessibility,
                });
                yield return new IndexedSymbol(
                    // Conversion operators (op_Implicit/op_Explicit) can differ
                    // only by return type, so the return type is part of this
                    // public reference. For ordinary overloads it is redundant
                    // but harmless and keeps the ref deterministic.
                    Ref: MethodRef(type, method),
                    Kind: "CsMethod",
                    SourceId: _sourceId,
                    Name: method.Name,
                    QName: type.FullName,
                    Signature: sig,
                    File: null,
                    LineStart: null,
                    LineEnd: null,
                    ParentRef: typeRef,
                    MetadataJson: meta,
                    ContentText: null,
                    FtsBody: sig);
            }

            foreach (var evt in type.Events)
            {
                if (!IncludeEvent(evt)) continue;
                string sig = $"{type.FullName}.event {evt.EventType.FullName} {evt.Name}";
                string meta = JsonSerializer.Serialize(new
                {
                    assembly = _assemblyName,
                    metadataToken = evt.MetadataToken.ToInt32(),
                    declaringType = type.FullName,
                    eventType = evt.EventType.FullName,
                });
                yield return new IndexedSymbol(
                    Ref: EventRef(type, evt),
                    Kind: "CsEvent",
                    SourceId: _sourceId,
                    Name: evt.Name,
                    QName: type.FullName,
                    Signature: sig,
                    File: null,
                    LineStart: null,
                    LineEnd: null,
                    ParentRef: typeRef,
                    MetadataJson: meta,
                    ContentText: null,
                    FtsBody: sig);
            }
        }
    }

    /// <summary>Decompile the complete top-level type using the current DLL.</summary>
    public string DecompileTypeSource(string fullTypeName)
    {
        var settings = new DecompilerSettings
        {
            ThrowOnAssemblyResolveErrors = false,
        };
        var decompiler = CreateDecompiler(settings);
        string source = decompiler.DecompileTypeAsString(ParseFullTypeName(fullTypeName));
        if (string.IsNullOrWhiteSpace(source))
            throw new InvalidOperationException($"Decompiler returned empty source for {fullTypeName}.");
        return source;
    }

    /// <summary>
    /// Decompile many top-level types with one CSharpDecompiler instance so the
    /// type system/assembly resolver is built once. A failed type is reported
    /// and skipped instead of aborting the whole batch.
    /// </summary>
    public (Dictionary<string, string> Sources, List<string> Failures) DecompileTypeSources(IEnumerable<string> fullTypeNames)
    {
        var settings = new DecompilerSettings
        {
            ThrowOnAssemblyResolveErrors = false,
        };
        var decompiler = CreateDecompiler(settings);
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        var failures = new List<string>();
        foreach (string fullTypeName in fullTypeNames)
        {
            try
            {
                string source = decompiler.DecompileTypeAsString(ParseFullTypeName(fullTypeName));
                if (string.IsNullOrWhiteSpace(source))
                    failures.Add($"{fullTypeName}: decompiler returned empty source");
                else
                    sources[fullTypeName] = source;
            }
            catch (Exception ex)
            {
                failures.Add($"{fullTypeName}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        return (sources, failures);
    }

    private CSharpDecompiler CreateDecompiler(DecompilerSettings settings)
    {
        if (_searchDirectories.Count == 0)
            return new CSharpDecompiler(_dllPath, settings);
        var resolver = new UniversalAssemblyResolver(_dllPath, false, null);
        foreach (string dir in _searchDirectories)
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) resolver.AddSearchDirectory(dir);
        return new CSharpDecompiler(_dllPath, resolver, settings);
    }

    /// <summary>Parse "Ns.Outer/Inner/Nested`1" style metadata type names for the decompiler.</summary>
    private static FullTypeName ParseFullTypeName(string fullTypeName)
        => new FullTypeName(fullTypeName.Replace('/', '+'));

    private static IEnumerable<TypeDefinition> FlattenTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (var type in types)
        {
            yield return type;
            foreach (var nested in FlattenTypes(type.NestedTypes)) yield return nested;
        }
    }

    private static string EffectiveNamespace(TypeDefinition type)
        => !string.IsNullOrEmpty(type.Namespace) ? type.Namespace : (type.DeclaringType != null ? EffectiveNamespace(type.DeclaringType) : string.Empty);

    /// <summary>
    /// Extract static C# relationships from the current compiled assembly.
    /// Only references whose target is also an indexed top-level type/member in
    /// this assembly are emitted. Virtual/interface calls keep the declared
    /// contract as target; this is static evidence, not a runtime call graph.
    /// </summary>
    public IEnumerable<IndexedEdge> EnumerateEdges()
    {
        using var asm = AssemblyDefinition.ReadAssembly(_dllPath, new ReaderParameters { ReadSymbols = false });
        var module = asm.MainModule;
        var selectedTypes = GetSelectedTypes(module);
        var tokenToRef = BuildRefTokenMap(asm, selectedTypes);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<IndexedEdge>();

        void AddEdge(string fromRef, string? toRef, string kind, string? evidence)
        {
            if (string.IsNullOrEmpty(toRef) || fromRef == toRef) return;
            if (!seen.Add(fromRef + "\n" + toRef + "\n" + kind)) return;
            results.Add(new IndexedEdge(fromRef, toRef, kind, evidence));
        }

        foreach (var type in selectedTypes)
        {
            string typeRef = TypeRef(type);
            if (type.BaseType is not null)
                AddEdge(typeRef, ResolveTypeRef(type.BaseType, module, tokenToRef), "inherits", "metadata");
            foreach (var iface in type.Interfaces)
                AddEdge(typeRef, ResolveTypeRef(iface.InterfaceType, module, tokenToRef), "implements", "metadata");
        }

        foreach (var type in selectedTypes)
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody) continue;
                if (method.IsConstructor || method.IsCompilerControlled || method.Name.StartsWith("<", StringComparison.Ordinal)) continue;
                int ownerToken = method.MetadataToken.ToInt32();
                if (!tokenToRef.TryGetValue(ownerToken, out string? fromRef)) continue;

                foreach (var instruction in method.Body.Instructions)
                {
                    switch (instruction.OpCode.Code)
                    {
                        case Code.Call:
                        case Code.Callvirt:
                            if (instruction.Operand is MethodReference call && ResolveMethod(call, module) is { } md
                                && tokenToRef.TryGetValue(md.MetadataToken.ToInt32(), out string? callRef))
                            {
                                string edgeKind = callRef.Contains("#method:", StringComparison.Ordinal) ? "calls" : "references";
                                AddEdge(fromRef, callRef, edgeKind, $"IL_{instruction.Offset:X4}");
                            }
                            break;
                        case Code.Ldftn:
                        case Code.Ldvirtftn:
                            if (instruction.Operand is MethodReference fn && ResolveMethod(fn, module) is { } fmd
                                && tokenToRef.TryGetValue(fmd.MetadataToken.ToInt32(), out string? fnRef))
                                AddEdge(fromRef, fnRef, "references", $"IL_{instruction.Offset:X4}");
                            break;
                        case Code.Ldfld:
                        case Code.Ldflda:
                        case Code.Stfld:
                        case Code.Ldsfld:
                        case Code.Ldsflda:
                        case Code.Stsfld:
                            if (instruction.Operand is FieldReference fieldRef && ResolveField(fieldRef, module) is { } fd
                                && tokenToRef.TryGetValue(fd.MetadataToken.ToInt32(), out string? targetField))
                                AddEdge(fromRef, targetField, "references", $"IL_{instruction.Offset:X4}");
                            break;
                    }
                }
            }
        }
        return results;
    }

    private static bool IsIndexableMethod(MethodDefinition method)
    {
        if (method.Name.StartsWith("<", StringComparison.Ordinal)) return false;
        if (method.IsConstructor || method.IsCompilerControlled) return false;
        if (method.IsGetter || method.IsSetter || method.IsAddOn || method.IsRemoveOn || method.IsFire) return false;
        return true;
    }

    private bool IsSelectedType(TypeDefinition type)
    {
        if (type.IsNested && !_includeNestedTypes) return false;
        if (type.Name.StartsWith("<", StringComparison.Ordinal) || type.Name.Contains('<') || type.Name.Contains('>') || type.Name == "<Module>") return false;
        for (var declaring = type.DeclaringType; declaring != null; declaring = declaring.DeclaringType)
        {
            if (declaring.Name.StartsWith("<", StringComparison.Ordinal) || declaring.Name.Contains('<')) return false;
        }
        if (_publicApiOnly && !_includeNonPublicTypes && !(type.IsPublic || type.IsNestedPublic)) return false;
        if (_gameNamespacesOnly)
        {
            string ns = EffectiveNamespace(type);
            if (string.IsNullOrEmpty(ns) || !IsGameNamespace(ns)) return false;
        }
        return true;
    }

    public List<TypeDefinition> GetSelectedTypes(ModuleDefinition module)
        => FlattenTypes(module.Types).Where(IsSelectedType).ToList();

    public Dictionary<int, string> BuildRefTokenMap(AssemblyDefinition asm, List<TypeDefinition>? selectedTypes = null)
    {
        var map = new Dictionary<int, string>();
        selectedTypes ??= GetSelectedTypes(asm.MainModule);
        foreach (var type in selectedTypes)
        {
            map[type.MetadataToken.ToInt32()] = TypeRef(type);
            foreach (var field in type.Fields)
            {
                if (!IncludeField(field)) continue;
                map[field.MetadataToken.ToInt32()] = FieldRef(type, field);
            }
            foreach (var property in type.Properties)
            {
                if (!IncludeProperty(property)) continue;
                string reference = PropertyRef(type, property);
                if (property.GetMethod is not null) map[property.GetMethod.MetadataToken.ToInt32()] = reference;
                if (property.SetMethod is not null) map[property.SetMethod.MetadataToken.ToInt32()] = reference;
            }
            foreach (var evt in type.Events)
            {
                if (!IncludeEvent(evt)) continue;
                string reference = EventRef(type, evt);
                if (evt.AddMethod is not null) map[evt.AddMethod.MetadataToken.ToInt32()] = reference;
                if (evt.RemoveMethod is not null) map[evt.RemoveMethod.MetadataToken.ToInt32()] = reference;
                if (evt.InvokeMethod is not null) map[evt.InvokeMethod.MetadataToken.ToInt32()] = reference;
            }
            foreach (var method in type.Methods)
            {
                if (!IncludeMethod(method)) continue;
                map[method.MetadataToken.ToInt32()] = MethodRef(type, method);
            }
        }
        return map;
    }

    private bool IncludeField(FieldDefinition field)
    {
        if (field.Name.Contains('<') || field.Name.Contains('>')) return false;
        return !_publicApiOnly || field.IsPublic;
    }

    private bool IncludeProperty(PropertyDefinition property)
    {
        if (!_publicApiOnly) return true;
        return property.GetMethod?.IsPublic == true || property.SetMethod?.IsPublic == true;
    }

    private bool IncludeMethod(MethodDefinition method)
        => IsIndexableMethod(method) && (!_publicApiOnly || method.IsPublic);

    private bool IncludeEvent(EventDefinition evt)
    {
        if (!_publicApiOnly) return true;
        return evt.AddMethod?.IsPublic == true || evt.RemoveMethod?.IsPublic == true || evt.InvokeMethod?.IsPublic == true;
    }

    private string TypeRef(TypeDefinition type) => $"cs:{_assemblyName}!{type.FullName}";

    private string FieldRef(TypeDefinition type, FieldDefinition field) => $"{TypeRef(type)}#field:{field.Name}";

    private string PropertyRef(TypeDefinition type, PropertyDefinition property)
    {
        string parameters = string.Join(",", (property.GetMethod ?? property.SetMethod)?.Parameters.Select(p => p.ParameterType.FullName) ?? Array.Empty<string>());
        string slug = parameters.Length == 0 ? property.Name : $"{property.Name}({parameters})";
        return $"{TypeRef(type)}#prop:{slug}";
    }

    private string EventRef(TypeDefinition type, EventDefinition evt) => $"{TypeRef(type)}#event:{evt.Name}";

    private string MethodRef(TypeDefinition type, MethodDefinition method)
    {
        string parameters = string.Join(",", method.Parameters.Select(p => p.ParameterType.FullName));
        string genericSuffix = method.HasGenericParameters ? "`" + method.GenericParameters.Count : string.Empty;
        // Return type is included because conversion operators can differ only by return type.
        return $"{TypeRef(type)}#method:{method.Name}{genericSuffix}({parameters})->{method.ReturnType.FullName}";
    }

    private static string? ResolveTypeRef(TypeReference reference, ModuleDefinition module, Dictionary<int, string> tokenToRef)
    {
        try
        {
            var def = reference.Resolve();
            if (def is null || def.Module != module) return null;
            return tokenToRef.TryGetValue(def.MetadataToken.ToInt32(), out string? value) ? value : null;
        }
        catch
        {
            return null;
        }
    }

    private static MethodDefinition? ResolveMethod(MethodReference reference, ModuleDefinition module)
    {
        try
        {
            MethodReference element = reference is GenericInstanceMethod generic ? generic.ElementMethod : reference;
            var def = element.Resolve();
            return def is not null && def.Module == module ? def : null;
        }
        catch
        {
            return null;
        }
    }

    private static FieldDefinition? ResolveField(FieldReference reference, ModuleDefinition module)
    {
        try
        {
            var def = reference.Resolve();
            return def is not null && def.Module == module ? def : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsGameNamespace(string ns)
        => ns.Equals("RimWorld", StringComparison.Ordinal) || ns.StartsWith("RimWorld.", StringComparison.Ordinal)
        || ns.Equals("Verse", StringComparison.Ordinal) || ns.StartsWith("Verse.", StringComparison.Ordinal)
        || ns.Equals("LudeonTK", StringComparison.Ordinal) || ns.StartsWith("LudeonTK.", StringComparison.Ordinal);

    private static string TypeKind(TypeDefinition type)
    {
        if (type.IsInterface) return "CsInterface";
        if (type.IsEnum) return "CsEnum";
        if (type.IsValueType) return "CsStruct";
        return "CsClass";
    }

    private static string Accessibility(ICustomAttributeProvider? member)
        => member switch
        {
            FieldDefinition f => Accessibility(f.IsPublic, f.IsFamily, f.IsFamilyOrAssembly, f.IsAssembly),
            MethodDefinition m => Accessibility(m.IsPublic, m.IsFamily, m.IsFamilyOrAssembly, m.IsAssembly),
            _ => "internal",
        };

    private static string Accessibility(bool isPublic, bool isFamily, bool isFamilyOrAssembly, bool isAssembly)
    {
        if (isPublic) return "public";
        if (isFamily) return "protected";
        if (isFamilyOrAssembly) return "protected internal";
        if (isAssembly) return "internal";
        return "private";
    }
}
