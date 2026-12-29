namespace RimcpV3.Probe;

public sealed record ModCodeFiles(IReadOnlyList<string> DllPaths, IReadOnlyList<string> SourceFiles);

/// <summary>
/// Collects mod-managed C# artifacts under the mod's selected LoadFolders:
/// - &lt;selectedFolder&gt;/Assemblies/*.dll (top-level, matching how RimWorld loads assemblies)
/// - &lt;selectedFolder&gt;/Source/**/*.cs (raw source when the author ships it; obj/bin skipped)
/// Raw source is optional and treated as read-only documentation/index content.
/// </summary>
public static class ModCodeCollector
{
    public static ModCodeFiles Collect(string rootPath, IReadOnlyList<string> selectedFolders)
    {
        string root = Path.GetFullPath(rootPath);
        var roots = new List<string>();
        var rootSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddRoot(string dir)
        {
            string full = Path.GetFullPath(dir);
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                if (rootSeen.Add(full)) roots.Add(full);
            }
        }
        AddRoot(root);
        foreach (string folder in selectedFolders)
        {
            if (string.IsNullOrWhiteSpace(folder) || folder == ".") continue;
            AddRoot(Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar)));
        }

        var dlls = new List<string>();
        var sources = new List<string>();
        var dllSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var srcSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string r in roots)
        {
            string asmDir = Path.Combine(r, "Assemblies");
            if (Directory.Exists(asmDir))
            {
                foreach (string dll in Directory.EnumerateFiles(asmDir, "*.dll", SearchOption.TopDirectoryOnly)
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string full = Path.GetFullPath(dll);
                    if (dllSeen.Add(full)) dlls.Add(full);
                }
            }
            string srcDir = Path.Combine(r, "Source");
            if (Directory.Exists(srcDir))
            {
                foreach (string cs in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories)
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string full = Path.GetFullPath(cs);
                    string[] parts = full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (parts.Any(p => p.Equals("obj", StringComparison.OrdinalIgnoreCase)
                                       || p.Equals("bin", StringComparison.OrdinalIgnoreCase)
                                       || p.Equals(".git", StringComparison.OrdinalIgnoreCase))) continue;
                    if (srcSeen.Add(full)) sources.Add(full);
                }
            }
        }
        return new ModCodeFiles(dlls, sources);
    }
}
