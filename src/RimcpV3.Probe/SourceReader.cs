namespace RimcpV3.Probe;

/// <summary>Shared read path used by CLI and MCP tools: complete type source or full XML block.</summary>
public sealed record ReadPayload(
    string Ref,
    string Kind,
    string Name,
    string QName,
    string Signature,
    string SourceId,
    string? File,
    int? LineStart,
    string? Metadata,
    string? ContainingRef,
    string ContentKind,
    bool Decompiled,
    int ContentChars,
    bool Truncated,
    string Content);

public static class SourceReader
{
    public static ReadPayload Read(CatalogStore store, string reference)
    {
        var sym = store.LookupSymbol(reference) ?? throw new KeyNotFoundException($"Symbol ref not found: {reference}");

        string contentKind;
        string content;
        string? containingRef = null;
        bool decompiled;

        if (sym.Kind == "CsSourceFile" || sym.Ref.StartsWith("src:", StringComparison.Ordinal))
        {
            if (string.IsNullOrEmpty(sym.ContentText))
                throw new InvalidDataException($"Source file symbol {sym.Ref} has no stored content.");
            content = sym.ContentText;
            contentKind = "mod_source_file";
            decompiled = false;
        }
        else if (sym.Kind.StartsWith("Cs", StringComparison.Ordinal))
        {
            SymbolRecord typeSym;
            if (sym.ParentRef is not null)
            {
                containingRef = sym.ParentRef;
                typeSym = store.LookupSymbol(sym.ParentRef) ?? throw new InvalidDataException($"Parent type missing for {sym.Ref}");
            }
            else
            {
                typeSym = sym;
            }
            content = EnsureTypeSource(store, typeSym);
            contentKind = "full_type_source_decompiled";
            decompiled = true;
        }
        else
        {
            if (string.IsNullOrEmpty(sym.ContentText))
                throw new InvalidDataException($"Symbol {sym.Ref} has no stored XML content.");
            content = sym.ContentText;
            contentKind = sym.Kind == "XmlDef" ? "full_xml_def" : "full_xml_patch";
            decompiled = false;
        }

        return new ReadPayload(
            sym.Ref, sym.Kind, sym.Name, sym.QName, sym.Signature, sym.SourceId, sym.File, sym.LineStart,
            sym.MetadataJson, containingRef, contentKind, decompiled, content.Length, false, content);
    }

    public static string EnsureTypeSource(CatalogStore store, SymbolRecord typeSym)
    {
        if (!string.IsNullOrEmpty(typeSym.ContentText)) return typeSym.ContentText;
        string gameDir = store.GetMeta("game_dir") ?? throw new InvalidDataException("Catalog meta has no game_dir.");
        int bang = typeSym.Ref.IndexOf('!');
        if (bang < 0) throw new InvalidDataException($"Unexpected C# type ref: {typeSym.Ref}");
        string assemblyName = typeSym.Ref.StartsWith("cs:", StringComparison.Ordinal)
            ? typeSym.Ref[3..bang]
            : "Assembly-CSharp";
        var indexed = store.GetCodeAssemblies()
            .FirstOrDefault(a => string.Equals(a.Assembly, assemblyName, StringComparison.OrdinalIgnoreCase));
        string dll = !string.IsNullOrWhiteSpace(indexed?.Path) && File.Exists(indexed.Path)
            ? indexed.Path
            : ResolveAssemblyPath(gameDir, assemblyName);
        string fullName = typeSym.Ref[(bang + 1)..];
        bool gameDirDll = !string.IsNullOrWhiteSpace(gameDir)
            && Path.GetFullPath(Path.GetDirectoryName(dll)!).Equals(Path.GetFullPath(gameDir), StringComparison.OrdinalIgnoreCase);
        var code = gameDirDll ? new CodeIndexer(dll) : new CodeIndexer(dll, searchDirectories: store.GetCodeSearchDirectories());
        string source = code.DecompileTypeSource(fullName);
        store.SaveTypeSource(typeSym.Ref, source);
        return source;
    }

    private static string ResolveAssemblyPath(string gameDir, string assemblyName)
    {
        string fileName = assemblyName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? assemblyName
            : assemblyName + ".dll";
        string dll = Path.Combine(gameDir, fileName);
        if (File.Exists(dll)) return dll;
        // Old catalogs indexed only Assembly-CSharp; keep its explicit path behavior.
        string legacy = Path.Combine(gameDir, "Assembly-CSharp.dll");
        if (assemblyName.Equals("Assembly-CSharp", StringComparison.OrdinalIgnoreCase) && File.Exists(legacy))
            return legacy;
        throw new FileNotFoundException(
            $"Assembly '{fileName}' for C# type source not found under the catalog game_dir ({gameDir}).", dll);
    }
}
