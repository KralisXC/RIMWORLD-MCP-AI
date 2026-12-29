using System.Text.RegularExpressions;

namespace RimcpV3.Probe;

/// <summary>
/// Resolves the current game installation and active mods. Phase 1 deliberately
/// supports only a conservative subset: About.xml, LoadFolders.xml (case
/// insensitive), version folders and Defs/Patches XML. Unsupported shapes are
/// reported instead of being guessed.
/// </summary>
public sealed class SourceResolver
{
    private static readonly Regex ActivationSplit = new(@"[;,\s]+", RegexOptions.Compiled);

    private readonly List<string> _warnings = new();
    public IReadOnlyList<string> Warnings => _warnings;

    public GameInstallation ReadModsConfig(string modsConfigPath, string gameDir)
    {
        if (!File.Exists(modsConfigPath))
            throw new FileNotFoundException("ModsConfig.xml not found.", modsConfigPath);

        var doc = XmlUtil.Load(modsConfigPath);
        var root = doc.Root ?? throw new InvalidDataException("ModsConfig.xml has no root.");
        string fullVersion = XmlUtil.ChildValue(root, "version") ?? "unknown";
        var match = Regex.Match(fullVersion, @"\d+\.\d+");
        string targetVersion = match.Success ? match.Value : throw new InvalidDataException("Cannot read major.minor game version from ModsConfig.xml.");
        var active = XmlUtil.Child(root, "activeMods")?.Elements()
            .Select(e => e.Value.Trim())
            .Where(v => v.Length > 0)
            .ToList() ?? new List<string>();
        return new GameInstallation
        {
            GameDir = Path.GetFullPath(gameDir),
            GameVersionFull = fullVersion,
            TargetVersion = targetVersion,
            ActivePackageIds = active,
        };
    }

    public Dictionary<string, ModPackage> DiscoverPackages(string gameDir, string localModsDir, string? workshopRoot)
    {
        var map = new Dictionary<string, ModPackage>(StringComparer.OrdinalIgnoreCase);

        string dataDir = Path.Combine(gameDir, "Data");
        if (Directory.Exists(dataDir))
        {
            foreach (string dir in Directory.EnumerateDirectories(dataDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                string about = Path.Combine(dir, "About", "About.xml");
                var pkg = ReadPackage(dir, about, "official", true, Path.GetFileName(dir));
                if (pkg is not null) map.TryAdd(pkg.PackageId, pkg);
            }
        }

        if (Directory.Exists(localModsDir))
        {
            foreach (string dir in Directory.EnumerateDirectories(localModsDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                string? about = FindAbout(dir);
                if (about is null) continue;
                var pkg = ReadPackage(dir, about, "local_mod", false, null);
                if (pkg is not null) map.TryAdd(pkg.PackageId, pkg);
            }
        }

        if (!string.IsNullOrWhiteSpace(workshopRoot) && Directory.Exists(workshopRoot))
        {
            foreach (string dir in Directory.EnumerateDirectories(workshopRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                string? about = FindAbout(dir);
                if (about is null) continue;
                var pkg = ReadPackage(dir, about, "workshop_mod", false, null);
                if (pkg is not null) map.TryAdd(pkg.PackageId, pkg);
            }
        }
        else if (!string.IsNullOrWhiteSpace(workshopRoot))
        {
            _warnings.Add($"workshop root not found: {workshopRoot}");
        }

        return map;
    }

    public List<ResolvedSource> Resolve(
        GameInstallation inst,
        IReadOnlyDictionary<string, ModPackage> packages,
        bool includeGameAssembly,
        IReadOnlyList<string>? extraPackageIds = null)
    {
        var selected = new List<ResolvedSource>();
        var orderIds = new List<string>(inst.ActivePackageIds);
        if (extraPackageIds is not null)
        {
            foreach (string extra in extraPackageIds)
            {
                if (string.IsNullOrWhiteSpace(extra)) continue;
                if (!orderIds.Contains(extra, StringComparer.OrdinalIgnoreCase)) orderIds.Add(extra.Trim());
            }
        }
        var activeSet = new HashSet<string>(orderIds, StringComparer.OrdinalIgnoreCase);

        foreach (string packageId in orderIds)
        {
            if (!packages.TryGetValue(packageId, out var pkg))
            {
                _warnings.Add($"active package not found in game/local/workshop: {packageId}");
                continue;
            }
            if (pkg.IsOfficial)
            {
                var folders = new[] { pkg.OfficialDataFolder! };
                var xml = CollectXmlFiles(pkg.RootPath, folders, _warnings);
                var src = new SelectedSource
                {
                    SourceId = pkg.PackageId,
                    Kind = "official",
                    PackageId = pkg.PackageId,
                    Name = pkg.Name,
                    Version = pkg.Version,
                    RootPath = pkg.RootPath,
                    GameVersion = inst.TargetVersion,
                    SelectionBasis = $"official Data folder for game {inst.TargetVersion}",
                    SelectedFolders = folders,
                    Warnings = Array.Empty<string>(),
                    Status = "indexed",
                };
                selected.Add(new ResolvedSource(src, xml));
                continue;
            }

            if (pkg.SupportedVersions.Count > 0 && !pkg.SupportedVersions.Contains(inst.TargetVersion, StringComparer.OrdinalIgnoreCase))
            {
                var src = new SelectedSource
                {
                    SourceId = pkg.PackageId,
                    Kind = pkg.Kind,
                    PackageId = pkg.PackageId,
                    Name = pkg.Name,
                    Version = pkg.Version,
                    RootPath = pkg.RootPath,
                    GameVersion = inst.TargetVersion,
                    SelectionBasis = "skipped: target game version is not listed in About.xml supportedVersions",
                    Warnings = new[] { $"supportedVersions does not include {inst.TargetVersion}" },
                    Status = "skipped_unsupported",
                };
                selected.Add(new ResolvedSource(src, Array.Empty<string>()));
                continue;
            }

            var load = SelectModFolders(pkg.RootPath, inst.TargetVersion, activeSet, _warnings);
            var xmlFiles = CollectXmlFiles(pkg.RootPath, load.Folders, _warnings);
            var warnings = new List<string>();
            if (xmlFiles.Count == 0)
                warnings.Add("no XML files selected under Defs/Patches; the mod may be code-only or use an unsupported layout");

            var modFolder = Path.Combine(pkg.RootPath, "Assemblies");
            if (Directory.Exists(modFolder))
                warnings.Add("mod assemblies are not indexed by this phase-1 probe (only game Assembly-CSharp.dll is indexed for C#)");

            var source = new SelectedSource
            {
                SourceId = pkg.PackageId,
                Kind = pkg.Kind,
                PackageId = pkg.PackageId,
                Name = pkg.Name,
                Version = pkg.Version,
                RootPath = pkg.RootPath,
                GameVersion = inst.TargetVersion,
                SelectionBasis = load.Basis,
                SelectedFolders = load.Folders,
                Warnings = warnings,
                Status = "indexed",
            };
            selected.Add(new ResolvedSource(source, xmlFiles));
        }

        if (includeGameAssembly)
        {
            string dll = Path.Combine(inst.GameDir, "Assembly-CSharp.dll");
            bool exists = File.Exists(dll);
            var src = new SelectedSource
            {
                SourceId = "game.assembly-csharp",
                Kind = "game_assembly",
                PackageId = "Ludeon.RimWorld",
                Name = "Assembly-CSharp.dll",
                Version = inst.GameVersionFull,
                RootPath = inst.GameDir,
                GameVersion = inst.TargetVersion,
                SelectionBasis = "current game root Assembly-CSharp.dll",
                SelectedFolders = Array.Empty<string>(),
                Warnings = exists ? Array.Empty<string>() : new[] { "Assembly-CSharp.dll not found" },
                Status = exists ? "indexed" : "missing",
                DllPath = dll,
            };
            selected.Add(new ResolvedSource(src, Array.Empty<string>()));
        }

        return selected;
    }

    public static string? FindAbout(string modDir)
    {
        string a = Path.Combine(modDir, "About", "About.xml");
        if (File.Exists(a)) return a;
        // Be tolerant of case differences on case-sensitive file systems.
        string aboutDir = Path.Combine(modDir, "About");
        if (!Directory.Exists(aboutDir)) return null;
        return Directory.EnumerateFiles(aboutDir)
            .FirstOrDefault(f => Path.GetFileName(f).Equals("About.xml", StringComparison.OrdinalIgnoreCase));
    }

    private ModPackage? ReadPackage(string root, string? aboutPath, string kind, bool official, string? officialFolder)
    {
        if (aboutPath is null || !File.Exists(aboutPath)) return null;
        try
        {
            var doc = XmlUtil.Load(aboutPath);
            var rootEl = doc.Root;
            if (rootEl is null) return null;
            string? packageId = XmlUtil.ChildValue(rootEl, "packageId");
            if (string.IsNullOrWhiteSpace(packageId))
            {
                _warnings.Add($"About.xml has no packageId, skipped: {aboutPath}");
                return null;
            }
            return new ModPackage
            {
                PackageId = packageId,
                Name = XmlUtil.ChildValue(rootEl, "name") ?? packageId,
                Version = XmlUtil.ChildValue(rootEl, "modVersion"),
                RootPath = official ? Path.GetFullPath(Path.Combine(root, "..")) : Path.GetFullPath(root),
                Kind = kind,
                IsOfficial = official,
                OfficialDataFolder = officialFolder,
                SupportedVersions = XmlUtil.Child(rootEl, "supportedVersions")?.Elements()
                    .Select(e => e.Value.Trim())
                    .Where(v => v.Length > 0)
                    .ToList() ?? new List<string>(),
            };
        }
        catch (Exception ex)
        {
            _warnings.Add($"failed to read About.xml ({aboutPath}): {ex.Message}");
            return null;
        }
    }

    private (IReadOnlyList<string> Folders, string Basis) SelectModFolders(
        string root, string targetVersion, IReadOnlySet<string> activeSet, List<string> warnings)
    {
        string? loadPath = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(f => Path.GetFileName(f).Equals("loadFolders.xml", StringComparison.OrdinalIgnoreCase));

        if (loadPath is not null)
        {
            try
            {
                var doc = XmlUtil.Load(loadPath);
                var versionEl = doc.Root?.Elements()
                    .FirstOrDefault(e => e.Name.LocalName.Equals("v" + targetVersion, StringComparison.OrdinalIgnoreCase)
                                      || e.Name.LocalName.Equals(targetVersion, StringComparison.OrdinalIgnoreCase));
                if (versionEl is not null)
                {
                    var folders = new List<string>();
                    foreach (var li in versionEl.Elements())
                    {
                        string rel = NormalizeRel(li.Value);
                        if (rel.Length == 0) continue;
                        string? condition = li.Attributes()
                            .FirstOrDefault(a => a.Name.LocalName.Equals("IfModActive", StringComparison.OrdinalIgnoreCase))?.Value;
                        if (!string.IsNullOrWhiteSpace(condition))
                        {
                            var required = ActivationSplit.Split(condition).Where(s => s.Length > 0).ToList();
                            if (required.Count == 0 || required.Any(p => !activeSet.Contains(p)))
                            {
                                warnings.Add($"loadFolders entry '{rel}' skipped because IfModActive='{condition}' was not satisfied");
                                continue;
                            }
                        }
                        if (!IsSafeRelative(rel))
                        {
                            warnings.Add($"loadFolders entry rejected (unsafe path): {li.Value.Trim()}");
                            continue;
                        }
                        if (!folders.Contains(rel, StringComparer.OrdinalIgnoreCase))
                            folders.Add(rel);
                    }
                    if (folders.Count > 0)
                    {
                        return (folders, $"loadFolders.xml <v{targetVersion}>" +
                                         (versionEl.Elements().Any(e => e.Attributes().Any(a => a.Name.LocalName.Equals("IfModActive", StringComparison.OrdinalIgnoreCase)))
                                             ? " (IfModActive conditions evaluated against current ModsConfig)"
                                             : string.Empty));
                    }
                }
                warnings.Add($"loadFolders.xml exists but has no usable entry for v{targetVersion}; using fallback root/current-version folders");
            }
            catch (Exception ex)
            {
                warnings.Add($"failed to parse loadFolders.xml, using fallback: {ex.Message}");
            }
        }

        var fallback = new List<string> { "." };
        foreach (string candidate in new[] { targetVersion, "v" + targetVersion })
        {
            if (Directory.Exists(Path.Combine(root, candidate)) && !fallback.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                fallback.Add(candidate);
        }
        return (fallback, $"fallback: root + existing target-version folders ({targetVersion})");
    }

    private static string NormalizeRel(string raw)
    {
        string value = (raw ?? string.Empty).Trim().Replace('\\', '/');
        while (value.StartsWith("./", StringComparison.Ordinal)) value = value[2..];
        value = value.TrimEnd('/');
        if (value == "/" || value.Length == 0) return ".";
        return value;
    }

    private static bool IsSafeRelative(string rel)
    {
        if (Path.IsPathRooted(rel)) return false;
        if (rel == ".") return true;
        return rel.Split('/').All(seg => seg is not (".." or ""));
    }

    public static List<string> CollectXmlFiles(string root, IReadOnlyList<string> selectedFolders, List<string> warnings)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string rootFull = Path.GetFullPath(root);

        foreach (string rel in selectedFolders)
        {
            string folder = rel == "." ? rootFull : Path.GetFullPath(Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!folder.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"selected folder escapes mod root, skipped: {rel}");
                continue;
            }
            if (!Directory.Exists(folder))
            {
                warnings.Add($"selected folder not found, skipped: {rel}");
                continue;
            }

            foreach (string sub in new[] { "Defs", "Patches" })
            {
                if (!Directory.Exists(folder)) continue;
                string? contentDir = Directory.EnumerateDirectories(folder, "*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(d => Path.GetFileName(d).Equals(sub, StringComparison.OrdinalIgnoreCase));
                if (contentDir is null) continue;
                foreach (string f in Directory.EnumerateFiles(contentDir, "*.xml", SearchOption.AllDirectories))
                {
                    string full = Path.GetFullPath(f);
                    if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                    {
                        warnings.Add($"XML path escapes source root, skipped: {f}");
                        continue;
                    }
                    if (seen.Add(full)) files.Add(full);
                }
            }
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }
}
