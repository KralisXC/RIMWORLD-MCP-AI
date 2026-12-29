using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RimcpV3.Probe;

public sealed record SourceRebuildResult(
    string SourceId,
    string PackageId,
    string Name,
    string Kind,
    int XmlFiles,
    int CodeAssemblies,
    int SourceFiles,
    int Symbols,
    int Edges,
    double ElapsedSeconds,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Rebuild one complete source (all selected XML plus, for Mods, all DLLs and
/// raw .cs files) into the working catalog. For a layered catalog this writes
/// a full replacement into the overlay; the base pack is not modified. This
/// replaces XML-only incremental patching for the dashboard workflow.
/// </summary>
public static class SingleSourceRebuilder
{
    public static SourceRebuildResult Rebuild(CatalogStore store, ModStatusOptions opt, string sourceId)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ctx = ModStatusInspector.ResolveCurrentSources(store, opt);
        var target = ctx.Sources.FirstOrDefault(r =>
            r.Source.SourceId.Equals(sourceId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(r.Source.PackageId, sourceId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Source '{sourceId}' was not found in the currently selected directories.");

        var src = target.Source;
        bool isOfficial = src.Kind.Equals("official", StringComparison.OrdinalIgnoreCase);
        var files = new List<IndexedFile>();
        var symbols = new List<IndexedSymbol>();
        var edges = new List<IndexedEdge>();
        var warnings = new List<string>();
        int xmlCount = 0;

        // XML: parse everything first and abort before touching the catalog if
        // any selected file is malformed, so a bad update never destroys the
        // previously indexed copy of this source.
        foreach (string xmlFile in target.XmlFiles)
        {
            string rel = Rel(src.RootPath, xmlFile);
            if (!File.Exists(xmlFile)) { warnings.Add($"selected XML disappeared while rebuilding: {rel}"); continue; }
            var parsed = XmlIndexer.ParseFile(xmlFile, rel, src.SourceId);
            if (parsed.Warnings.Count > 0)
                throw new InvalidOperationException($"Rebuild aborted; XML parse failed for {rel}: {parsed.Warnings[0]}");
            files.Add(new IndexedFile(src.SourceId, rel, xmlFile, Sha256File(xmlFile), new FileInfo(xmlFile).Length, "xml"));
            symbols.AddRange(parsed.Symbols);
            xmlCount++;
        }

        var existingCode = store.GetCodeAssemblies();
        var newCode = new List<CodeAssemblyInfo>();
        int codeAssemblies = 0;
        int sourceFiles = 0;
        if (!isOfficial)
        {
            ModCodeFiles codeFiles;
            try { codeFiles = ModCodeCollector.Collect(src.RootPath, src.SelectedFolders); }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Mod code scan failed: " + ex.Message, ex);
            }

            // Snapshot every collected code file (even files skipped below) so
            // the dashboard's drift detection matches what is on disk.
            foreach (string dllPath in codeFiles.DllPaths)
                files.Add(new IndexedFile(src.SourceId, Rel(src.RootPath, dllPath), dllPath,
                    Sha256File(dllPath), new FileInfo(dllPath).Length, "dll"));
            foreach (string csPath in codeFiles.SourceFiles)
                files.Add(new IndexedFile(src.SourceId, Rel(src.RootPath, csPath), csPath,
                    Sha256File(csPath), new FileInfo(csPath).Length, "source"));

            var namesInOtherSources = new HashSet<string>(
                existingCode.Where(a => !a.SourceId.Equals(src.SourceId, StringComparison.OrdinalIgnoreCase))
                    .Select(a => a.Assembly), StringComparer.OrdinalIgnoreCase);
            var intraEdges = new List<IndexedEdge>();
            foreach (string dllPath in codeFiles.DllPaths)
            {
                string simpleName;
                try { simpleName = AssemblyName.GetAssemblyName(dllPath).Name ?? Path.GetFileNameWithoutExtension(dllPath); }
                catch (Exception ex)
                {
                    warnings.Add($"not a readable managed assembly, skipped: {Path.GetFileName(dllPath)} ({ex.Message})");
                    continue;
                }
                if (namesInOtherSources.Contains(simpleName) || newCode.Any(a => a.Assembly.Equals(simpleName, StringComparison.OrdinalIgnoreCase)))
                {
                    warnings.Add($"assembly skipped (duplicate name or duplicate in this Mod): {simpleName}");
                    continue;
                }
                try
                {
                    var code = new CodeIndexer(dllPath, src.SourceId, publicApiOnly: false, gameNamespacesOnly: false,
                        includeNonPublicTypes: true, includeNestedTypes: true);
                    symbols.AddRange(code.EnumerateSymbols());
                    intraEdges.AddRange(code.EnumerateEdges());
                    newCode.Add(new CodeAssemblyInfo(code.AssemblyName, src.SourceId, dllPath, "mod_assembly"));
                    codeAssemblies++;
                }
                catch (Exception ex)
                {
                    warnings.Add($"code index failed for {Path.GetFileName(dllPath)}: {ex.Message}");
                }
            }
            foreach (string csPath in codeFiles.SourceFiles)
            {
                string rel = Rel(src.RootPath, csPath);
                try
                {
                    var fi = new FileInfo(csPath);
                    if (fi.Length > 2L * 1024 * 1024)
                    {
                        warnings.Add($"mod source file skipped (>2 MiB): {rel}");
                        continue;
                    }
                    string text = File.ReadAllText(csPath);
                    string dir = (Path.GetDirectoryName(rel) ?? string.Empty).Replace('\\', '/');
                    int lines = text.Length == 0 ? 1 : text.Count(c => c == '\n') + 1;
                    string reference = $"src:{src.SourceId}!{rel}";
                    string metadata = JsonSerializer.Serialize(new { kind = "mod_source_file", sourceId = src.SourceId, path = csPath, bytes = fi.Length });
                    symbols.Add(new IndexedSymbol(reference, "CsSourceFile", src.SourceId, Path.GetFileName(csPath), dir,
                        $"// mod source file {rel}", rel, 1, lines, null, metadata, text, text));
                    sourceFiles++;
                }
                catch (Exception ex)
                {
                    warnings.Add($"mod source index failed for {rel}: {ex.Message}");
                }
            }
            edges = intraEdges;
        }

        var updatedCode = existingCode
            .Where(a => !a.SourceId.Equals(src.SourceId, StringComparison.OrdinalIgnoreCase))
            .Concat(newCode).ToList();

        // Recompute static edges for the replaced assemblies alongside all
        // indexed assemblies, keeping only outgoing edges of this source.
        if (newCode.Count > 0)
        {
            try
            {
                var inputs = new List<CodeAssemblyInput>();
                foreach (var a in updatedCode)
                {
                    if (!File.Exists(a.Path)) continue;
                    bool engine = a.Kind.Equals("game_engine", StringComparison.OrdinalIgnoreCase);
                    bool game = a.Kind.Equals("game_assembly", StringComparison.OrdinalIgnoreCase);
                    inputs.Add(new CodeAssemblyInput(a.Path, a.SourceId, engine, game, !game, true));
                }
                var searchDirs = new List<string> { ctx.GameDir };
                foreach (var a in updatedCode)
                {
                    string? dir = Path.GetDirectoryName(a.Path);
                    if (!string.IsNullOrWhiteSpace(dir)) searchDirs.Add(dir);
                }
                var targetAssemblies = new HashSet<string>(newCode.Select(a => a.Assembly), StringComparer.OrdinalIgnoreCase);
                string[] prefixes = targetAssemblies.Select(a => $"cs:{a}!").ToArray();
                var allEdges = CrossAssemblyGraph.Build(inputs, searchDirs);
                edges = allEdges.Where(e => prefixes.Any(p => e.FromRef.StartsWith(p, StringComparison.Ordinal))).ToList();
            }
            catch (Exception ex)
            {
                warnings.Add("cross-assembly edge rebuild failed; kept intra-assembly edges: " + ex.Message);
            }
        }

        var meta = new Dictionary<string, string>();
        if (!isOfficial)
        {
            meta["code_assemblies"] = JsonSerializer.Serialize(updatedCode,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }

        store.ReplaceSourceFull(src, target.Source.Status == "indexed" ? "indexed" : target.Source.Status,
            warnings, target.XmlFiles.Count, xmlCount, files, symbols, edges, meta);
        store.Checkpoint();
        sw.Stop();
        return new SourceRebuildResult(src.SourceId, src.PackageId ?? src.SourceId, src.Name, src.Kind,
            xmlCount, codeAssemblies, sourceFiles, symbols.Count, edges.Count,
            Math.Round(sw.Elapsed.TotalSeconds, 2), warnings.Distinct(StringComparer.Ordinal).ToList());
    }

    private static string Rel(string root, string full)
        => Path.GetRelativePath(root, full).Replace('\\', '/');

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
