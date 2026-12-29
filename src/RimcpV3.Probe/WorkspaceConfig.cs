using System.Text.Json;

namespace RimcpV3.Probe;

/// <summary>
/// A workspace selects enabled indexed sources and their load order without
/// rebuilding the base catalog. It intentionally contains only the active
/// source order (plus optional name/notes); content stays in SQLite.
/// </summary>
public sealed class WorkspaceConfig
{
    public string? Name { get; set; }
    public List<string> ActiveMods { get; set; } = new();
    public string? Notes { get; set; }

    public static WorkspaceConfig Load(string path)
    {
        string full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("Workspace config not found.", full);
        var cfg = JsonSerializer.Deserialize<WorkspaceConfig>(File.ReadAllText(full), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) ?? throw new InvalidDataException("Workspace config is empty.");
        if (cfg.ActiveMods is null || cfg.ActiveMods.Count == 0)
            throw new InvalidDataException("Workspace config must contain a non-empty activeMods array.");
        cfg.ActiveMods = cfg.ActiveMods.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();
        if (cfg.ActiveMods.Count == 0)
            throw new InvalidDataException("Workspace config activeMods contains no usable entries.");
        if (string.IsNullOrWhiteSpace(cfg.Name))
            cfg.Name = Path.GetFileNameWithoutExtension(full);
        return cfg;
    }
}

/// <summary>
/// A workspace config resolved against one catalog:
/// - ActiveMods: canonical source ids in workspace load order (XML Defs/patches).
/// - SearchSources: ActiveMods plus always-on game code sources. Game assembly
///   is not a mod the player enables in ModsConfig, so it must not disappear
///   from search just because a workspace is active.
/// </summary>
public sealed class WorkspaceContext
{
    public WorkspaceConfig Config { get; }
    public string Name => Config.Name ?? "workspace";
    public IReadOnlyList<string> ActiveMods { get; }
    public IReadOnlyList<string> SearchSources { get; }

    private WorkspaceContext(WorkspaceConfig config, List<string> activeMods, List<string> searchSources)
    {
        Config = config;
        ActiveMods = activeMods;
        SearchSources = searchSources;
    }

    public static WorkspaceContext Load(string path, CatalogStore store)
        => Load(path, store.ListSources());

    public static WorkspaceContext Load(string path, IReadOnlyCollection<SourceInfoRow> sources)
    {
        var config = WorkspaceConfig.Load(Path.GetFullPath(path));
        var byId = new Dictionary<string, SourceInfoRow>(StringComparer.OrdinalIgnoreCase);
        // Actual source ids are authoritative; fill them first so a shared
        // packageId (game.assembly-csharp also reports Ludeon.RimWorld) can
        // never shadow the Core source regardless of listing order.
        foreach (var src in sources)
            byId.TryAdd(src.SourceId, src);
        foreach (var src in sources)
            if (!string.IsNullOrWhiteSpace(src.PackageId)) byId.TryAdd(src.PackageId, src);

        var missing = config.ActiveMods.Where(id => !byId.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"Workspace '{config.Name}' references source(s) not present in the catalog: {string.Join(", ", missing)}. " +
                "Rebuild with --include-mods or fix activeMods.");

        var active = new List<string>();
        var activeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in config.ActiveMods)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            string canonical = byId[id].SourceId;
            if (activeSet.Add(canonical)) active.Add(canonical);
        }
        config.ActiveMods = active.ToList();

        var search = new List<string>(active);
        var searchSet = new HashSet<string>(active, StringComparer.OrdinalIgnoreCase);
        // First-party code sources (Assembly-CSharp plus optional Waylith/UnityStubs
        // engine sources) are always available and not listed in a player's
        // ModsConfig. Keep them searchable under every workspace.
        foreach (var src in sources)
        {
            if (!string.Equals(src.Kind, "game_assembly", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(src.Kind, "game_engine", StringComparison.OrdinalIgnoreCase)) continue;
            if (searchSet.Add(src.SourceId)) search.Add(src.SourceId);
        }
        return new WorkspaceContext(config, active, search);
    }
}
