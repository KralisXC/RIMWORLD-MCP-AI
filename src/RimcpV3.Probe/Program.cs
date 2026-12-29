using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RimcpV3.Probe;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "-h" or "--help") return PrintHelp();
            return args[0].ToLowerInvariant() switch
            {
                "build" => Build(CliOptions.Parse(args)),
                "pack" => Pack(CliOptions.Parse(args)),
                "stats" => Stats(CliOptions.Parse(args)),
                "mods" => ModsStatus(CliOptions.Parse(args)),
                "sources" => Sources(CliOptions.Parse(args)),
                "search" => Search(CliOptions.Parse(args)),
                "read" => Read(CliOptions.Parse(args)),
                "inheritors" => GraphQuery(CliOptions.Parse(args), "inheritors"),
                "uses" => GraphQuery(CliOptions.Parse(args), "uses"),
                "used-by" => GraphQuery(CliOptions.Parse(args), "used_by"),
                "effective" => Effective(CliOptions.Parse(args)),
                "hydrate" => Hydrate(CliOptions.Parse(args)),
                "apply-base" => ApplyBase(CliOptions.Parse(args)),
                "revert-mod" => RevertMod(CliOptions.Parse(args)),
                "update-mod" => UpdateMod(CliOptions.Parse(args)),
                "mcp" => RunMcp(CliOptions.Parse(args)),
                _ => throw new ArgumentException($"Unknown command '{args[0]}'. Run --help."),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            return 1;
        }
    }

    private static int PrintHelp()
    {
        Console.WriteLine("""
        rimcp_v3 local knowledge catalog and MCP stdio server

        Commands:
          build       Build a fresh local SQLite catalog from the installed game and active mods
                      --db <file> --game <dir> [--mods-config <file>] [--local-mods <dir>] [--workshop <dir>] [--include-mods id1,id2] [--include-engine] [--include-mod-code] [--include-nested] [--include-cross-graph] [--out <json>]
          pack        build + built-in batch decompile/hydrate in one command
                      --db <base.db> --game <dir> [--overlay <local.db>] [--mods-config <file>] [--local-mods <dir>] [--workshop <dir>] [--include-mods id1,id2] [--include-engine] [--include-mod-code] [--include-nested] [--include-cross-graph] [--from-dll <path>] [--out <json>]
          stats       --db <file> [--overlay <local.db>] [--out <json>]
          mods        --db <file> [--overlay <local.db>] [--game <dir>] [--mods-config <file>] [--local-mods <dir>] [--workshop <dir>] [--history <json>] [--serve] [--port 0] [--interval 5] [--open]
                      scan indexed original/DLC/mods, check local updates and formats; without --serve write a manual history snapshot;
                      --serve starts the human-facing localhost dashboard; page buttons fully rebuild one source or all, and record history
          sources     --db <file> [--overlay <local.db>] [--package <id>] [--out <json>]
          search      --db <file> [--overlay <local.db>] --query <text> [--limit 10] [--kind csharp|xml|field|def|patch|type] [--source <id>] [--workspace <file>] [--out <json>]
          read        --db <file> [--overlay <local.db>] --ref <symbol ref> [--out <json>]
          inheritors  --db <file> [--overlay <local.db>] --ref <symbol ref> [--direction down|up] [--limit 50] [--out <json>]
          uses        --db <file> [--overlay <local.db>] --ref <symbol ref> [--limit 50] [--out <json>]
          used-by     --db <file> [--overlay <local.db>] --ref <symbol ref> [--limit 50] [--out <json>]
          effective   --db <file> [--overlay <local.db>] --def-type <ThingDef> --name <defName> [--workspace <file>] [--out <json>]
          hydrate     --db <file> [--overlay <local.db>] (--from-dll <Assembly-CSharp.dll> | --from-dir <dnSpy decompiled Assembly-CSharp root>) [--overwrite] [--out <json>]
          update-mod  --db <file> [--overlay <local.db>] --package-id <id> --game <dir> [--mods-config <file>] [--local-mods <dir>] [--workshop <dir>] [--workspace <file>] [--out <json>]
          apply-base  --db <working.db> --new-base <new-base.db> --game <dir> [--mods-config <file>] [--local-mods <dir>] [--workshop <dir>] [--workspace <file>] [--overlay <local.db>] [--out <json>]
          revert-mod  --db <base.db> --overlay <local.db> --package-id <id> [--out <json>]
          mcp         --db <file> [--overlay <local.db>] [--workspace <file>]   Run the MCP stdio server

        The probe never edits game/mod source files. build always recreates --db.
        search/read JSON can be written with --out to avoid dumping a full type source to the console.

        Workspace (--workspace <file.json>) is a small JSON config:
          { "name": "my-workspace", "activeMods": ["Ludeon.RimWorld", "..."] }
        It selects the enabled indexed sources and their load order without
        rebuilding --db. effective uses this order; search defaults to these
        sources plus the always-on game C# source; an explicit --source can
        inspect a disabled source. The MCP server reloads the workspace file
        on each request. --include-mods on build indexes extra mods without
        activating them in the base catalog's default ModsConfig order.
        update-mod and apply-base accept --workspace too: the workspace active
        order defines which sources can be updated/replayed (including mods that
        are not active in ModsConfig), and apply-base validates the workspace
        against the new base before replacing the working catalog.

        Layered mode: pass --overlay <local.db> with --db <base.db> to keep the
        base pack immutable and write local updates/hydration into the overlay.
        Queries with the same two options merge base + overlay (local version
        wins). In layered mode apply-base replaces only the base pack, keeps the
        overlay untouched, and clears derived type-source overrides so old game
        code is never served against a new base. revert-mod removes one source's
        local overlay, falling back to the base version. Without --overlay the
        legacy single working database behavior is unchanged.

        Built-in batch decompile: hydrate --from-dll <Assembly-CSharp.dll> (or
        pack ...) decompiles catalog-indexed game types directly with the
        in-process ICSharpCode.Decompiler, so no external dnSpy source tree is
        required. pack = build + full hydration; with --overlay the fresh base
        pack stays unhydrated and hydration is written to the overlay.

        Hybrid engine knowledge: add --include-engine to build/pack to index
        Waylith.dll, Waylith.UnityCompat.dll, Waylith.Windowing.dll,
        UnityStubs.dll, RimWorld.dll (host), Waylith.Injection.dll and
        RimWorldWaylith.PrepatcherCompat.dll as separate game_engine sources
        (public top-level API only). They remain searchable under workspaces;
        existing tests/catalogs without the flag are unchanged. hydrate
        --from-dll can target any indexed engine assembly too.

        --include-mod-code: index selected local/workshop mods' Assemblies/*.dll
        and Source/**/*.cs (raw source is stored as CsSourceFile searchable text).
        --include-nested: include nested types in all indexed code assemblies.
        --include-cross-graph: build one merged static graph across all indexed
        code assemblies (intra + cross-assembly edges) instead of per-assembly
        edges. All three flags are opt-in; default catalogs are unchanged.
        """);
        return 0;
    }

    private static int Build(CliOptions o)
    {
        BuildCatalog(o, emit: true);
        return 0;
    }

    private static BuildReport BuildCatalog(CliOptions o, bool emit)
    {
        var total = Stopwatch.StartNew();
        var phases = new Dictionary<string, double>();
        string db = o.Require("db");
        string game = Path.GetFullPath(o.Require("game"));
        string modsConfig = ResolveModsConfig(o.Optional("mods-config"));
        string localMods = Path.GetFullPath(o.Optional("local-mods") ?? Path.Combine(game, "Mods"));
        string? workshop = o.Optional("workshop");
        if (!string.IsNullOrWhiteSpace(workshop)) workshop = Path.GetFullPath(workshop);
        var extraMods = (o.Optional("include-mods") ?? string.Empty)
            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        bool includeNested = o.Flag("include-nested");
        bool includeModCode = o.Flag("include-mod-code");
        bool includeCrossGraph = o.Flag("include-cross-graph");
        var codeAssemblies = new List<CodeAssemblyInfo>();
        var codeInputs = new List<CodeAssemblyInput>();
        var modCodeReports = new List<object>();

        CatalogStore.DeleteDatabaseFiles(db);
        using var store = new CatalogStore(db);
        store.SetMeta("schema", "rimcp-v3-probe-1");
        store.SetMeta("tool", "RimcpV3.Probe/0.1");
        store.SetMeta("game_dir", game);
        store.SetMeta("local_mods", localMods);
        store.SetMeta("mods_config", modsConfig);
        store.SetMeta("workshop_root", workshop ?? string.Empty);
        store.SetMeta("built_at", DateTimeOffset.UtcNow.ToString("O"));

        var resolver = new SourceResolver();
        var phase = Stopwatch.StartNew();
        var inst = resolver.ReadModsConfig(modsConfig, game);
        store.SetMeta("game_version", inst.GameVersionFull);
        store.SetMeta("target_version", inst.TargetVersion);
        store.SetMeta("active_order", JsonSerializer.Serialize(inst.ActivePackageIds));
        var packages = resolver.DiscoverPackages(game, localMods, workshop);
        var resolved = resolver.Resolve(inst, packages, includeGameAssembly: true, extraPackageIds: extraMods);
        phases["source_resolution_s"] = Math.Round(phase.Elapsed.TotalSeconds, 2);

        var allWarnings = new List<string>(resolver.Warnings);
        if (extraMods.Count > 0)
            allWarnings.Add($"extra sources were indexed but are not in the default active_order ({string.Join(", ", extraMods)}); activate them explicitly with a workspace config: {JsonSerializer.Serialize(extraMods)}");
        var allSymbols = new List<IndexedSymbol>();
        var allEdges = new List<IndexedEdge>();
        var allFiles = new List<IndexedFile>();
        var reports = new List<SourceReport>();
        double xmlSeconds = 0;
        double codeSeconds = 0;

        foreach (var rs in resolved)
        {
            var src = rs.Source;
            var warnings = new List<string>(src.Warnings);
            if (includeModCode)
                warnings.RemoveAll(w => w.Contains("mod assemblies are not indexed", StringComparison.OrdinalIgnoreCase));
            int xmlFiles = rs.XmlFiles.Count;
            int indexedXml = 0;
            string status = src.Status;

            if (src.Kind == "game_assembly")
            {
                phase.Restart();
                if (!string.IsNullOrEmpty(src.DllPath) && File.Exists(src.DllPath))
                {
                    try
                    {
                        var code = new CodeIndexer(src.DllPath, includeNestedTypes: includeNested);
                        var symbols = code.EnumerateSymbols().ToList();
                        allSymbols.AddRange(symbols);
                        int edgeCount = 0;
                        if (!includeCrossGraph)
                        {
                            var edges = code.EnumerateEdges().ToList();
                            allEdges.AddRange(edges);
                            edgeCount = edges.Count;
                        }
                        else
                        {
                            codeInputs.Add(new CodeAssemblyInput(src.DllPath, "game.assembly-csharp", false, true, false, includeNested));
                        }
                        codeAssemblies.Add(new CodeAssemblyInfo(code.AssemblyName, "game.assembly-csharp", src.DllPath, "game_assembly"));
                        store.SetMeta("code_assembly", src.DllPath);
                        warnings.Add(includeCrossGraph
                            ? $"indexed metadata for {symbols.Count} code symbols; edges are built in the merged cross-assembly graph pass"
                            : $"indexed metadata for {symbols.Count} code symbols and {edgeCount} static edges; full type source is decompiled on read and cached");
                    }
                    catch (Exception ex)
                    {
                        status = "error";
                        warnings.Add("game code metadata indexing failed: " + ex.Message);
                    }
                }
                else
                {
                    status = "missing";
                    warnings.Add("Assembly-CSharp.dll not found; no C# code indexed");
                }
                codeSeconds += phase.Elapsed.TotalSeconds;
                reports.Add(new SourceReport(src.SourceId, src.Kind, src.PackageId, src.Name, src.Version,
                    src.SelectionBasis, src.SelectedFolders, warnings, status, 0, 0));
                store.UpsertSource(src, status, warnings, 0, 0);
                allWarnings.AddRange(warnings);
                continue;
            }

            phase.Restart();
            foreach (string xmlFile in rs.XmlFiles)
            {
                string rel = RelPath(src.RootPath, xmlFile);
                string hash = Sha256File(xmlFile);
                var parsed = XmlIndexer.ParseFile(xmlFile, rel, src.SourceId);
                if (parsed.Warnings.Count > 0)
                {
                    warnings.AddRange(parsed.Warnings);
                    // A failed file is intentionally not recorded as indexed; a later update retries it.
                    continue;
                }
                indexedXml++;
                allFiles.Add(new IndexedFile(src.SourceId, rel, xmlFile, hash, new FileInfo(xmlFile).Length, "xml"));
                allSymbols.AddRange(parsed.Symbols);
            }
            xmlSeconds += phase.Elapsed.TotalSeconds;

            reports.Add(new SourceReport(src.SourceId, src.Kind, src.PackageId, src.Name, src.Version,
                src.SelectionBasis, src.SelectedFolders, warnings, status, xmlFiles, indexedXml));
            store.UpsertSource(src, status, warnings, xmlFiles, indexedXml);
            allWarnings.AddRange(warnings);
        }

        if (o.Flag("include-engine"))
        {
            var indexedEngines = new List<object>();
            foreach (var spec in EngineAssemblies.All)
            {
                string engineDll = EngineAssemblies.DllPath(game, spec);
                if (!File.Exists(engineDll))
                {
                    allWarnings.Add($"engine assembly not found, skipped: {engineDll}");
                    continue;
                }
                phase.Restart();
                try
                {
                    var code = new CodeIndexer(engineDll, spec.SourceId, publicApiOnly: true, gameNamespacesOnly: false,
                        includeNonPublicTypes: spec.IncludeNonPublicTypes, includeNestedTypes: includeNested);
                    var symbols = code.EnumerateSymbols().ToList();
                    allSymbols.AddRange(symbols);
                    int edgeCount = 0;
                    if (!includeCrossGraph)
                    {
                        var edges = code.EnumerateEdges().ToList();
                        allEdges.AddRange(edges);
                        edgeCount = edges.Count;
                    }
                    else
                    {
                        codeInputs.Add(new CodeAssemblyInput(engineDll, spec.SourceId, true, false,
                            spec.IncludeNonPublicTypes, includeNested));
                    }
                    codeAssemblies.Add(new CodeAssemblyInfo(code.AssemblyName, spec.SourceId, engineDll, "game_engine"));
                    string version = System.Reflection.AssemblyName.GetAssemblyName(engineDll).Version?.ToString() ?? "unknown";
                    var engineSource = new SelectedSource
                    {
                        SourceId = spec.SourceId,
                        Kind = "game_engine",
                        PackageId = null,
                        Name = EngineAssemblies.FileName(spec),
                        Version = version,
                        RootPath = game,
                        GameVersion = inst.TargetVersion,
                        SelectionBasis = $"engine assembly public API ({spec.Role})",
                        SelectedFolders = Array.Empty<string>(),
                        Warnings = new[] { spec.Guidance },
                        Status = "indexed",
                        DllPath = engineDll,
                    };
                    store.UpsertSource(engineSource, "indexed", engineSource.Warnings, 0, 0);
                    reports.Add(new SourceReport(spec.SourceId, "game_engine", null, engineSource.Name, version,
                        engineSource.SelectionBasis, engineSource.SelectedFolders, engineSource.Warnings,
                        "indexed", 0, 0));
                    indexedEngines.Add(new { sourceId = spec.SourceId, assembly = spec.AssemblyName, role = spec.Role, guidance = spec.Guidance, symbols = symbols.Count, edges = edgeCount });
                    codeSeconds += phase.Elapsed.TotalSeconds;
                }
                catch (Exception ex)
                {
                    allWarnings.Add($"engine assembly indexing failed for {spec.AssemblyName}: {ex.Message}");
                }
            }
            if (indexedEngines.Count > 0)
            {
                store.SetMeta("engine_assemblies", JsonSerializer.Serialize(indexedEngines));
                allWarnings.Add($"engine assemblies indexed (public API only): {indexedEngines.Count}; direct Waylith use is opt-in for engine-level features, see skill help");
            }
        }

        if (includeModCode)
        {
            store.SetMeta("mod_code_indexed", "true");
            var indexedAssemblyNames = new HashSet<string>(codeAssemblies.Select(a => a.Assembly), StringComparer.OrdinalIgnoreCase);
            int modAssemblyCount = 0, modSourceFileCount = 0, skippedAssemblies = 0;
            long modSourceChars = 0;
            foreach (var rs in resolved)
            {
                var src = rs.Source;
                if (!src.Kind.Equals("local_mod", StringComparison.OrdinalIgnoreCase)
                    && !src.Kind.Equals("workshop_mod", StringComparison.OrdinalIgnoreCase)) continue;
                var files = ModCodeCollector.Collect(src.RootPath, src.SelectedFolders);
                // Snapshot every collected code file, including DLLs skipped below
                // because another mod already indexed the same assembly name and
                // source files skipped by the size limit. Update detection must
                // compare the same file set that ModStatusInspector scans, otherwise
                // those intentionally unindexed files look like newly added files.
                foreach (string dllPath in files.DllPaths)
                    allFiles.Add(new IndexedFile(src.SourceId, RelPath(src.RootPath, dllPath), dllPath,
                        Sha256File(dllPath), new FileInfo(dllPath).Length, "dll"));
                foreach (string csPath in files.SourceFiles)
                    allFiles.Add(new IndexedFile(src.SourceId, RelPath(src.RootPath, csPath), csPath,
                        Sha256File(csPath), new FileInfo(csPath).Length, "source"));
                int indexedAsm = 0, indexedSrc = 0;
                foreach (string dllPath in files.DllPaths)
                {
                    string simpleName;
                    try
                    {
                        simpleName = System.Reflection.AssemblyName.GetAssemblyName(dllPath).Name ?? Path.GetFileNameWithoutExtension(dllPath);
                    }
                    catch (Exception ex)
                    {
                        skippedAssemblies++;
                        allWarnings.Add($"mod assembly not a managed assembly, skipped: {Path.GetFileName(dllPath)} ({src.Name}): {ex.Message}");
                        continue;
                    }
                    if (!indexedAssemblyNames.Add(simpleName))
                    {
                        skippedAssemblies++;
                        allWarnings.Add($"mod assembly skipped (duplicate/unresolvable assembly name): {simpleName} from {src.Name} ({Path.GetFileName(dllPath)})");
                        continue;
                    }
                    phase.Restart();
                    try
                    {
                        var code = new CodeIndexer(dllPath, src.SourceId, publicApiOnly: false, gameNamespacesOnly: false,
                            includeNonPublicTypes: true, includeNestedTypes: includeNested);
                        var symbols = code.EnumerateSymbols().ToList();
                        allSymbols.AddRange(symbols);
                        if (!includeCrossGraph)
                        {
                            var edges = code.EnumerateEdges().ToList();
                            allEdges.AddRange(edges);
                        }
                        else
                        {
                            codeInputs.Add(new CodeAssemblyInput(dllPath, src.SourceId, false, false, true, includeNested));
                        }
                        codeAssemblies.Add(new CodeAssemblyInfo(code.AssemblyName, src.SourceId, dllPath, "mod_assembly"));
                        indexedAsm++;
                        modAssemblyCount++;
                        codeSeconds += phase.Elapsed.TotalSeconds;
                    }
                    catch (Exception ex)
                    {
                        skippedAssemblies++;
                        allWarnings.Add($"mod assembly indexing failed: {Path.GetFileName(dllPath)} ({src.Name}): {ex.Message}");
                    }
                }
                foreach (string csPath in files.SourceFiles)
                {
                    try
                    {
                        var fi = new FileInfo(csPath);
                        if (fi.Length > 2 * 1024 * 1024)
                        {
                            allWarnings.Add($"mod source file skipped (>2 MiB): {Path.GetFileName(csPath)} ({src.Name})");
                            continue;
                        }
                        string text = File.ReadAllText(csPath);
                        string rel = RelPath(src.RootPath, csPath);
                        string dir = (Path.GetDirectoryName(rel) ?? string.Empty).Replace('\\', '/');
                        int lines = text.Length == 0 ? 1 : text.Count(c => c == '\n') + 1;
                        string reference = $"src:{src.SourceId}!{rel}";
                        string metadata = JsonSerializer.Serialize(new { kind = "mod_source_file", sourceId = src.SourceId, path = csPath, bytes = fi.Length });
                        allSymbols.Add(new IndexedSymbol(
                            reference, "CsSourceFile", src.SourceId, Path.GetFileName(csPath), dir,
                            $"// mod source file {rel}", rel, 1, lines, null, metadata, text, text));
                        modSourceFileCount++;
                        modSourceChars += text.Length;
                        indexedSrc++;
                    }
                    catch (Exception ex)
                    {
                        allWarnings.Add($"mod source indexing failed: {csPath}: {ex.Message}");
                    }
                }
                if (indexedAsm > 0 || indexedSrc > 0)
                {
                    modCodeReports.Add(new
                    {
                        sourceId = src.SourceId,
                        name = src.Name,
                        assemblies = indexedAsm,
                        sourceFiles = indexedSrc,
                        symbols = allSymbols.Count(s => s.SourceId == src.SourceId && s.Kind.StartsWith("Cs", StringComparison.Ordinal)),
                    });
                }
            }
            if (modCodeReports.Count > 0 || skippedAssemblies > 0)
            {
                store.SetMeta("mod_code_sources", JsonSerializer.Serialize(modCodeReports));
                allWarnings.Add($"mod code indexed: {modAssemblyCount} assemblies, {modSourceFileCount} raw source files ({modSourceChars} chars), {skippedAssemblies} skipped assemblies");
            }
        }

        store.SetMeta("code_assemblies", JsonSerializer.Serialize(codeAssemblies,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        if (includeCrossGraph)
        {
            var searchDirs = new List<string> { game };
            foreach (var a in codeAssemblies)
            {
                string? dir = Path.GetDirectoryName(a.Path);
                if (!string.IsNullOrWhiteSpace(dir)) searchDirs.Add(dir);
            }
            var crossEdges = CrossAssemblyGraph.Build(codeInputs, searchDirs);
            allEdges.AddRange(crossEdges);
            store.SetMeta("cross_graph_edges", crossEdges.Count.ToString());
            allWarnings.Add($"cross-assembly graph built over {codeInputs.Count} code assemblies: {crossEdges.Count} edges");
        }

        phase.Restart();
        store.InsertSymbols(allSymbols);
        store.InsertEdges(allEdges);
        store.InsertFiles(allFiles);
        phases["xml_parse_s"] = Math.Round(xmlSeconds, 2);
        phases["code_metadata_s"] = Math.Round(codeSeconds, 2);
        phases["symbol_and_file_insert_s"] = Math.Round(phase.Elapsed.TotalSeconds, 2);

        store.SetMeta("symbols_total", store.CountSymbols().ToString());
        store.SetMeta("edges_total", store.CountEdges().ToString());
        store.SetMeta("finished_at", DateTimeOffset.UtcNow.ToString("O"));
        store.Checkpoint();
        try
        {
            DllVersionInspector.RecordBaseline(db, game);
        }
        catch (Exception ex)
        {
            allWarnings.Add("DLL baseline not recorded: " + ex.Message);
        }
        total.Stop();

        int typeCount = store.CountSymbols("CsClass") + store.CountSymbols("CsStruct") + store.CountSymbols("CsInterface") + store.CountSymbols("CsEnum");
        int memberCount = store.CountSymbols("CsField") + store.CountSymbols("CsProperty") + store.CountSymbols("CsMethod") + store.CountSymbols("CsEvent");
        var report = new BuildReport(
            DbPath: store.DbPath,
            GameVersion: inst.GameVersionFull,
            ElapsedSeconds: Math.Round(total.Elapsed.TotalSeconds, 2),
            PeakWorkingSetMb: PeakMb(),
            DbBytes: store.DatabaseBytes(),
            SourceCount: store.CountSources(),
            SymbolCount: store.CountSymbols(),
            TypeCount: typeCount,
            MemberCount: memberCount,
            XmlDefCount: store.CountSymbols("XmlDef"),
            XmlPatchCount: store.CountSymbols("XmlPatch"),
            EdgeCount: store.CountEdges(),
            Warnings: allWarnings.Distinct(StringComparer.Ordinal).ToList(),
            Sources: reports,
            FtsAvailable: store.FtsAvailable,
            Phases: phases);
        if (emit) Emit(report, o.Optional("out"));
        return report;
    }

    /// <summary>
    /// One-command base pack: build the catalog, then decompile all indexed game
    /// types directly from Assembly-CSharp.dll. Without --overlay this produces
    /// a single complete (already hydrated) base DB. With --overlay the fresh
    /// base stays unhydrated and the type-source overrides are written to the
    /// overlay (the layered deployment shape).
    /// </summary>
    private static int Pack(CliOptions o)
    {
        var total = Stopwatch.StartNew();
        string db = Path.GetFullPath(o.Require("db"));
        string game = Path.GetFullPath(o.Require("game"));
        string? overlay = o.Optional("overlay");
        if (!string.IsNullOrWhiteSpace(overlay))
        {
            overlay = Path.GetFullPath(overlay);
            if (db.Equals(overlay, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("--db and --overlay must be different files.");
        }
        string dll = Path.GetFullPath(o.Optional("from-dll") ?? Path.Combine(game, "Assembly-CSharp.dll"));
        if (!File.Exists(dll)) throw new FileNotFoundException("Game assembly not found for pack hydration.", dll);

        var built = BuildCatalog(o, emit: false);
        using var store = OpenStore(o);
        int clearedTypeOverrides = 0;
        if (store.IsLayered) clearedTypeOverrides = store.ClearTypeOverrides();
        var hydration = SourceHydrator.HydrateFromAssembly(store, dll, overwrite: true);
        var engineHydration = new List<HydrationReport>();
        if (o.Flag("include-engine"))
        {
            foreach (var spec in EngineAssemblies.All)
            {
                string engineDll = EngineAssemblies.DllPath(game, spec);
                if (!File.Exists(engineDll)) continue;
                engineHydration.Add(SourceHydrator.HydrateFromAssembly(store, engineDll, overwrite: true));
            }
        }
        var modCodeHydration = new List<HydrationReport>();
        if (o.Flag("include-mod-code"))
        {
            foreach (var entry in store.GetCodeAssemblies().Where(a => a.Kind == "mod_assembly"))
            {
                if (!File.Exists(entry.Path)) continue;
                modCodeHydration.Add(SourceHydrator.HydrateFromAssembly(store, entry.Path, overwrite: true));
            }
        }
        store.Checkpoint();
        total.Stop();

        Emit(new
        {
            mode = store.IsLayered ? "pack-layered" : "pack-single",
            dbPath = db,
            overlayPath = store.OverlayPath,
            dllPath = dll,
            clearedTypeOverrides,
            build = built,
            hydration,
            engineHydration,
            engineHydratedTypes = engineHydration.Sum(h => h.HydratedTypes),
            modCodeHydration,
            modCodeHydratedTypes = modCodeHydration.Sum(h => h.HydratedTypes),
            elapsedSeconds = Math.Round(total.Elapsed.TotalSeconds, 2),
            peakWorkingSetMb = PeakMb(),
            dbBytes = store.DatabaseBytes(),
            notes = new[]
            {
                store.IsLayered
                    ? "Fresh base pack built and kept unhydrated; built-in batch decompilation wrote type-source overrides into the overlay."
                    : "Single base pack built and fully hydrated in place by in-process decompilation (no external dnSpy tree required).",
                "Use the same --db (and --overlay if layered) for search/effective/read/mcp.",
                o.Flag("include-engine")
                    ? "Engine assemblies were indexed as separate game_engine sources and hydrated from their respective DLLs (public API metadata)."
                    : "Engine assemblies were not indexed; use --include-engine on build/pack for Waylith/UnityStubs/RimWorld host sources.",
                o.Flag("include-mod-code")
                    ? "Mod assemblies and raw source files were indexed as part of their mod sources; mod DLL type sources were hydrated from their own DLLs."
                    : "Mod code was not indexed; use --include-mod-code on build/pack to index mod assemblies and Source/**/*.cs.",
            },
        }, o.Optional("out"));
        return 0;
    }

    private static int Stats(CliOptions o)
    {
        using var store = OpenStore(o);
        store.Checkpoint();
        var kinds = new Dictionary<string, int>();
        foreach (string k in new[] { "CsClass", "CsStruct", "CsInterface", "CsEnum", "CsField", "CsProperty", "CsMethod", "CsEvent", "XmlDef", "XmlPatch" })
            kinds[k] = store.CountSymbols(k);
        var result = new
        {
            dbPath = store.DbPath,
            layered = store.IsLayered,
            overlayPath = store.OverlayPath,
            overlaySources = store.ListOverlaySources(),
            dbBytes = store.DatabaseBytes(),
            ftsAvailable = store.FtsAvailable,
            schema = store.GetMeta("schema"),
            tool = store.GetMeta("tool"),
            gameVersion = store.GetMeta("game_version"),
            builtAt = store.GetMeta("built_at"),
            finishedAt = store.GetMeta("finished_at"),
            sources = store.CountSources(),
            files = store.CountFiles(),
            symbols = store.CountSymbols(),
            edges = store.CountEdges(),
            kinds,
        };
        Emit(result, o.Optional("out"));
        return 0;
    }

    private static int Sources(CliOptions o)
    {
        using var store = OpenStore(o);
        string? package = o.Optional("package");
        var rows = store.ListSources();
        if (!string.IsNullOrWhiteSpace(package))
            rows = rows.Where(r => string.Equals(r.PackageId, package, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(r.SourceId, package, StringComparison.OrdinalIgnoreCase)).ToList();
        Emit(rows, o.Optional("out"));
        return 0;
    }

    private static int Search(CliOptions o)
    {
        var sw = Stopwatch.StartNew();
        string query = o.Require("query");
        int limit = o.GetInt("limit", 10);
        string? kind = o.Optional("kind");
        string? source = o.Optional("source");
        using var store = OpenStore(o);
        if (!store.FtsAvailable) throw new InvalidOperationException("FTS5 is not available.");
        var ws = LoadWorkspace(o, store);
        // Explicit --source wins over the workspace (lets you inspect a
        // disabled source); otherwise a workspace restricts default search.
        IReadOnlyCollection<string>? allowed = string.IsNullOrWhiteSpace(source) ? ws?.SearchSources : null;
        var hits = store.Search(query, limit, kind, source, allowed);
        sw.Stop();
        var result = new
        {
            query,
            workspace = ws?.Name,
            workspaceActiveMods = ws?.ActiveMods,
            workspaceSearchSources = ws?.SearchSources,
            sourceFilterOverridesWorkspace = ws is not null && !string.IsNullOrWhiteSpace(source),
            count = hits.Count,
            elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            peakWorkingSetMb = PeakMb(),
            results = hits,
        };
        Emit(result, o.Optional("out"));
        return 0;
    }

    private static int ModsStatus(CliOptions o)
    {
        var options = new ModStatusOptions
        {
            Game = o.Optional("game"),
            ModsConfig = o.Optional("mods-config"),
            LocalMods = o.Optional("local-mods"),
            Workshop = o.Optional("workshop"),
        };
        if (o.Flag("serve"))
        {
            string dbPath = Path.GetFullPath(o.Require("db"));
            if (!File.Exists(dbPath))
            {
                // Fresh clone: start with an empty base so the dashboard can be
                // opened and its "全量重建" button can create the real catalog.
                using var seed = new CatalogStore(dbPath);
                if (options.Game is not null) seed.SetMeta("game_dir", Path.GetFullPath(options.Game));
                if (options.ModsConfig is not null) seed.SetMeta("mods_config", Path.GetFullPath(options.ModsConfig));
                if (options.LocalMods is not null) seed.SetMeta("local_mods", Path.GetFullPath(options.LocalMods));
                if (options.Workshop is not null) seed.SetMeta("workshop_root", Path.GetFullPath(options.Workshop));
                seed.Checkpoint();
            }
            string? overlayPath = o.Optional("overlay");
            if (overlayPath is not null) overlayPath = Path.GetFullPath(overlayPath);
            string serveHistoryPath = ResolveModHistoryPath(o, dbPath);
            int port = o.GetInt("port", 0);
            int interval = o.GetInt("interval", 5);
            return ModDashboardServer.Run(dbPath, overlayPath, options, serveHistoryPath, port, interval, o.Flag("open"));
        }
        using var store = OpenStore(o);
        string historyPath = ResolveModHistoryPath(o, store.DbPath);
        var report = ModStatusInspector.Inspect(store, options);
        var history = ModHistoryStore.Load(historyPath);
        bool historyChanged = false;
        try
        {
            historyChanged = ModHistoryStore.Apply(history, report);
            if (historyChanged) ModHistoryStore.Save(historyPath, history);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"warning: could not write history {historyPath}: {ex.Message}");
        }
        Console.WriteLine($"sources={report.ModCount} enabled={report.EnabledCount} updated={report.UpdatedCount} upToDate={report.UpToDateCount} formatIssues={report.FormatIssueCount}");
        Console.WriteLine($"history: {historyPath} ({(historyChanged ? "new snapshot recorded" : "unchanged")})");
        Console.WriteLine("run with --serve to open the live dashboard; history is recorded manually there with the record button.");
        return 0;
    }

    private static string ResolveModHistoryPath(CliOptions o, string dbPath)
    {
        string? raw = o.Optional("history");
        if (!string.IsNullOrWhiteSpace(raw)) return Path.GetFullPath(raw);
        string dbFull = Path.GetFullPath(dbPath);
        string dir = Path.GetDirectoryName(dbFull) ?? Environment.CurrentDirectory;
        return Path.Combine(dir, "mods-history.json");
    }

    private static int Read(CliOptions o)
    {
        var sw = Stopwatch.StartNew();
        using var store = OpenStore(o);
        string reference = o.Require("ref");
        var payload = SourceReader.Read(store, reference);

        sw.Stop();
        var result = new
        {
            @ref = payload.Ref,
            kind = payload.Kind,
            name = payload.Name,
            qname = payload.QName,
            signature = payload.Signature,
            sourceId = payload.SourceId,
            file = payload.File,
            lineStart = payload.LineStart,
            metadata = payload.Metadata,
            containingRef = payload.ContainingRef,
            contentKind = payload.ContentKind,
            decompiled = payload.Decompiled,
            contentChars = payload.ContentChars,
            truncated = payload.Truncated,
            content = payload.Content,
            elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            peakWorkingSetMb = PeakMb(),
            dbBytes = store.DatabaseBytes(),
        };
        Emit(result, o.Optional("out"));
        return 0;
    }

    private static int GraphQuery(CliOptions o, string queryKind)
    {
        var sw = Stopwatch.StartNew();
        using var store = OpenStore(o);
        string reference = o.Require("ref");
        int limit = o.GetInt("limit", 50);
        var sym = store.LookupSymbol(reference) ?? throw new KeyNotFoundException($"Symbol ref not found: {reference}");
        string mode = queryKind switch
        {
            "inheritors" => (o.Optional("direction") ?? "down").Equals("up", StringComparison.OrdinalIgnoreCase)
                ? "inheritors_up" : "inheritors_down",
            "uses" => "uses",
            "used_by" => "used_by",
            _ => throw new ArgumentException("Unknown graph query kind."),
        };
        var (items, total) = store.QueryGraph(reference, mode, limit);
        sw.Stop();
        var result = new
        {
            reference,
            symbol = sym.Signature,
            mode,
            totalCount = total,
            count = items.Count,
            truncated = total > items.Count,
            elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            peakWorkingSetMb = PeakMb(),
            results = items,
        };
        Emit(result, o.Optional("out"));
        return 0;
    }

    private static int RunMcp(CliOptions o)
    {
        string db = Path.GetFullPath(o.Require("db"));
        string? overlayPath = o.Optional("overlay");
        if (!string.IsNullOrWhiteSpace(overlayPath)) overlayPath = Path.GetFullPath(overlayPath);
        string? workspace = o.Optional("workspace");
        if (!string.IsNullOrWhiteSpace(workspace)) workspace = Path.GetFullPath(workspace);
        McpServerEntry.RunAsync(db, workspace, overlayPath).GetAwaiter().GetResult();
        return 0;
    }

    private static int Effective(CliOptions o)
    {
        var sw = Stopwatch.StartNew();
        using var store = OpenStore(o);
        string defType = o.Require("def-type");
        string name = o.Require("name");
        var ws = LoadWorkspace(o, store);
        var result = EffectiveDefResolver.Resolve(store, defType, name, ws?.ActiveMods);
        if (ws is not null)
        {
            result.Workspace = ws.Name;
            result.WorkspaceActiveMods = ws.ActiveMods;
        }
        sw.Stop();
        var output = new
        {
            defType,
            name,
            workspace = ws?.Name,
            workspaceActiveMods = ws?.ActiveMods,
            elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            peakWorkingSetMb = PeakMb(),
            dbBytes = store.DatabaseBytes(),
            result,
        };
        Emit(output, o.Optional("out"));
        return 0;
    }

    private static WorkspaceContext? LoadWorkspace(CliOptions o, CatalogStore store)
    {
        string? path = o.Optional("workspace");
        if (string.IsNullOrWhiteSpace(path)) return null;
        return WorkspaceContext.Load(path, store);
    }

    private static CatalogStore OpenStore(CliOptions o)
    {
        string db = o.Require("db");
        string? overlay = o.Optional("overlay");
        return string.IsNullOrWhiteSpace(overlay)
            ? new CatalogStore(db)
            : new CatalogStore(db, overlay);
    }

    private static int Hydrate(CliOptions o)
    {
        string? fromDir = o.Optional("from-dir");
        string? fromDll = o.Optional("from-dll");
        if (string.IsNullOrWhiteSpace(fromDir) == string.IsNullOrWhiteSpace(fromDll))
            throw new ArgumentException("hydrate requires exactly one of --from-dir or --from-dll.");
        using var store = OpenStore(o);
        var report = !string.IsNullOrWhiteSpace(fromDir)
            ? SourceHydrator.Hydrate(store, Path.GetFullPath(fromDir), o.Flag("overwrite"))
            : SourceHydrator.HydrateFromAssembly(store, Path.GetFullPath(fromDll!), o.Flag("overwrite"));
        Emit(report, o.Optional("out"));
        return 0;
    }

    private static int UpdateMod(CliOptions o)
    {
        string db = o.Require("db");
        if (!File.Exists(db)) throw new FileNotFoundException("Catalog db not found. Run build first.", db);
        string packageId = o.Require("package-id");
        string game = Path.GetFullPath(o.Require("game"));
        string modsConfig = ResolveModsConfig(o.Optional("mods-config"));
        string localMods = Path.GetFullPath(o.Optional("local-mods") ?? Path.Combine(game, "Mods"));
        string? workshop = o.Optional("workshop");
        if (!string.IsNullOrWhiteSpace(workshop)) workshop = Path.GetFullPath(workshop);

        using var store = OpenStore(o);
        var ws = LoadWorkspace(o, store);
        var catalogSources = store.ListSources();
        var resolver = new SourceResolver();
        var phase = Stopwatch.StartNew();
        var inst = resolver.ReadModsConfig(modsConfig, game);
        var packages = resolver.DiscoverPackages(game, localMods, workshop);
        var resolveInst = ws is null
            ? inst
            : new GameInstallation
            {
                GameDir = inst.GameDir,
                GameVersionFull = inst.GameVersionFull,
                TargetVersion = inst.TargetVersion,
                ActivePackageIds = WorkspacePackageOrder(ws, catalogSources),
            };
        var resolved = resolver.Resolve(resolveInst, packages, includeGameAssembly: false);
        var target = resolved.FirstOrDefault(r => string.Equals(r.Source.PackageId, packageId, StringComparison.OrdinalIgnoreCase)
                                              || string.Equals(r.Source.SourceId, packageId, StringComparison.OrdinalIgnoreCase))
                      ?? throw new InvalidOperationException(ws is null
                          ? $"Package '{packageId}' was not found among active/selected sources."
                          : $"Package '{packageId}' was not found among the {ws.ActiveMods.Count} source(s) enabled in workspace '{ws.Name}' and discovered under the supplied game/mod directories.");
        var result = ApplyModUpdate(store, target);
        if (ws is not null)
        {
            result = result with { Workspace = ws.Name, WorkspaceActiveMods = ws.ActiveMods };
        }
        if (store.IsLayered)
        {
            result = result with { OverlayPath = store.OverlayPath };
        }
        Emit(result, o.Optional("out"));
        return 0;
    }

    /// <summary>
    /// Translate a workspace's canonical source ids into the package ids that
    /// SourceResolver uses to discover installed mods. Game assembly is not an
    /// XML Mod and is intentionally skipped from the active order.
    /// </summary>
    private static List<string> WorkspacePackageOrder(WorkspaceContext ws, IReadOnlyCollection<SourceInfoRow> sources)
    {
        var bySourceId = new Dictionary<string, SourceInfoRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in sources) bySourceId.TryAdd(src.SourceId, src);
        var order = new List<string>();
        foreach (string id in ws.ActiveMods)
        {
            if (!bySourceId.TryGetValue(id, out var row)) continue;
            if (string.Equals(row.Kind, "game_assembly", StringComparison.OrdinalIgnoreCase)) continue;
            string packageId = string.IsNullOrWhiteSpace(row.PackageId) ? row.SourceId : row.PackageId;
            if (!order.Contains(packageId, StringComparer.OrdinalIgnoreCase)) order.Add(packageId);
        }
        return order;
    }

    /// <summary>Update one mod XML source in place and remember it as a local update.</summary>
    private static ModUpdateReport ApplyModUpdate(CatalogStore store, ResolvedSource target)
    {
        var total = Stopwatch.StartNew();
        var phases = new Dictionary<string, double>();
        var src = target.Source;
        if (src.Kind == "game_assembly") throw new InvalidOperationException("update-mod is for mod XML; game assembly update is not implemented.");

        var phase = Stopwatch.StartNew();
        var existing = store.GetFileHashes(src.SourceId);
        var current = new Dictionary<string, (string Full, string Rel, string Hash, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        var scanWarnings = new List<string>(src.Warnings);
        foreach (string f in target.XmlFiles)
        {
            string rel = RelPath(src.RootPath, f);
            if (!File.Exists(f)) { scanWarnings.Add($"selected XML disappeared while scanning: {rel}"); continue; }
            current[rel] = (f, rel, Sha256File(f), new FileInfo(f).Length);
        }
        var deleted = existing.Keys.Where(k => !current.ContainsKey(k)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        var changed = current.Values.Where(v => !existing.TryGetValue(v.Rel, out var oldHash) || !oldHash.Equals(v.Hash, StringComparison.OrdinalIgnoreCase))
            .OrderBy(v => v.Rel, StringComparer.OrdinalIgnoreCase).ToList();
        phases["hash_and_select_s"] = Math.Round(phase.Elapsed.TotalSeconds, 2);

        phase.Restart();
        var upserts = new List<IndexedFile>();
        var newSymbols = new List<IndexedSymbol>();
        var changedNames = new List<string>();
        var unchangedCount = current.Count - changed.Count;
        int parseFailures = 0;
        foreach (var v in changed)
        {
            var parsed = XmlIndexer.ParseFile(v.Full, v.Rel, src.SourceId);
            if (parsed.Warnings.Count > 0)
            {
                parseFailures++;
                scanWarnings.AddRange(parsed.Warnings);
                continue; // old file/symbol rows, if any, stay in place for retry
            }
            changedNames.Add(v.Rel);
            upserts.Add(new IndexedFile(src.SourceId, v.Rel, v.Full, v.Hash, v.Bytes, "xml"));
            newSymbols.AddRange(parsed.Symbols);
        }
        phases["xml_parse_s"] = Math.Round(phase.Elapsed.TotalSeconds, 2);

        phase.Restart();
        store.ApplyFileChanges(src.SourceId, deleted, upserts, newSymbols);
        var afterHashes = store.GetFileHashes(src.SourceId);
        store.UpsertSource(src, src.Status, scanWarnings, current.Count, afterHashes.Count);
        store.RecordLocalUpdate(src.SourceId, src.PackageId ?? src.SourceId, src.RootPath);
        phases["db_apply_s"] = Math.Round(phase.Elapsed.TotalSeconds, 2);
        store.Checkpoint();
        total.Stop();

        return new ModUpdateReport(
            PackageId: src.PackageId ?? src.SourceId,
            SourceId: src.SourceId,
            Name: src.Name,
            SelectionBasis: src.SelectionBasis,
            SelectedFolders: src.SelectedFolders,
            XmlFiles: current.Count,
            UnchangedFiles: unchangedCount,
            ChangedFiles: changedNames,
            DeletedFiles: deleted,
            ParseFailures: parseFailures,
            InsertedSymbols: newSymbols.Count,
            IndexedXmlFilesAfter: afterHashes.Count,
            Warnings: scanWarnings.Distinct(StringComparer.Ordinal).ToList(),
            ElapsedSeconds: Math.Round(total.Elapsed.TotalSeconds, 2),
            PeakWorkingSetMb: PeakMb(),
            DbBytes: store.DatabaseBytes(),
            Phases: phases);
    }

    /// <summary>
    /// Replace the working catalog's base content with a newly produced pack,
    /// keep the local-update registry, then replay each local mod update from
    /// its current files. The previous working database is kept as a backup.
    /// </summary>
    private static int ApplyBase(CliOptions o)
    {
        var total = Stopwatch.StartNew();
        string db = Path.GetFullPath(o.Require("db"));
        string newBase = Path.GetFullPath(o.Require("new-base"));
        if (!File.Exists(db)) throw new FileNotFoundException("Working catalog db not found.", db);
        if (!File.Exists(newBase)) throw new FileNotFoundException("New base pack db not found.", newBase);
        if (db.Equals(newBase, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--db and --new-base must be different files.");

        string? overlayArg = o.Optional("overlay");
        if (!string.IsNullOrWhiteSpace(overlayArg))
            return ApplyBaseLayered(o, db, newBase, Path.GetFullPath(overlayArg), total);

        string game = Path.GetFullPath(o.Require("game"));
        string modsConfig = ResolveModsConfig(o.Optional("mods-config"));
        string localMods = Path.GetFullPath(o.Optional("local-mods") ?? Path.Combine(game, "Mods"));
        string? workshop = o.Optional("workshop");
        if (!string.IsNullOrWhiteSpace(workshop)) workshop = Path.GetFullPath(workshop);

        // Validate an optional workspace against the new base pack BEFORE
        // touching the working database, so a bad/outdated workspace can never
        // leave the working catalog swapped. Read-only open keeps the new base
        // pack untouched.
        WorkspaceContext? ws = null;
        List<SourceInfoRow>? newBaseSources = null;
        string? workspacePath = o.Optional("workspace");
        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            workspacePath = Path.GetFullPath(workspacePath);
            newBaseSources = CatalogStore.ReadSourcesReadOnly(newBase);
            ws = WorkspaceContext.Load(workspacePath, newBaseSources);
        }

        List<LocalUpdateRecord> localUpdates;
        using (var current = new CatalogStore(db))
        {
            localUpdates = current.ListLocalUpdates();
            current.Checkpoint();
        }

        string backup = db + ".before-base-apply.bak";
        string temp = db + ".new-base.tmp";
        foreach (string suffix in new[] { "-wal", "-shm" })
        {
            string side = db + suffix;
            if (File.Exists(side)) File.Delete(side);
        }
        File.Copy(newBase, temp, true);
        if (File.Exists(backup)) File.Delete(backup);
        File.Move(db, backup);
        try
        {
            File.Move(temp, db);
        }
        catch
        {
            File.Move(backup, db);
            throw;
        }

        using var store = new CatalogStore(db);
        store.ReplaceLocalUpdates(localUpdates);
        var resolver = new SourceResolver();
        var inst = resolver.ReadModsConfig(modsConfig, game);
        var packages = resolver.DiscoverPackages(game, localMods, workshop);
        List<string>? workspaceOrder = null;
        List<ResolvedSource> resolved;
        if (ws is not null)
        {
            workspaceOrder = WorkspacePackageOrder(ws, newBaseSources!);
            var wsInst = new GameInstallation
            {
                GameDir = inst.GameDir,
                GameVersionFull = inst.GameVersionFull,
                TargetVersion = inst.TargetVersion,
                ActivePackageIds = workspaceOrder,
            };
            resolved = resolver.Resolve(wsInst, packages, includeGameAssembly: false);
        }
        else
        {
            resolved = resolver.Resolve(inst, packages, includeGameAssembly: false);
        }

        var replayed = new List<ModUpdateReport>();
        var skipped = new List<object>();
        var failed = new List<object>();
        foreach (var rec in localUpdates)
        {
            var target = resolved.FirstOrDefault(r =>
                string.Equals(r.Source.SourceId, rec.SourceId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Source.PackageId, rec.PackageId, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                string reason = ws is null
                    ? "source not found/active under supplied game configuration; local-update record kept for future"
                    : $"source is not enabled in workspace '{ws.Name}' or was not found on disk; local-update record kept for future";
                skipped.Add(new { packageId = rec.PackageId, sourceId = rec.SourceId, reason });
                continue;
            }
            try
            {
                replayed.Add(ApplyModUpdate(store, target));
            }
            catch (Exception ex)
            {
                failed.Add(new { packageId = rec.PackageId, sourceId = rec.SourceId, error = ex.Message });
            }
        }
        store.Checkpoint();
        total.Stop();

        var output = new
        {
            dbPath = db,
            newBasePath = newBase,
            backupPath = backup,
            workspace = ws?.Name,
            workspaceActiveMods = ws?.ActiveMods,
            workspacePackageOrder = workspaceOrder,
            localUpdateCount = localUpdates.Count,
            replayed = replayed.Select(r => new
            {
                r.PackageId, r.SourceId, r.ChangedFiles, r.UnchangedFiles, r.ParseFailures,
                r.InsertedSymbols, r.DeletedFiles, r.Warnings, r.ElapsedSeconds,
            }),
            skipped,
            failed,
            elapsedSeconds = Math.Round(total.Elapsed.TotalSeconds, 2),
            peakWorkingSetMb = PeakMb(),
            dbBytes = store.DatabaseBytes(),
            notes = new[]
            {
                "The new base pack replaced the working database; the previous working database is kept at backupPath.",
                "Local XML updates were replayed from current local files and remain recorded in local_updates.",
                ws is null
                    ? "No --workspace was supplied: replay resolution used the active mods from the supplied ModsConfig, and later queries fall back to the new base pack's active_order."
                    : $"Workspace '{ws.Name}' was validated against the new base pack and used as the active load order for replay; pass the same --workspace file to effective/search/mcp to query in that order.",
            },
        };
        Emit(output, o.Optional("out"));
        return failed.Count == 0 ? 0 : 2;
    }

    /// <summary>
    /// Layered apply-base: the overlay is already a complete snapshot of every
    /// locally updated source, so replacing the base pack needs no replay and
    /// leaves the local layer untouched. Derived C# type-source overrides are
    /// cleared because they were decompiled against the previous game DLL/base.
    /// </summary>
    private static int ApplyBaseLayered(CliOptions o, string db, string newBase, string overlayPath, Stopwatch total)
    {
        if (db.Equals(overlayPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--db and --overlay must be different files.");
        if (newBase.Equals(overlayPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("--new-base and --overlay must be different files.");

        // Read only the new base's source table first: validates both the pack
        // (schema present) and an optional workspace before any file swap.
        var newBaseSources = CatalogStore.ReadSourcesReadOnly(newBase);
        WorkspaceContext? ws = null;
        string? workspacePath = o.Optional("workspace");
        if (!string.IsNullOrWhiteSpace(workspacePath))
            ws = WorkspaceContext.Load(Path.GetFullPath(workspacePath), newBaseSources);

        bool overlayExisted = File.Exists(overlayPath);
        List<LocalUpdateRecord> localUpdates = new();
        if (overlayExisted)
        {
            using var currentOverlay = new CatalogStore(db, overlayPath);
            localUpdates = currentOverlay.ListLocalUpdates();
            currentOverlay.Checkpoint();
        }

        var knownIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in newBaseSources)
        {
            knownIds.Add(src.SourceId);
            if (!string.IsNullOrWhiteSpace(src.PackageId)) knownIds.Add(src.PackageId);
        }
        var overlaySourcesMissing = localUpdates
            .Where(r => !knownIds.Contains(r.SourceId) && !knownIds.Contains(r.PackageId))
            .Select(r => r.SourceId).ToList();

        string backup = db + ".before-base-apply.bak";
        string temp = db + ".new-base.tmp";
        foreach (string suffix in new[] { "-wal", "-shm" })
        {
            string side = db + suffix;
            if (File.Exists(side)) File.Delete(side);
        }
        File.Copy(newBase, temp, true);
        if (File.Exists(backup)) File.Delete(backup);
        File.Move(db, backup);
        try
        {
            File.Move(temp, db);
        }
        catch
        {
            File.Move(backup, db);
            throw;
        }

        int clearedTypeOverrides = 0;
        if (File.Exists(overlayPath))
        {
            using var layered = new CatalogStore(db, overlayPath);
            clearedTypeOverrides = layered.ClearTypeOverrides();
            layered.Checkpoint();
        }
        total.Stop();

        var output = new
        {
            mode = "layered-overlay-kept",
            dbPath = db,
            newBasePath = newBase,
            backupPath = backup,
            overlayPath,
            overlayExisted,
            workspace = ws?.Name,
            workspaceActiveMods = ws?.ActiveMods,
            localUpdateCount = localUpdates.Count,
            localUpdateSources = localUpdates.Select(r => r.SourceId).ToList(),
            overlaySourcesMissingInNewBase = overlaySourcesMissing,
            replayed = Array.Empty<object>(),
            skipped = Array.Empty<object>(),
            failed = Array.Empty<object>(),
            clearedTypeOverrides,
            elapsedSeconds = Math.Round(total.Elapsed.TotalSeconds, 2),
            peakWorkingSetMb = PeakMb(),
            dbBytes = FileSetBytes(db) + (overlayExisted ? FileSetBytes(overlayPath) : 0),
            notes = new[]
            {
                "Layered mode: the new base pack replaced the base database; the previous base is kept at backupPath.",
                "The local overlay was not replayed or rewritten: its full source snapshots remain authoritative over the new base.",
                clearedTypeOverrides > 0
                    ? $"Cleared {clearedTypeOverrides} derived C# type-source override(s) from the overlay because they were hydrated against the previous base/game DLL; re-run hydrate if body search is wanted."
                    : "No derived C# type-source overrides needed clearing.",
                ws is null
                    ? "No --workspace was supplied; workspace validation was skipped. Use the same base+overlay paths in later queries."
                    : $"Workspace '{ws.Name}' was validated against the new base pack before the swap; use the same --workspace file in later queries.",
            },
        };
        Emit(output, o.Optional("out"));
        return 0;
    }

    private static int RevertMod(CliOptions o)
    {
        var sw = Stopwatch.StartNew();
        string db = Path.GetFullPath(o.Require("db"));
        string overlay = Path.GetFullPath(o.Require("overlay"));
        string packageId = o.Require("package-id");
        using var store = new CatalogStore(db, overlay);
        var overlayIds = store.ListOverlaySources();
        string? target = overlayIds.FirstOrDefault(s => s.Equals(packageId, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            var rows = store.ListSources();
            var row = rows.FirstOrDefault(r => string.Equals(r.SourceId, packageId, StringComparison.OrdinalIgnoreCase))
                      ?? rows.FirstOrDefault(r => string.Equals(r.PackageId, packageId, StringComparison.OrdinalIgnoreCase));
            if (row is null)
                throw new KeyNotFoundException($"Package/source '{packageId}' was not found in the catalog or overlay.");
            target = row.SourceId;
        }
        var report = store.RevertSource(target);
        store.Checkpoint();
        sw.Stop();
        var output = new
        {
            report.SourceId,
            report.PackageId,
            report.WasOverlaySource,
            report.RemovedSymbols,
            report.RemovedFiles,
            report.RemovedLocalUpdates,
            report.RemovedEdges,
            revertedToBase = report.WasOverlaySource || report.RemovedSymbols > 0 || report.RemovedFiles > 0,
            overlayPath = store.OverlayPath,
            elapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            peakWorkingSetMb = PeakMb(),
            dbBytes = store.DatabaseBytes(),
        };
        Emit(output, o.Optional("out"));
        return 0;
    }

    private static string ResolveModsConfig(string? provided)
    {
        if (!string.IsNullOrWhiteSpace(provided)) return Path.GetFullPath(provided);
        string? userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string candidate = Path.Combine(userProfile, "AppData", "LocalLow", "Ludeon Studios", "RimWorld by Ludeon Studios", "Config", "ModsConfig.xml");
            if (File.Exists(candidate)) return candidate;
        }
        throw new ArgumentException("ModsConfig.xml was not found automatically; pass --mods-config <path>.");
    }

    private static string RelPath(string root, string fullPath)
        => Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static long FileSetBytes(string path)
    {
        long total = 0;
        foreach (string p in new[] { path, path + "-wal", path + "-shm" })
            if (File.Exists(p)) total += new FileInfo(p).Length;
        return total;
    }

    private static double PeakMb()
        => Math.Round(Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0, 1);

    private static void Emit(object value, string? outPath)
    {
        string json = JsonSerializer.Serialize(value, JsonOptions);
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            string full = Path.GetFullPath(outPath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, json, new UTF8Encoding(false));
            Console.WriteLine($"wrote {full}");
        }
        else
        {
            Console.WriteLine(json);
        }
    }
}

internal sealed class CliOptions
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public static CliOptions Parse(string[] args)
    {
        var o = new CliOptions();
        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Unexpected positional argument: {arg}");
            string key = arg[2..];
            string value = string.Empty;
            int eq = key.IndexOf('=');
            if (eq >= 0)
            {
                value = key[(eq + 1)..];
                key = key[..eq];
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++i];
            }
            o._values[key] = value;
        }
        return o;
    }

    public string Require(string key)
    {
        if (!_values.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"Missing required option --{key}.");
        return value;
    }

    public string? Optional(string key)
        => _values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    public int GetInt(string key, int defaultValue)
    {
        if (!_values.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value)) return defaultValue;
        if (!int.TryParse(value, out int parsed)) throw new ArgumentException($"Option --{key} must be an integer.");
        return parsed;
    }

    public bool Flag(string key) => _values.ContainsKey(key);
}
