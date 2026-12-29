using System.Net;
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
    public static ModsStatusReport Inspect(CatalogStore store, ModStatusOptions opt)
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
        if (File.Exists(modsConfig))
        {
            try
            {
                var inst = new SourceResolver().ReadModsConfig(modsConfig, gameDir);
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

        var allSources = store.ListSources();
        var modSources = allSources
            .Where(s => s.Kind.Equals("local_mod", StringComparison.OrdinalIgnoreCase)
                        || s.Kind.Equals("workshop_mod", StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var allDbFiles = modSources.ToDictionary(s => s.SourceId, s => store.GetFiles(s.SourceId), StringComparer.OrdinalIgnoreCase);
        bool codeIndexed = string.Equals(store.GetMeta("mod_code_indexed"), "true", StringComparison.OrdinalIgnoreCase)
            || allDbFiles.Values.Any(list => list.Any(f => f.Kind is "dll" or "source"));

        var mods = new List<ModStatusEntry>();
        foreach (var src in modSources)
        {
            mods.Add(InspectSource(src, allDbFiles[src.SourceId], codeIndexed, active, targetVersion));
        }

        return new ModsStatusReport(
            store.DbPath, store.OverlayPath, DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            gameDir, modsConfig, targetVersion, codeIndexed,
            mods.Count,
            mods.Count(m => m.EnabledInConfig),
            mods.Count(m => m.UpdateState == "updated"),
            mods.Count(m => m.UpdateState == "up_to_date"),
            mods.Count(m => m.FormatState != "ok"),
            mods);
    }

    private static ModStatusEntry InspectSource(SourceInfoRow src, List<ModFileRow> dbFiles, bool codeIndexed,
        HashSet<string> active, string targetVersion)
    {
        string root = src.RootPath;
        string? indexedVersion = src.Version;
        string? currentVersion = null;
        bool enabled = active.Contains(src.SourceId)
            || (!string.IsNullOrWhiteSpace(src.PackageId) && active.Contains(src.PackageId));
        var changes = new List<ModFileChange>();
        var errors = new List<string>();
        var warnings = new List<string>();
        var notes = new List<string>();

        var xmlDb = dbFiles.Where(f => f.Kind.Equals("xml", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f => f.RelPath, StringComparer.OrdinalIgnoreCase);
        var codeDb = dbFiles.Where(f => f.Kind is "dll" or "source")
            .ToDictionary(f => f.RelPath, StringComparer.OrdinalIgnoreCase);

        if (!Directory.Exists(root))
        {
            errors.Add($"mod root directory not found: {root}");
            return new ModStatusEntry(src.SourceId, src.PackageId, src.Name, src.Kind, root, enabled,
                indexedVersion, currentVersion, "missing", "invalid",
                xmlDb.Count, 0, codeDb.Count, 0, 0, 0, 0, 0, 0, 0, 0,
                changes, errors, warnings, notes);
        }

        // ----- current XML files under the indexed LoadFolders selection -----
        var currentXml = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
            if (!xmlDb.TryGetValue(kv.Key, out var old))
                changes.Add(new ModFileChange("xml", "added", kv.Key, null));
            else if (!old.ContentHash.Equals(hash, StringComparison.OrdinalIgnoreCase))
                changes.Add(new ModFileChange("xml", "changed", kv.Key, null));
        }
        foreach (string deleted in xmlDb.Keys.Where(k => !currentXml.ContainsKey(k)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            changes.Add(new ModFileChange("xml", "deleted", deleted, null));

        // ----- current Mod DLLs / raw source files -----
        ModCodeFiles codeFiles;
        try { codeFiles = ModCodeCollector.Collect(root, src.SelectedFolders); }
        catch (Exception ex) { codeFiles = new ModCodeFiles(Array.Empty<string>(), Array.Empty<string>()); errors.Add("Mod code scan failed: " + ex.Message); }
        var currentCode = new Dictionary<string, (string Kind, string Full)>(StringComparer.OrdinalIgnoreCase);
        foreach (string dll in codeFiles.DllPaths) currentCode[Rel(root, dll)] = ("dll", dll);
        foreach (string cs in codeFiles.SourceFiles) currentCode[Rel(root, cs)] = ("source", cs);

        if (codeIndexed)
        {
            foreach (var kv in currentCode.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                string hash = Sha256File(kv.Value.Full);
                if (!codeDb.TryGetValue(kv.Key, out var old))
                    changes.Add(new ModFileChange(kv.Value.Kind, "added", kv.Key, null));
                else if (!old.ContentHash.Equals(hash, StringComparison.OrdinalIgnoreCase))
                    changes.Add(new ModFileChange(kv.Value.Kind, "changed", kv.Key, null));
            }
            foreach (var deleted in codeDb.Values.Where(f => !currentCode.ContainsKey(f.RelPath)).OrderBy(f => f.RelPath, StringComparer.OrdinalIgnoreCase))
                changes.Add(new ModFileChange(deleted.Kind, "deleted", deleted.RelPath, null));
        }
        else
        {
            notes.Add("mod code not indexed; rebuild/pack with --include-mod-code to track DLL/source changes");
        }

        // ----- About.xml / package metadata & supported versions -----
        XElement? aboutRoot = null;
        string? aboutPath = SourceResolver.FindAbout(root);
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
            currentVersion = ver;
            if (string.IsNullOrWhiteSpace(pkg)) errors.Add("About.xml: packageId missing");
            else
            {
                if (!string.Equals(pkg, src.PackageId ?? src.SourceId, StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"About.xml packageId '{pkg}' differs from indexed '{src.PackageId ?? src.SourceId}'");
                if (pkg.Any(char.IsWhiteSpace)) errors.Add($"About.xml packageId contains whitespace: '{pkg}'");
            }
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

        // ----- LoadFolders.xml + selected folders -----
        string loadFolders = Path.Combine(root, "LoadFolders.xml");
        if (File.Exists(loadFolders))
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
                    if (ops == 0) warnings.Add($"{kv.Key}: <Patch> contains no Operation elements");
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

        return new ModStatusEntry(
            src.SourceId, src.PackageId, src.Name, src.Kind, root, enabled,
            indexedVersion, currentVersion ?? indexedVersion, updateState, formatState,
            xmlDb.Count, currentXml.Count, codeDb.Count, currentCode.Count,
            addedXml, changedXml, deletedXml, addedCode, changedCode, deletedCode, metadataChanges,
            changes, errors, warnings, notes);
    }

    private static string Rel(string root, string full)
        => Path.GetRelativePath(root, full).Replace('\\', '/');

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);

    public static string RenderHtml(ModsStatusReport r)
    {
        var sb = new StringBuilder(32768);
        sb.AppendLine("<!doctype html>");
        sb.AppendLine("<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.AppendLine("<title>RimCP v3 · Mod 状态看板</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("""
        :root { color-scheme: light; --ink:#0f172a; --muted:#64748b; --line:#e2e8f0; --bg:#f1f5f9; --card:#fff; --ok:#047857; --okbg:#d1fae5; --warn:#b45309; --warnbg:#fef3c7; --bad:#b91c1c; --badbg:#fee2e2; --accent:#2563eb; --accentbg:#dbeafe; }
        * { box-sizing: border-box; }
        body { margin:0; padding:28px; background:var(--bg); color:var(--ink); font: 14px/1.5 -apple-system, "Segoe UI", "Microsoft YaHei", sans-serif; }
        h1 { margin:0 0 4px; font-size:24px; } .sub { color:var(--muted); font-size:12px; margin-bottom:18px; }
        .cards { display:grid; grid-template-columns:repeat(auto-fit,minmax(150px,1fr)); gap:12px; margin-bottom:18px; }
        .card { background:var(--card); border:1px solid var(--line); border-radius:10px; padding:12px 14px; }
        .card .label { color:var(--muted); font-size:12px; } .card .num { font-size:22px; font-weight:700; margin-top:2px; }
        .toolbar { display:flex; flex-wrap:wrap; gap:8px; align-items:center; margin-bottom:12px; }
        .toolbar input { flex:1; min-width:220px; padding:8px 12px; border:1px solid var(--line); border-radius:8px; font:inherit; }
        .btn { background:var(--card); border:1px solid var(--line); border-radius:8px; padding:7px 12px; cursor:pointer; font:inherit; }
        .btn.active { background:var(--accent); color:white; border-color:var(--accent); }
        .count { color:var(--muted); margin-left:auto; font-size:12px; }
        table { width:100%; border-collapse:collapse; background:var(--card); border:1px solid var(--line); border-radius:10px; overflow:hidden; }
        th, td { text-align:left; padding:10px 12px; border-bottom:1px solid var(--line); vertical-align:top; }
        th { font-size:12px; text-transform:uppercase; letter-spacing:.02em; color:var(--muted); background:#f8fafc; }
        tr:last-child td { border-bottom:0; }
        .name { font-weight:650; } .small { color:var(--muted); font-size:12px; word-break:break-all; }
        .badge { display:inline-block; padding:2px 8px; border-radius:999px; font-size:12px; font-weight:650; white-space:nowrap; }
        .b-ok { color:var(--ok); background:var(--okbg); } .b-warn { color:var(--warn); background:var(--warnbg); } .b-bad { color:var(--bad); background:var(--badbg); }
        .b-info { color:var(--accent); background:var(--accentbg); } .b-muted { color:var(--muted); background:#f1f5f9; }
        details { margin-top:6px; } summary { cursor:pointer; color:var(--accent); font-size:12px; }
        .detail { border-left:3px solid var(--line); padding:4px 0 4px 10px; margin-top:6px; }
        .detail ul { margin:3px 0 7px; padding-left:18px; } .detail li { font-size:12px; word-break:break-all; }
        .err { color:var(--bad); } .warn { color:var(--warn); } .muted { color:var(--muted); }
        """); sb.AppendLine("</style></head><body>");
        sb.AppendLine("<h1>RimCP v3 · Mod 状态看板</h1>");
        sb.Append("<div class=\"sub\">生成时间 ")
            .Append(H(r.GeneratedAt)).Append(" · 目标版本 ").Append(H(r.TargetVersion))
            .Append(" · 数据库 ").Append(H(r.DbPath)).Append(r.OverlayPath is null ? "" : " + overlay " + H(r.OverlayPath))
            .Append(" · Mod 代码").Append(r.CodeIndexed ? "已索引" : "未索引（仅检查格式）").AppendLine("</div>");
        sb.AppendLine("<div class=\"cards\">");
        void Card(string label, int num) => sb.Append("<div class=\"card\"><div class=\"label\">").Append(H(label)).Append("</div><div class=\"num\">").Append(num).AppendLine("</div></div>");
        Card("已收录 Mod", r.ModCount);
        Card("当前启用", r.EnabledCount);
        Card("有更新/变化", r.UpdatedCount);
        Card("已是最新", r.UpToDateCount);
        Card("格式有警告/错误", r.FormatIssueCount);
        sb.AppendLine("</div>");
        sb.AppendLine("<div class=\"toolbar\"><input id=\"q\" placeholder=\"搜索名称、packageId、路径…\"><button class=\"btn active\" data-filter=\"all\">全部</button><button class=\"btn\" data-filter=\"updated\">有更新</button><button class=\"btn\" data-filter=\"format\">格式问题</button><button class=\"btn\" data-filter=\"enabled\">已启用</button><button class=\"btn\" data-filter=\"disabled\">已停用</button><span class=\"count\" id=\"count\"></span></div>");
        sb.AppendLine("<table><thead><tr><th>Mod</th><th>版本</th><th>启用</th><th>更新状态</th><th>格式检查</th></tr></thead><tbody>");
        foreach (var m in r.Mods)
        {
            string search = $"{m.Name} {m.SourceId} {m.PackageId} {m.RootPath} {m.UpdateState} {m.FormatState}".ToLowerInvariant();
            string updateBadge = m.UpdateState switch
            {
                "updated" => "<span class=\"badge b-info\">有更新/变化</span>",
                "missing" => "<span class=\"badge b-bad\">路径缺失</span>",
                _ => "<span class=\"badge b-ok\">已是最新</span>",
            };
            string formatBadge = m.FormatState switch
            {
                "invalid" => "<span class=\"badge b-bad\">格式错误</span>",
                "warning" => "<span class=\"badge b-warn\">格式警告</span>",
                _ => "<span class=\"badge b-ok\">正常</span>",
            };
            string enabledBadge = m.EnabledInConfig ? "<span class=\"badge b-ok\">启用</span>" : "<span class=\"badge b-muted\">未启用</span>";
            string ver = H(m.IndexedVersion ?? "?");
            if (!string.Equals(m.IndexedVersion, m.CurrentVersion, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(m.CurrentVersion))
                ver += " → " + H(m.CurrentVersion);
            string summary = m.UpdateState == "updated"
                ? $"XML +{m.AddedXml} ~{m.ChangedXml} -{m.DeletedXml}；代码 +{m.AddedCode} ~{m.ChangedCode} -{m.DeletedCode}；元数据 {m.MetadataChanges}"
                : (m.UpdateState == "missing" ? "Mod 根目录不存在" : "索引文件与当前磁盘一致");
            string formatSummary = m.FormatState == "ok" ? "无问题"
                : $"{m.FormatErrors.Count} 错误 / {m.FormatWarnings.Count} 警告";
            sb.Append("<tr data-search=\"").Append(H(search)).Append("\" data-update=\"").Append(m.UpdateState == "updated" ? "1" : "0")
                .Append("\" data-format=\"").Append(m.FormatState == "ok" ? "0" : "1")
                .Append("\" data-enabled=\"").Append(m.EnabledInConfig ? "1" : "0").Append("\">");
            sb.Append("<td><div class=\"name\">").Append(H(m.Name)).Append("</div><div class=\"small\">").Append(H(m.PackageId ?? m.SourceId)).Append(" · ").Append(H(m.Kind)).Append("</div></td>");
            sb.Append("<td>").Append(ver).Append("</td>");
            sb.Append("<td>").Append(enabledBadge).Append("</td>");
            sb.Append("<td>").Append(updateBadge).Append("<div class=\"small\">").Append(H(summary)).Append("</div></td>");
            sb.Append("<td>").Append(formatBadge).Append("<div class=\"small\">").Append(H(formatSummary)).Append("</div>");
            sb.Append("<details><summary>详情</summary><div class=\"detail\">");
            sb.Append("<div class=\"small\">路径：").Append(H(m.RootPath)).Append(" · 索引 XML ").Append(m.XmlFilesIndexed)
                .Append(" / 当前 ").Append(m.XmlFilesCurrent).Append(" · 代码文件 索引 ").Append(m.CodeFilesIndexed)
                .Append(" / 当前 ").Append(m.CodeFilesCurrent).Append("</div>");
            if (m.Changes.Count > 0)
            {
                sb.Append("<div><b>文件/元数据变化</b><ul>");
                foreach (var c in m.Changes.Take(200))
                    sb.Append("<li>[").Append(H(c.Category)).Append(" ").Append(H(c.Change)).Append("] ").Append(H(c.Path))
                        .Append(c.Detail is null ? "" : " <span class=\"muted\">(" + H(c.Detail) + ")</span>").Append("</li>");
                if (m.Changes.Count > 200) sb.Append("<li class=\"muted\">… 其余 ").Append(m.Changes.Count - 200).Append(" 条省略</li>");
                sb.Append("</ul></div>");
            }
            if (m.FormatErrors.Count > 0)
            {
                sb.Append("<div class=\"err\"><b>格式错误</b><ul>");
                foreach (string e in m.FormatErrors.Take(100)) sb.Append("<li>").Append(H(e)).Append("</li>");
                sb.Append("</ul></div>");
            }
            if (m.FormatWarnings.Count > 0)
            {
                sb.Append("<div class=\"warn\"><b>格式警告</b><ul>");
                foreach (string w in m.FormatWarnings.Take(100)) sb.Append("<li>").Append(H(w)).Append("</li>");
                sb.Append("</ul></div>");
            }
            if (m.Notes.Count > 0)
            {
                sb.Append("<div class=\"muted\"><b>备注</b><ul>");
                foreach (string n in m.Notes) sb.Append("<li>").Append(H(n)).Append("</li>");
                sb.Append("</ul></div>");
            }
            sb.Append("</div></details></td></tr>");
        }
        sb.AppendLine("</tbody></table>");
        sb.AppendLine("""
        <script>
        (function(){
          const rows = Array.from(document.querySelectorAll('tbody tr'));
          const q = document.getElementById('q');
          const buttons = Array.from(document.querySelectorAll('.btn'));
          const count = document.getElementById('count');
          let filter = 'all';
          function apply(){
            const needle = q.value.trim().toLowerCase();
            let shown = 0;
            for (const row of rows) {
              const text = row.getAttribute('data-search') || '';
              const okQ = !needle || text.includes(needle);
              let okF = true;
              if (filter === 'updated') okF = row.getAttribute('data-update') === '1';
              else if (filter === 'format') okF = row.getAttribute('data-format') === '1';
              else if (filter === 'enabled') okF = row.getAttribute('data-enabled') === '1';
              else if (filter === 'disabled') okF = row.getAttribute('data-enabled') === '0';
              const visible = okQ && okF;
              row.style.display = visible ? '' : 'none';
              if (visible) shown++;
            }
            count.textContent = shown + ' / ' + rows.length + ' 个 Mod';
          }
          q.addEventListener('input', apply);
          for (const b of buttons) b.addEventListener('click', function(){
            filter = b.getAttribute('data-filter');
            for (const x of buttons) x.classList.toggle('active', x === b);
            apply();
          });
          apply();
        })();
        </script>
        """);
        sb.AppendLine("</body></html>");
        return sb.ToString();
    }
}
