using System.ComponentModel;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using ModelContextProtocol.Server;

namespace RimcpV3.Probe;

/// <summary>
/// MCP tool surface. Every call opens the SQLite catalog independently, so the
/// stdio server stays lightweight and does not keep all symbols in memory.
/// Queries read the same core as the CLI; no embedding model or GPU is involved.
/// </summary>
[McpServerToolType]
public static class McpTools
{
    private static string _dbPath = string.Empty;
    private static string? _workspacePath;
    private static string? _overlayPath;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static void Initialize(string dbPath, string? workspacePath = null, string? overlayPath = null)
    {
        _dbPath = Path.GetFullPath(dbPath);
        _workspacePath = string.IsNullOrWhiteSpace(workspacePath) ? null : Path.GetFullPath(workspacePath);
        _overlayPath = string.IsNullOrWhiteSpace(overlayPath) ? null : Path.GetFullPath(overlayPath);
    }

    private static CatalogStore OpenStore()
        => _overlayPath is null ? new CatalogStore(_dbPath) : new CatalogStore(_dbPath, _overlayPath);

    /// <summary>
    /// Re-read on every request so edits to the workspace JSON take effect
    /// immediately in a long-running stdio server. Unknown source ids fail
    /// loudly instead of silently producing a partial active load order.
    /// </summary>
    private static WorkspaceContext? LoadWorkspace(CatalogStore store)
    {
        if (_workspacePath is null) return null;
        return WorkspaceContext.Load(_workspacePath, store);
    }

    private static object? WorkspaceInfo(WorkspaceContext? ws)
        => ws is null ? null : new
        {
            name = ws.Name,
            activeMods = ws.ActiveMods,
            searchSources = ws.SearchSources,
            notes = ws.Config.Notes,
        };

    [McpServerTool(ReadOnly = true)]
    [Description("Search RimWorld C# symbols/members and XML Defs/Patches. Returns stable refs; call rim_read_source with a ref to read complete source. If the server was started with --workspace, only that workspace's activeMods are searched by default; an explicit source searches that source even if disabled.")]
    public static string RimSearch(
        [Description("Keywords or identifier, e.g. stackLimit, ThingDef, door opening speed")] string query,
        [Description("Optional filter: all, csharp, xml, type, field, property, method, def, patch")] string? kind = null,
        [Description("Maximum results (default 10, max 100)")] int limit = 10,
        [Description("Optional source/package id, e.g. Ludeon.RimWorld or Dubwise.DubsBadHygiene")] string? source = null)
    {
        try
        {
            using var store = OpenStore();
            var ws = LoadWorkspace(store);
            var allowed = string.IsNullOrWhiteSpace(source) ? ws?.SearchSources : null;
            var hits = store.Search(query, limit, kind, source, allowed);
            return Serialize(new
            {
                query,
                workspace = ws?.Name,
                workspaceActiveMods = ws?.ActiveMods,
                workspaceSearchSources = ws?.SearchSources,
                sourceFilterOverridesWorkspace = ws is not null && !string.IsNullOrWhiteSpace(source),
                count = hits.Count,
                results = hits,
            });
        }
        catch (Exception ex) { return Error(ex); }
    }

    [McpServerTool(ReadOnly = true)]
    [Description("Read complete source for a stable ref from rim_search/graph results. C# members return the full containing type's decompiled source; XML Def/Patch returns the complete XML block.")]
    public static string RimReadSource(
        [Description("Stable ref, e.g. cs:Assembly-CSharp!Verse.ThingDef#field:stackLimit or xml:...")] string reference)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            using var store = OpenStore();
            var p = SourceReader.Read(store, reference);
            sw.Stop();
            Console.Error.WriteLine($"[mcp] read {p.Ref} chars={p.ContentChars} elapsedMs={sw.Elapsed.TotalMilliseconds:F0} decompiled={p.Decompiled}");
            return Serialize(new
            {
                @ref = p.Ref,
                kind = p.Kind,
                name = p.Name,
                qname = p.QName,
                signature = p.Signature,
                sourceId = p.SourceId,
                file = p.File,
                lineStart = p.LineStart,
                metadata = p.Metadata,
                containingRef = p.ContainingRef,
                contentKind = p.ContentKind,
                decompiled = p.Decompiled,
                contentChars = p.ContentChars,
                truncated = p.Truncated,
                content = p.Content,
            });
        }
        catch (Exception ex) { return Error(ex); }
    }

    [McpServerTool(ReadOnly = true)]
    [Description("List indexed game/mod sources, their LoadFolders selection basis, selected folders, XML counts and warnings. Includes workspace name/activeMods when the server was started with --workspace.")]
    public static string RimSources(
        [Description("Optional package/source id filter")] string? package = null)
    {
        try
        {
            using var store = OpenStore();
            var ws = LoadWorkspace(store);
            var rows = store.ListSources();
            if (!string.IsNullOrWhiteSpace(package))
                rows = rows.Where(r => string.Equals(r.PackageId, package, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(r.SourceId, package, StringComparison.OrdinalIgnoreCase)).ToList();
            return Serialize(new { count = rows.Count, workspace = WorkspaceInfo(ws), sources = rows });
        }
        catch (Exception ex) { return Error(ex); }
    }

    [McpServerTool(ReadOnly = true)]
    [Description("Return catalog status: game version, counts by symbol kind, edges, files, database size and FTS state.")]
    public static string RimStatus()
    {
        try
        {
            using var store = OpenStore();
            var ws = LoadWorkspace(store);
            var kinds = new Dictionary<string, int>();
            foreach (string k in new[] { "CsClass", "CsStruct", "CsInterface", "CsEnum", "CsField", "CsProperty", "CsMethod", "CsEvent", "XmlDef", "XmlPatch" })
                kinds[k] = store.CountSymbols(k);
            return Serialize(new
            {
                dbPath = store.DbPath,
                layered = store.IsLayered,
                overlayPath = store.OverlayPath,
                overlaySources = store.ListOverlaySources(),
                dbBytes = store.DatabaseBytes(),
                ftsAvailable = store.FtsAvailable,
                schema = store.GetMeta("schema"),
                gameVersion = store.GetMeta("game_version"),
                builtAt = store.GetMeta("built_at"),
                finishedAt = store.GetMeta("finished_at"),
                sources = store.CountSources(),
                files = store.CountFiles(),
                symbols = store.CountSymbols(),
                edges = store.CountEdges(),
                kinds,
                workspace = WorkspaceInfo(ws),
            });
        }
        catch (Exception ex) { return Error(ex); }
    }

    [McpServerTool(ReadOnly = true)]
    [Description("Find direct static references made by a symbol (what it calls or uses). Not transitive.")]
    public static string RimUses(
        [Description("Stable symbol ref")] string reference,
        [Description("Maximum results (default 30, max 200)")] int limit = 30)
        => Graph(reference, "uses", limit);

    [McpServerTool(ReadOnly = true)]
    [Description("Find direct static references to a symbol (who calls or uses it). Not transitive; static evidence only.")]
    public static string RimUsedBy(
        [Description("Stable symbol ref")] string reference,
        [Description("Maximum results (default 30, max 200)")] int limit = 30)
        => Graph(reference, "used_by", limit);

    [McpServerTool(ReadOnly = true)]
    [Description("Find direct base classes (direction=up) or direct subclasses (direction=down) in indexed game code.")]
    public static string RimInheritors(
        [Description("Stable symbol ref")] string reference,
        [Description("down = direct subclasses (default); up = direct base classes")] string direction = "down",
        [Description("Maximum results (default 50, max 200)")] int limit = 50)
    {
        string mode = direction.Equals("up", StringComparison.OrdinalIgnoreCase) ? "inheritors_up" : "inheritors_down";
        return Graph(reference, mode, limit);
    }

    [McpServerTool(ReadOnly = true)]
    [Description("Compute a static effective Def view for the current active load order (the --workspace activeMods when configured, otherwise the catalog's ModsConfig order): supported XML patches + ParentName inheritance, with parent chain, relevant patches, top-level origins and explicit unsupported/static limitations.")]
    public static string RimEffectiveDef(
        [Description("Def type, e.g. ThingDef or DesignationCategoryDef")] string defType,
        [Description("defName or abstract template Name, e.g. PowerClaw or Building_KidOutfitStand")] string name)
    {
        try
        {
            using var store = OpenStore();
            var ws = LoadWorkspace(store);
            var result = EffectiveDefResolver.Resolve(store, defType, name, ws?.ActiveMods);
            if (ws is not null)
            {
                result.Workspace = ws.Name;
                result.WorkspaceActiveMods = ws.ActiveMods;
            }
            return Serialize(result);
        }
        catch (Exception ex) { return Error(ex); }
    }

    private static string Graph(string reference, string mode, int limit)
    {
        try
        {
            using var store = OpenStore();
            var sym = store.LookupSymbol(reference) ?? throw new KeyNotFoundException($"Symbol ref not found: {reference}");
            var (items, total) = store.QueryGraph(reference, mode, limit);
            return Serialize(new
            {
                reference,
                symbol = sym.Signature,
                mode,
                totalCount = total,
                count = items.Count,
                truncated = total > items.Count,
                results = items,
            });
        }
        catch (Exception ex) { return Error(ex); }
    }

    private static string Serialize(object value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string Error(Exception ex) => Serialize(new { error = ex.Message });
}
