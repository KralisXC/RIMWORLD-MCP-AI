using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace RimcpV3.Probe;

public sealed record ModFileRow(string RelPath, string ContentHash, string Kind, string FullPath, long Bytes);

public sealed class ModStatusOptions
{
    public string? Game { get; init; }
    public string? ModsConfig { get; init; }
    public string? LocalMods { get; init; }
    public string? Workshop { get; init; }
}

public sealed record ModFileChange(string Category, string Change, string Path, string? Detail = null);

public sealed record ModStatusEntry(
    string SourceId,
    string? PackageId,
    string Name,
    string Kind,
    string RootPath,
    string? ImagePath,
    string Fingerprint,
    bool EnabledInConfig,
    string? IndexedVersion,
    string? CurrentVersion,
    string UpdateState,
    string FormatState,
    int XmlFilesIndexed,
    int XmlFilesCurrent,
    int CodeFilesIndexed,
    int CodeFilesCurrent,
    int AddedXml,
    int ChangedXml,
    int DeletedXml,
    int AddedCode,
    int ChangedCode,
    int DeletedCode,
    int MetadataChanges,
    IReadOnlyList<ModFileChange> Changes,
    IReadOnlyList<string> FormatErrors,
    IReadOnlyList<string> FormatWarnings,
    IReadOnlyList<string> Notes);

public sealed record ModsStatusReport(
    string DbPath,
    string? OverlayPath,
    string GeneratedAt,
    string GameDir,
    string ModsConfig,
    string TargetVersion,
    bool CodeIndexed,
    int ModCount,
    int EnabledCount,
    int UpdatedCount,
    int UpToDateCount,
    int FormatIssueCount,
    IReadOnlyList<ModStatusEntry> Mods);

/// <summary>
/// Local mod drift + format inspector. Compares current files under the
/// indexed LoadFolders selection with hashes recorded in the catalog, and runs
/// lightweight About/LoadFolders/XML/DLL format checks. It never edits mod
/// files and does not call Steam or any network service.
/// </summary>
public static class ModStatusInspector
{
    public sealed record ResolvedStatusSources(
        string GameDir,
        string ModsConfig,
        string TargetVersion,
        string LocalMods,
        string? Workshop,
        HashSet<string> Active,
        List<ResolvedSource> Sources);

    public static ResolvedStatusSources ResolveCurrentSources(CatalogStore store, ModStatusOptions opt)
    {
        string gameDir = Path.GetFullPath(opt.Game ?? store.GetMeta("game_dir")
            ?? throw new InvalidOperationException("Catalog has no game_dir metadata; pass --game <dir>."));
        string modsConfig = Path.GetFullPath(opt.ModsConfig ?? store.GetMeta("mods_config")
            ?? throw new InvalidOperationException("Catalog has no mods_config metadata; pass --mods-config <file>."));
        string localMods = Path.GetFullPath(opt.LocalMods ?? store.GetMeta("local_mods") ?? Path.Combine(gameDir, "Mods"));
        string? workshop = opt.Workshop ?? store.GetMeta("workshop_root");
        if (!string.IsNullOrWhiteSpace(workshop)) workshop = Path.GetFullPath(workshop);
        string targetVersion = store.GetMeta("target_version") ?? string.Empty;
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolver = new SourceResolver();
        GameInstallation? inst = null;
        if (File.Exists(modsConfig))
        {
            try
            {
                inst = resolver.ReadModsConfig(modsConfig, gameDir);
                targetVersion = inst.TargetVersion;
                foreach (string id in inst.ActivePackageIds) active.Add(id);
            }
            catch { /* fall back to catalog active_order */ }
        }
        if (active.Count == 0)
        {
            string? orderJson = store.GetMeta("active_order");
            if (!string.IsNullOrWhiteSpace(orderJson))
            {
                try
                {
                    foreach (string? id in System.Text.Json.JsonSerializer.Deserialize<List<string>>(orderJson) ?? new())
                        if (!string.IsNullOrWhiteSpace(id)) active.Add(id);
                }
                catch { }
            }
        }
        inst ??= new GameInstallation
        {
            GameDir = gameDir,
            GameVersionFull = targetVersion,
            TargetVersion = targetVersion,
            ActivePackageIds = active.ToList(),
        };

        // Resolve current sources from the selected game/Mods/workshop directories
        // every scan, so changing directories in the launcher takes effect without
        // rebuilding the catalog. Catalog rows supply the baseline hashes.
        string localRoot = localMods;
        string? singleLocal = null;
        if (Directory.Exists(localMods) && SourceResolver.FindAbout(localMods) is not null)
        {
            singleLocal = localMods;
            localRoot = Path.GetDirectoryName(localMods) ?? localMods;
        }
        string? workshopRoot = string.IsNullOrWhiteSpace(workshop) ? null : workshop;
        string? singleWorkshop = null;
        if (workshopRoot is not null && Directory.Exists(workshopRoot) && SourceResolver.FindAbout(workshopRoot) is not null)
        {
            singleWorkshop = workshopRoot;
            workshopRoot = Path.GetDirectoryName(workshopRoot) ?? workshopRoot;
        }
        var packages = resolver.DiscoverPackages(gameDir, localRoot, workshopRoot);
        if (singleLocal is not null)
        {
            foreach (string key in packages.Where(kv => kv.Value.Kind == "local_mod"
                         && !SamePath(kv.Value.RootPath, singleLocal)).Select(kv => kv.Key).ToList())
                packages.Remove(key);
        }
        if (singleWorkshop is not null)
        {
            foreach (string key in packages.Where(kv => kv.Value.Kind == "workshop_mod"
                         && !SamePath(kv.Value.RootPath, singleWorkshop)).Select(kv => kv.Key).ToList())
                packages.Remove(key);
        }

        var allSources = store.ListSources();
        var catalogSources = allSources
            .Where(s => s.Kind.Equals("official", StringComparison.OrdinalIgnoreCase)
                        || s.Kind.Equals("local_mod", StringComparison.OrdinalIgnoreCase)
                        || s.Kind.Equals("workshop_mod", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var allDbFiles = catalogSources.ToDictionary(s => s.SourceId, s => store.GetFiles(s.SourceId), StringComparer.OrdinalIgnoreCase);
        var wanted = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
        foreach (var pkg in packages.Values)
        {
            if (pkg.Kind == "official" && !string.IsNullOrWhiteSpace(pkg.PackageId))
                wanted.Add(pkg.PackageId);
        }
        if (singleLocal is not null)
        {
            var single = packages.Values.FirstOrDefault(p => p.Kind == "local_mod");
            if (single is not null) wanted.Add(single.PackageId);
        }
        if (singleWorkshop is not null)
        {
            var single = packages.Values.FirstOrDefault(p => p.Kind == "workshop_mod");
            if (single is not null) wanted.Add(single.PackageId);
        }
        foreach (var src in catalogSources)
        {
            string? id = src.PackageId ?? src.SourceId;
            if (!string.IsNullOrWhiteSpace(id)) wanted.Add(id);
        }
        var extraPackageIds = wanted.Where(id => !active.Contains(id)).ToList();
        var resolved = resolver.Resolve(inst, packages, includeGameAssembly: false, extraPackageIds)
            .Where(r => r.Source.Kind is "official" or "local_mod" or "workshop_mod")
            .OrderBy(r => r.Source.Kind.Equals("official", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(r => r.Source.SourceId.Equals("Ludeon.RimWorld", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(r => r.Source.SourceId, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new ResolvedStatusSources(gameDir, modsConfig, targetVersion, localMods, workshop, active, resolved);
    }

    public static ModsStatusReport Inspect(CatalogStore store, ModStatusOptions opt)
    {
        var ctx = ResolveCurrentSources(store, opt);
        var allSources = store.ListSources();
        var catalogSources = allSources
            .Where(s => s.Kind.Equals("official", StringComparison.OrdinalIgnoreCase)
                        || s.Kind.Equals("local_mod", StringComparison.OrdinalIgnoreCase)
                        || s.Kind.Equals("workshop_mod", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var allDbFiles = catalogSources.ToDictionary(s => s.SourceId, s => store.GetFiles(s.SourceId), StringComparer.OrdinalIgnoreCase);
        bool codeIndexed = string.Equals(store.GetMeta("mod_code_indexed"), "true", StringComparison.OrdinalIgnoreCase)
            || allDbFiles.Values.Any(list => list.Any(f => f.Kind is "dll" or "source"));

        var mods = new List<ModStatusEntry>();
        foreach (var rs in ctx.Sources)
        {
            var s = rs.Source;
            bool hasBaseline = allDbFiles.TryGetValue(s.SourceId, out var dbFiles);
            dbFiles ??= new List<ModFileRow>();
            var info = new SourceInfoRow(s.SourceId, s.Kind, s.PackageId, s.Name, s.Version, s.RootPath,
                s.GameVersion, s.SelectionBasis, s.SelectedFolders, s.Warnings, s.Status, 0, 0, "");
            mods.Add(InspectSource(info, dbFiles, codeIndexed, ctx.Active, ctx.TargetVersion, hasBaseline));
        }

        return new ModsStatusReport(
            store.DbPath, store.OverlayPath, DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            ctx.GameDir, ctx.ModsConfig, ctx.TargetVersion, codeIndexed,
            mods.Count,
            mods.Count(m => m.EnabledInConfig),
            mods.Count(m => m.UpdateState == "updated"),
            mods.Count(m => m.UpdateState == "up_to_date"),
            mods.Count(m => m.FormatState != "ok"),
            mods);
    }

    private static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static ModStatusEntry InspectSource(SourceInfoRow src, List<ModFileRow> dbFiles, bool codeIndexed,
        HashSet<string> active, string targetVersion, bool hasBaseline = true)
    {
        string root = src.RootPath;
        bool isOfficial = src.Kind.Equals("official", StringComparison.OrdinalIgnoreCase);
        string? indexedVersion = src.Version;
        string? currentVersion = null;
        bool enabled = active.Contains(src.SourceId)
            || (!string.IsNullOrWhiteSpace(src.PackageId) && active.Contains(src.PackageId));
        var changes = new List<ModFileChange>();
        var errors = new List<string>();
        var warnings = new List<string>();
        var notes = new List<string>();
        if (!hasBaseline)
            notes.Add("not indexed in the local catalog yet; current files are shown as added");

        var xmlDb = dbFiles.Where(f => f.Kind.Equals("xml", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f => f.RelPath, StringComparer.OrdinalIgnoreCase);
        var codeDb = dbFiles.Where(f => f.Kind is "dll" or "source")
            .ToDictionary(f => f.RelPath, StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(root))
        {
            errors.Add($"mod root directory not found: {root}");
            return new ModStatusEntry(src.SourceId, src.PackageId, src.Name, src.Kind, root, null, "", enabled,
                indexedVersion, currentVersion, "missing", "invalid",
                xmlDb.Count, 0, codeDb.Count, 0, 0, 0, 0, 0, 0, 0, 0,
                changes, errors, warnings, notes);
        }

        // ----- current XML files under the indexed LoadFolders selection -----
        var currentXml = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var currentXmlHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var scanWarnings = new List<string>();
        try
        {
            foreach (string full in SourceResolver.CollectXmlFiles(root, src.SelectedFolders, scanWarnings))
            {
                string rel = Rel(root, full);
                currentXml[rel] = full;
            }
        }
        catch (Exception ex) { errors.Add("XML file scan failed: " + ex.Message); }
        warnings.AddRange(scanWarnings.Distinct(StringComparer.Ordinal));

        foreach (var kv in currentXml.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            string hash = Sha256File(kv.Value);
            currentXmlHashes[kv.Key] = hash;
            if (!xmlDb.TryGetValue(kv.Key, out var old))
                changes.Add(new ModFileChange("xml", "added", kv.Key, null));
            else if (!old.ContentHash.Equals(hash, StringComparison.OrdinalIgnoreCase))
                changes.Add(new ModFileChange("xml", "changed", kv.Key, null));
        }
        foreach (string deleted in xmlDb.Keys.Where(k => !currentXml.ContainsKey(k)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            changes.Add(new ModFileChange("xml", "deleted", deleted, null));

        // ----- current Mod DLLs / raw source files -----
        ModCodeFiles codeFiles;
        try { codeFiles = isOfficial ? new ModCodeFiles(Array.Empty<string>(), Array.Empty<string>()) : ModCodeCollector.Collect(root, src.SelectedFolders); }
        catch (Exception ex) { codeFiles = new ModCodeFiles(Array.Empty<string>(), Array.Empty<string>()); errors.Add("Mod code scan failed: " + ex.Message); }
        var currentCode = new Dictionary<string, (string Kind, string Full)>(StringComparer.OrdinalIgnoreCase);
        foreach (string dll in codeFiles.DllPaths) currentCode[Rel(root, dll)] = ("dll", dll);
        foreach (string cs in codeFiles.SourceFiles) currentCode[Rel(root, cs)] = ("source", cs);
        var currentCodeHashes = currentCode.ToDictionary(kv => kv.Key,
            kv => Sha256File(kv.Value.Full), StringComparer.OrdinalIgnoreCase);

        if (codeIndexed)
        {
            foreach (var kv in currentCode.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                string hash = currentCodeHashes[kv.Key];
                if (!codeDb.TryGetValue(kv.Key, out var old))
                    changes.Add(new ModFileChange(kv.Value.Kind, "added", kv.Key, null));
                else if (!old.ContentHash.Equals(hash, StringComparison.OrdinalIgnoreCase))
                    changes.Add(new ModFileChange(kv.Value.Kind, "changed", kv.Key, null));
            }
            foreach (var deleted in codeDb.Values.Where(f => !currentCode.ContainsKey(f.RelPath)).OrderBy(f => f.RelPath, StringComparer.OrdinalIgnoreCase))
                changes.Add(new ModFileChange(deleted.Kind, "deleted", deleted.RelPath, null));
        }
        else if (!isOfficial)
        {
            notes.Add("mod code not indexed; rebuild/pack with --include-mod-code to track DLL/source changes");
        }

        // ----- About.xml / package metadata & supported versions -----
        XElement? aboutRoot = null;
        string? aboutPath = FindSourceAbout(root, src.SelectedFolders, isOfficial);
        if (aboutPath is null) errors.Add("About/About.xml missing");
        else
        {
            try
            {
                var doc = XmlUtil.Load(aboutPath);
                aboutRoot = doc.Root;
                if (aboutRoot is null) errors.Add("About.xml is empty");
            }
            catch (Exception ex) { errors.Add("About.xml parse failed: " + ex.Message.Split('\n')[0]); }
        }
        if (aboutRoot is not null)
        {
            string? pkg = XmlUtil.ChildValue(aboutRoot, "packageId");
            string? name = XmlUtil.ChildValue(aboutRoot, "name");
            // RimWorld's About.xml manifest uses <modVersion>; some mods still
            // carry a legacy <version> element, so accept that only as fallback.
            string? ver = XmlUtil.ChildValue(aboutRoot, "modVersion") ?? XmlUtil.ChildValue(aboutRoot, "version");
            currentVersion = isOfficial ? null : ver;
            if (string.IsNullOrWhiteSpace(pkg)) errors.Add("About.xml: packageId missing");
            else
            {
                if (!string.Equals(pkg, src.PackageId ?? src.SourceId, StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"About.xml packageId '{pkg}' differs from indexed '{src.PackageId ?? src.SourceId}'");
                if (pkg.Any(char.IsWhiteSpace)) errors.Add($"About.xml packageId contains whitespace: '{pkg}'");
            }
            if (!isOfficial)
            {
                if (string.IsNullOrWhiteSpace(name)) errors.Add("About.xml: name missing");
                else if (!string.Equals(name, src.Name, StringComparison.Ordinal))
                    changes.Add(new ModFileChange("metadata", "name", "About/About.xml", $"{src.Name} -> {name}"));
                if (!string.IsNullOrWhiteSpace(ver) && !string.Equals(ver, src.Version, StringComparison.Ordinal))
                    changes.Add(new ModFileChange("metadata", "version", "About/About.xml", $"{src.Version ?? "?"} -> {ver}"));
                var sv = XmlUtil.Child(aboutRoot, "supportedVersions")?.Elements()
                    .Select(e => e.Value.Trim()).Where(v => v.Length > 0).ToList() ?? new List<string>();
                if (sv.Count == 0) warnings.Add("About.xml: supportedVersions is missing or empty");
                else if (!string.IsNullOrWhiteSpace(targetVersion) && !sv.Contains(targetVersion, StringComparer.OrdinalIgnoreCase))
                    warnings.Add($"supportedVersions does not include target {targetVersion} (shown as possibly unsupported by the game)");
            }
        }
        string? imagePath = aboutPath is null ? null : FindAboutImage(aboutPath);

        // ----- LoadFolders.xml + selected folders -----
        string loadFolders = Path.Combine(root, "LoadFolders.xml");
        if (!isOfficial && File.Exists(loadFolders))
        {
            try
            {
                var lf = XmlUtil.Load(loadFolders);
                if (lf.Root is null) warnings.Add("LoadFolders.xml is empty");
                else if (!lf.Root.Name.LocalName.Equals("loadFolders", StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"LoadFolders.xml root is <{lf.Root.Name.LocalName}>, expected <loadFolders>");
            }
            catch (Exception ex) { errors.Add("LoadFolders.xml parse failed: " + ex.Message.Split('\n')[0]); }
        }
        foreach (string folder in src.SelectedFolders)
        {
            if (string.IsNullOrWhiteSpace(folder) || folder == ".") continue;
            string dir = Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir)) warnings.Add($"selected LoadFolder not found: {folder}");
        }

        // ----- XML structure checks on current files -----
        foreach (var kv in currentXml.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var doc = XmlUtil.Load(kv.Value);
                var r = doc.Root;
                if (r is null) { errors.Add($"{kv.Key}: empty XML document"); continue; }
                string rn = r.Name.LocalName;
                if (rn.Equals("Defs", StringComparison.OrdinalIgnoreCase))
                {
                    // Def element names are mod-defined (AlienRaceSettings, RulePackDef, ...),
                    // so only the root shape is checked here.
                }
                else if (rn.Equals("Patch", StringComparison.OrdinalIgnoreCase))
                {
                    int ops = r.Elements().Count(e => e.Name.LocalName.Equals("Operation", StringComparison.OrdinalIgnoreCase));
                    if (ops == 0 && !isOfficial) warnings.Add($"{kv.Key}: <Patch> contains no Operation elements");
                }
                else
                {
                    warnings.Add($"{kv.Key}: unexpected root <{rn}> (expected Defs or Patch)");
                }
            }
            catch (Exception ex) { errors.Add($"{kv.Key}: XML parse failed: {ex.Message.Split('\n')[0]}"); }
        }
        if (currentXml.Count == 0)
        {
            if (codeFiles.DllPaths.Count == 0 && codeFiles.SourceFiles.Count == 0)
                warnings.Add("no XML or code files found under Defs/Patches, Assemblies, or Source");
            else
                notes.Add("XML-less/code-only mod (no Defs/Patches XML)");
        }

        // ----- managed DLL readability -----
        foreach (string dll in codeFiles.DllPaths)
        {
            try { System.Reflection.AssemblyName.GetAssemblyName(dll); }
            catch (Exception ex) { errors.Add($"{Rel(root, dll)}: not a readable managed assembly ({ex.GetType().Name})"); }
        }

        int addedXml = changes.Count(c => c.Category == "xml" && c.Change == "added");
        int changedXml = changes.Count(c => c.Category == "xml" && c.Change == "changed");
        int deletedXml = changes.Count(c => c.Category == "xml" && c.Change == "deleted");
        int addedCode = changes.Count(c => c.Category is "dll" or "source" && c.Change == "added");
        int changedCode = changes.Count(c => c.Category is "dll" or "source" && c.Change == "changed");
        int deletedCode = changes.Count(c => c.Category is "dll" or "source" && c.Change == "deleted");
        int metadataChanges = changes.Count(c => c.Category == "metadata");
        string updateState = changes.Count > 0 ? "updated" : "up_to_date";
        string formatState = errors.Count > 0 ? "invalid" : warnings.Count > 0 ? "warning" : "ok";
        string fingerprint = ComputeFingerprint(aboutPath, aboutRoot, currentXmlHashes, currentCodeHashes, currentVersion);

        return new ModStatusEntry(
            src.SourceId, src.PackageId, src.Name, src.Kind, root, imagePath, fingerprint, enabled,
            indexedVersion, currentVersion ?? indexedVersion, updateState, formatState,
            xmlDb.Count, currentXml.Count, codeDb.Count, currentCode.Count,
            addedXml, changedXml, deletedXml, addedCode, changedCode, deletedCode, metadataChanges,
            changes, errors, warnings, notes);
    }

    private static string Rel(string root, string full)
        => Path.GetRelativePath(root, full).Replace('\\', '/');

    private static string? FindSourceAbout(string root, IReadOnlyList<string> selectedFolders, bool isOfficial)
    {
        if (!isOfficial) return SourceResolver.FindAbout(root);
        foreach (string folder in selectedFolders)
        {
            string dir = string.IsNullOrWhiteSpace(folder) || folder == "."
                ? root
                : Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar));
            string? about = SourceResolver.FindAbout(dir);
            if (about is not null) return about;
        }
        return null;
    }

    private static string? FindAboutImage(string aboutPath)
    {
        string? dir = Path.GetDirectoryName(aboutPath);
        if (dir is null || !Directory.Exists(dir)) return null;
        string[] candidates =
        {
            "Preview.png", "Preview.jpg", "Preview.jpeg", "Preview.webp", "Preview.gif",
            "ModIcon.png", "ModIcon.jpg", "ModIcon.jpeg", "Icon.png", "Icon.jpg", "Icon.jpeg",
        };
        string[] files;
        try { files = Directory.GetFiles(dir); }
        catch { return null; }
        foreach (string candidate in candidates)
        {
            string? match = files.FirstOrDefault(f =>
                Path.GetFileName(f).Equals(candidate, StringComparison.OrdinalIgnoreCase));
            if (match is null) continue;
            try { if (new FileInfo(match).Length <= 16L * 1024 * 1024) return Path.GetFullPath(match); }
            catch { }
        }
        return null;
    }

    private static string ComputeFingerprint(string? aboutPath, XElement? aboutRoot,
        IReadOnlyDictionary<string, string> xmlHashes, IReadOnlyDictionary<string, string> codeHashes,
        string? version)
    {
        var sb = new StringBuilder();
        sb.Append(aboutRoot is null ? "" : XmlUtil.ChildValue(aboutRoot, "name") ?? "").Append('\n');
        sb.Append(aboutRoot is null ? "" : XmlUtil.ChildValue(aboutRoot, "packageId") ?? "").Append('\n');
        sb.Append(version ?? "").Append('\n');
        sb.Append(aboutPath is not null && File.Exists(aboutPath) ? Sha256File(aboutPath) : "").Append('\n');
        foreach (var kv in xmlHashes.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append("xml:").Append(kv.Key).Append(':').Append(kv.Value).Append('\n');
        foreach (var kv in codeHashes.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append("code:").Append(kv.Key).Append(':').Append(kv.Value).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

}
