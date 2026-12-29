using System.Diagnostics;
using System.Text.RegularExpressions;

namespace RimcpV3.Probe;

public sealed record HydrationReport(
    string SourceRoot,
    int FilesScanned,
    int TypesParsed,
    int HydratedTypes,
    int SkippedExisting,
    int MissingTypeRefs,
    int DuplicateTypes,
    int UnparseableFiles,
    bool Overwrite,
    IReadOnlyList<string> Warnings,
    double ElapsedSeconds,
    double PeakWorkingSetMb,
    long DbBytes,
    bool FtsAvailable)
{
    public string Mode { get; init; } = "dnspy_source_tree";
    public int AttemptedTypes { get; init; }
    public int DecompileFailures { get; init; }
    public string? SourceId { get; init; }
    public string? AssemblyName { get; init; }
}

/// <summary>
/// Phase-4 source warm-up: maps a dnSpy-exported source tree (one C# file per
/// top-level type) back to catalog type symbols and fills full type source
/// plus FTS bodies. Mapping is semantic, not just filename: generic types get
/// their metadata arity (e.g. ThingOwner.cs -> Verse.ThingOwner`1 while
/// ThingOwner.2.cs -> Verse.ThingOwner).
/// </summary>
public static class SourceHydrator
{
    private static readonly Regex NamespaceRx = new(
        @"^[ \t]*namespace\s+([A-Za-z_][A-Za-z0-9_.]*)\s*([{;])",
        RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex TypeLineRx = new(
        @"^(?<indent>[ \t]*)(?:(?:public|internal|private|protected|static|abstract|sealed|partial|unsafe|new|readonly|ref|file)\s+)*(?<kind>class|struct|interface|enum)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?<generic><[^>\r\n]*>)?",
        RegexOptions.Compiled);
    private static readonly Regex DelegateLineRx = new(
        @"^(?<indent>[ \t]*)(?:(?:public|internal|private|protected|unsafe|new)\s+)*delegate\s+[^;=\r\n]*?\b(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?<generic><[^>\r\n]*>)?\s*\(",
        RegexOptions.Compiled);

    public static HydrationReport Hydrate(CatalogStore store, string sourceRoot, bool overwrite)
    {
        var sw = Stopwatch.StartNew();
        string root = Path.GetFullPath(sourceRoot);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Hydration source directory not found: " + root);

        int filesScanned = 0, unparseable = 0, duplicates = 0;
        var byFullName = new Dictionary<string, string>(StringComparer.Ordinal);
        var warnings = new List<string>();

        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                     .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            filesScanned++;
            string text;
            try { text = File.ReadAllText(file); }
            catch (Exception ex)
            {
                unparseable++;
                if (warnings.Count < 12) warnings.Add($"read failed: {file}: {ex.Message}");
                continue;
            }

            Match nsMatch = NamespaceRx.Match(text);
            if (!nsMatch.Success)
            {
                unparseable++;
                continue;
            }
            string ns = nsMatch.Groups[1].Value;

            // A dnSpy file can contain nested types after the top-level type.
            // The top-level declaration has the smallest indentation.
            var candidates = new List<(int Indent, string Name, int Arity)>();
            foreach (string line in text.Split('\n'))
            {
                Match m = TypeLineRx.Match(line);
                if (!m.Success) m = DelegateLineRx.Match(line);
                if (!m.Success) continue;
                string indent = m.Groups["indent"].Value;
                int indentScore = indent.Sum(c => c == '\t' ? 4 : 1);
                string generic = m.Groups["generic"].Success ? m.Groups["generic"].Value : string.Empty;
                int arity = 0;
                if (generic.Length >= 2)
                {
                    string inside = generic[1..^1];
                    int depth = 0, commas = 0;
                    foreach (char c in inside)
                    {
                        if (c == '<') depth++;
                        else if (c == '>') depth--;
                        else if (c == ',' && depth == 0) commas++;
                    }
                    arity = commas + 1;
                }
                candidates.Add((indentScore, m.Groups["name"].Value, arity));
            }
            if (candidates.Count == 0)
            {
                unparseable++;
                if (warnings.Count < 12) warnings.Add($"no top-level type declaration: {file}");
                continue;
            }
            int minIndent = candidates.Min(c => c.Indent);
            var chosen = candidates.First(c => c.Indent == minIndent);
            string fullName = $"{ns}.{chosen.Name}" + (chosen.Arity > 0 ? "`" + chosen.Arity : string.Empty);

            if (byFullName.ContainsKey(fullName))
            {
                duplicates++;
                if (warnings.Count < 12) warnings.Add($"duplicate type [{fullName}] in {file}; first occurrence kept");
                continue;
            }
            byFullName[fullName] = text;
        }

        var (hydrated, skipped, missing) = store.HydrateTypes(byFullName, overwrite);
        store.SetMeta("hydrated_types", hydrated.ToString());
        store.SetMeta("hydrated_at", DateTimeOffset.UtcNow.ToString("O"));
        store.SetMeta("hydrated_mode", "dnspy_source_tree");
        store.Checkpoint();
        sw.Stop();
        long dbBytes = store.DatabaseBytes();
        var allWarnings = warnings.Concat(missing.Take(12).Select(n => $"type not in catalog: {n}")).ToList();
        return new HydrationReport(
            root, filesScanned, byFullName.Count, hydrated, skipped, missing.Count, duplicates, unparseable, overwrite,
            allWarnings, Math.Round(sw.Elapsed.TotalSeconds, 2),
            Math.Round(Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0, 1), dbBytes, store.FtsAvailable)
        {
            Mode = "dnspy_source_tree",
            AttemptedTypes = byFullName.Count,
        };
    }

    /// <summary>
    /// Phase-9 one-step warm-up: decompile the catalog's indexed top-level game
    /// types directly from the current Assembly-CSharp.dll (no external dnSpy
    /// source tree). Only types whose merged catalog row has no full source are
    /// decompiled unless overwrite is set. In layered mode the overrides are
    /// written to the overlay and the base pack stays untouched.
    /// </summary>
    public static HydrationReport HydrateFromAssembly(CatalogStore store, string dllPath, bool overwrite)
    {
        var sw = Stopwatch.StartNew();
        string full = Path.GetFullPath(dllPath);
        if (!File.Exists(full)) throw new FileNotFoundException("Game assembly not found for decompilation.", full);

        var code = new CodeIndexer(full);
        string expectedFileName = code.AssemblyName + ".dll";
        string sourceId;
        string mode;
        var entry = store.GetCodeAssemblies()
            .FirstOrDefault(a => string.Equals(a.Assembly, code.AssemblyName, StringComparison.OrdinalIgnoreCase));
        if (entry is not null)
        {
            sourceId = entry.SourceId;
            mode = entry.Kind switch
            {
                "game_engine" => "game_engine_dll",
                "mod_assembly" => "mod_assembly_dll",
                _ => "game_assembly_dll",
            };
        }
        else
        {
            var codeSources = store.ListSources()
                .Where(s => s.Kind.Equals("game_assembly", StringComparison.OrdinalIgnoreCase)
                            || s.Kind.Equals("game_engine", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var sourceRow = codeSources.FirstOrDefault(s => string.Equals(s.Name, expectedFileName, StringComparison.OrdinalIgnoreCase))
                ?? codeSources.FirstOrDefault(s => s.Kind.Equals("game_assembly", StringComparison.OrdinalIgnoreCase)
                                                   && code.AssemblyName.Equals("Assembly-CSharp", StringComparison.OrdinalIgnoreCase));
            if (sourceRow is null)
                throw new InvalidOperationException(
                    $"Assembly name mismatch: catalog has no indexed source for assembly '{code.AssemblyName}'. " +
                    "Use the game's Assembly-CSharp.dll or build/pack with --include-engine/--include-mod-code.");
            sourceId = sourceRow.SourceId;
            mode = sourceRow.Kind.Equals("game_engine", StringComparison.OrdinalIgnoreCase)
                ? "game_engine_dll" : "game_assembly_dll";
        }

        var (total, targets) = store.GetTypeHydrationTargets(sourceId, overwrite, code.AssemblyName);
        var warnings = new List<string>();
        int hydrated = 0, skipped = 0, missing = 0, failuresCount = 0;
        if (targets.Count > 0)
        {
            // Decompile in chunks with a fresh CSharpDecompiler each
            // time: one decompiler for the whole RimWorld assembly is faster but
            // its type-system caches push peak WS a bit above 1 GB. Chunking
            // keeps the one-click pack within the low-end memory budget.
            const int chunkSize = 512;
            string? gameDirMeta = store.GetMeta("game_dir");
            bool needsSearchDirs = !string.IsNullOrWhiteSpace(gameDirMeta)
                && !Path.GetFullPath(Path.GetDirectoryName(full)!).Equals(Path.GetFullPath(gameDirMeta), StringComparison.OrdinalIgnoreCase);
            var searchDirs = needsSearchDirs ? store.GetCodeSearchDirectories() : null;
            for (int offset = 0; offset < targets.Count; offset += chunkSize)
            {
                var chunk = targets.GetRange(offset, Math.Min(chunkSize, targets.Count - offset));
                var localCode = searchDirs is null ? new CodeIndexer(full) : new CodeIndexer(full, searchDirectories: searchDirs);
                var (sources, failures) = localCode.DecompileTypeSources(chunk);
                failuresCount += failures.Count;
                if (failures.Count > 0) warnings.AddRange(failures.Take(Math.Max(0, 12 - warnings.Count)));
                var (hyd, skip, missingNames) = store.HydrateTypes(sources, overwrite);
                hydrated += hyd;
                skipped += skip;
                missing += missingNames.Count;
                if (missingNames.Count > 0)
                    warnings.AddRange(missingNames.Take(Math.Max(0, 12 - warnings.Count)).Select(n => $"type not hydrated: {n}"));
                sources.Clear();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            skipped += overwrite ? 0 : Math.Max(0, total - targets.Count);
        }
        else
        {
            skipped = total;
        }

        if (targets.Count > 0)
        {
            store.SetMeta("hydrated_types", hydrated.ToString());
            store.SetMeta("hydrated_at", DateTimeOffset.UtcNow.ToString("O"));
            store.SetMeta("hydrated_mode", mode);
            store.SetMeta("hydrated_assembly", code.AssemblyName);
            store.Checkpoint();
        }
        sw.Stop();
        return new HydrationReport(
            full, 0, targets.Count - failuresCount, hydrated, skipped, missing, 0, failuresCount, overwrite,
            warnings, Math.Round(sw.Elapsed.TotalSeconds, 2),
            Math.Round(Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0, 1),
            store.DatabaseBytes(), store.FtsAvailable)
        {
            Mode = mode,
            AttemptedTypes = targets.Count,
            DecompileFailures = failuresCount,
            SourceId = sourceId,
            AssemblyName = code.AssemblyName,
        };
    }
}
