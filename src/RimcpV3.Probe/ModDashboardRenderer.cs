using System.Net;
using System.Text;

namespace RimcpV3.Probe;

/// <summary>
/// Human-facing live dashboard rendering. It is served only by
/// ModDashboardServer on localhost; images are streamed directly from each
/// source's About folder (Preview.* / ModIcon.* / Icon.*), with no copying.
/// </summary>
public static class ModDashboardRenderer
{
    private static string H(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);

    private static string DisplayName(ModStatusEntry m)
    {
        if (!m.Kind.Equals("official", StringComparison.OrdinalIgnoreCase)) return m.Name;
        return m.SourceId.ToLowerInvariant() switch
        {
            "ludeon.rimworld" => "RimWorld 原版（Core）",
            "ludeon.rimworld.royalty" => "Royalty DLC",
            "ludeon.rimworld.ideology" => "Ideology DLC",
            "ludeon.rimworld.biotech" => "Biotech DLC",
            "ludeon.rimworld.anomaly" => "Anomaly DLC",
            "ludeon.rimworld.odyssey" => "Odyssey DLC",
            _ => m.Name,
        };
    }

    public static string RenderHtml(ModsStatusReport report, ModHistoryFile? history,
        int refreshSeconds, string? historyPath, string? actionMessage, bool actionRunning, bool? actionOk,
        string gameDir, string localMods, string? workshop, string modsConfig, string settingsPath,
        DllVersionReport dllReport)
    {
        var sb = new StringBuilder(65536);
        sb.AppendLine("<!doctype html>");
        sb.AppendLine("<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.AppendLine("<title>RimCP v3 · Mod 状态看板</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("""
        :root { color-scheme: light; --ink:#0f172a; --muted:#64748b; --line:#e2e8f0; --bg:#f1f5f9; --card:#fff; --ok:#047857; --okbg:#d1fae5; --warn:#b45309; --warnbg:#fef3c7; --bad:#b91c1c; --badbg:#fee2e2; --accent:#2563eb; --accentbg:#dbeafe; }
        * { box-sizing: border-box; }
        body { margin:0; padding:28px; background:var(--bg); color:var(--ink); font: 14px/1.5 -apple-system, "Segoe UI", "Microsoft YaHei", sans-serif; }
        .head { display:flex; align-items:center; gap:12px; flex-wrap:wrap; }
        h1 { margin:0 0 4px; font-size:24px; } .sub { color:var(--muted); font-size:12px; margin-bottom:18px; word-break:break-all; }
        .live { display:inline-block; padding:2px 8px; border-radius:999px; font-size:12px; font-weight:650; white-space:nowrap; }
        .live.ok { color:var(--ok); background:var(--okbg); } .live.bad { color:var(--bad); background:var(--badbg); } .live.wait { color:var(--muted); background:#e2e8f0; }
        .cards { display:grid; grid-template-columns:repeat(auto-fit,minmax(150px,1fr)); gap:12px; margin-bottom:18px; }
        .card { background:var(--card); border:1px solid var(--line); border-radius:10px; padding:12px 14px; }
        .card .label { color:var(--muted); font-size:12px; } .card .num { font-size:22px; font-weight:700; margin-top:2px; }
        .toolbar { display:flex; flex-wrap:wrap; gap:8px; align-items:center; margin-bottom:12px; }
        .toolbar input { flex:1; min-width:220px; padding:8px 12px; border:1px solid var(--line); border-radius:8px; font:inherit; }
        .btn { background:var(--card); border:1px solid var(--line); border-radius:8px; padding:7px 12px; cursor:pointer; font:inherit; }
        .btn:disabled { opacity:.55; cursor:wait; }
        .btn.mini { padding:4px 8px; font-size:12px; white-space:nowrap; }
        .btn.danger { color:var(--bad); border-color:#fecaca; }
        .btn.danger:hover { background:var(--badbg); }
        .btn.active { background:var(--accent); color:white; border-color:var(--accent); }
        .count { color:var(--muted); margin-left:auto; font-size:12px; }
        .tablewrap { overflow-x:auto; border-radius:10px; border:1px solid var(--line); background:var(--card); }
        table { width:100%; border-collapse:collapse; background:var(--card); min-width:1020px; }
        th, td { text-align:left; padding:10px 12px; border-bottom:1px solid var(--line); vertical-align:top; }
        th { font-size:12px; text-transform:uppercase; letter-spacing:.02em; color:var(--muted); background:#f8fafc; }
        tr:last-child td { border-bottom:0; }
        .name { font-weight:650; } .small { color:var(--muted); font-size:12px; word-break:break-all; }
        .modcell { display:flex; gap:12px; align-items:flex-start; min-width:280px; }
        .thumb-link { flex:0 0 auto; display:block; line-height:0; }
        .thumb { width:128px; height:84px; object-fit:contain; border:1px solid var(--line); border-radius:8px; background:#f8fafc; display:block; }
        .noimg { display:flex; align-items:center; justify-content:center; color:var(--muted); font-size:11px; text-align:center; padding:4px; line-height:1.3; }
        .badge { display:inline-block; padding:2px 8px; border-radius:999px; font-size:12px; font-weight:650; white-space:nowrap; }
        .b-ok { color:var(--ok); background:var(--okbg); } .b-warn { color:var(--warn); background:var(--warnbg); } .b-bad { color:var(--bad); background:var(--badbg); }
        .b-info { color:var(--accent); background:var(--accentbg); } .b-muted { color:var(--muted); background:#f1f5f9; }
        details { margin-top:6px; } summary { cursor:pointer; color:var(--accent); font-size:12px; }
        .detail { border-left:3px solid var(--line); padding:4px 0 4px 10px; margin-top:6px; }
        .detail ul { margin:3px 0 7px; padding-left:18px; } .detail li { font-size:12px; word-break:break-all; }
        .history { margin-top:10px; padding-top:8px; border-top:1px dashed var(--line); }
        .history h4 { margin:0 0 4px; font-size:12px; }
        .histlist { list-style:none; padding-left:0 !important; margin:0; }
        .histlist li { padding:4px 0; border-bottom:1px dotted var(--line); }
        .histlist li:last-child { border-bottom:0; }
        .mono { font-family:Consolas, "Courier New", monospace; font-size:11px; color:var(--muted); }
        .err { color:var(--bad); } .warn { color:var(--warn); } .muted { color:var(--muted); }
        .actionbar { padding:8px 12px; border-radius:8px; margin-bottom:12px; font-size:13px; border:1px solid var(--line); background:var(--card); }
        .actionbar.running { color:var(--warn); background:var(--warnbg); border-color:#fde68a; }
        .actionbar.ok { color:var(--ok); background:var(--okbg); border-color:#a7f3d0; }
        .actionbar.bad { color:var(--bad); background:var(--badbg); border-color:#fecaca; }
        .actions { white-space:nowrap; }
        .actions .btn { margin:0 0 6px 0; display:block; width:100%; }
        .settings { background:var(--card); border:1px solid var(--line); border-radius:10px; padding:10px 12px; margin-bottom:14px; }
        .settings summary { font-size:13px; font-weight:650; color:var(--ink); }
        .settings-grid { display:grid; grid-template-columns:repeat(auto-fit,minmax(260px,1fr)); gap:10px; margin-top:10px; }
        .settings-grid label { display:block; color:var(--muted); font-size:12px; }
        .settings-grid input { width:100%; margin-top:3px; padding:7px 9px; border:1px solid var(--line); border-radius:7px; font:inherit; color:var(--ink); background:#fff; }
        .settings-actions { display:flex; align-items:center; gap:10px; margin-top:10px; flex-wrap:wrap; }
        .settings-msg { font-size:12px; color:var(--muted); }
        .settings-msg.ok { color:var(--ok); } .settings-msg.bad { color:var(--bad); }
        .dll-alert { display:block; padding:10px 14px; margin-bottom:14px; border-radius:9px; background:#fff7ed; border:1px solid #fdba74; color:#9a3412; font-weight:650; text-decoration:none; }
        .dll-alert:hover { background:#ffedd5; }
        a.btn { text-decoration:none; color:var(--ink); display:inline-flex; align-items:center; }
        """);
        sb.AppendLine("</style></head><body>");
        if (dllReport.AttentionCount > 0)
        {
            sb.Append("<a class=\"dll-alert\" href=\"/dlls\">检测到引擎 / DLL 更新：")
                .Append(dllReport.ChangedCount).Append(" 个版本或指纹变化")
                .Append(dllReport.NewCount > 0 ? "、" + dllReport.NewCount + " 个新增" : "")
                .Append(dllReport.MissingCount > 0 ? "、" + dllReport.MissingCount + " 个缺失" : "")
                .Append("。点击查看 DLL 版本与指纹页 →</a>").AppendLine();
        }
        sb.AppendLine("<div class=\"head\"><h1>RimCP v3 · Mod 状态看板</h1><span id=\"live\" class=\"live wait\">连接中…</span><button id=\"record\" class=\"btn\" title=\"手动把当前状态追加到本地版本记录\">记录当前版本</button><button id=\"rebuild-all\" class=\"btn\" title=\"按当前选择的目录全量重建全部来源（pack）\">全量重建</button><a class=\"btn\" href=\"/dlls\" title=\"查看 Waylith / Assembly-CSharp 等 DLL 的版本与 SHA-256 指纹\">DLL 版本</a></div>");
        sb.Append("<div class=\"sub\">实时查看本机状态 · 每 ").Append(refreshSeconds).Append(" 秒刷新 · 最近扫描 <span id=\"stamp\">")
            .Append(H(report.GeneratedAt)).Append("</span> · 目标版本 ").Append(H(report.TargetVersion))
            .Append(" · 数据库 ").Append(H(DisplayPath(report.DbPath))).Append(report.OverlayPath is null ? "" : " + overlay " + H(DisplayPath(report.OverlayPath)))
            .Append(historyPath is null ? "" : " · 历史 " + H(DisplayPath(historyPath)))
            .Append("<br>页面只读文件；更新 Mod 文件需手动操作。点击“重建此 Mod/来源”只会完整重建该项（XML+DLL+源码），不会更新其他项；“全量重建”会重建全部并预热，可能需要几分钟。</div>").AppendLine();
        sb.AppendLine("<details class=\"settings\"><summary>目录设置（游戏 / 本地 Mod / 创意工坊 / ModsConfig）</summary>");
        sb.AppendLine("<div class=\"settings-grid\">");
        sb.Append("<label>游戏目录<input id=\"set-game\" value=\"").Append(H(gameDir)).AppendLine("\"></label>");
        sb.Append("<label>本地 Mod 目录<input id=\"set-mods\" value=\"").Append(H(localMods)).AppendLine("\"></label>");
        sb.Append("<label>创意工坊目录（可留空）<input id=\"set-workshop\" value=\"").Append(H(workshop ?? "")).AppendLine("\"></label>");
        sb.Append("<label>ModsConfig.xml<input id=\"set-modsconfig\" value=\"").Append(H(modsConfig)).AppendLine("\"></label>");
        sb.AppendLine("</div>");
        sb.AppendLine("<div class=\"settings-actions\"><button id=\"save-settings\" class=\"btn\">保存并重新扫描</button><span id=\"settings-msg\" class=\"settings-msg\"></span></div>");
        sb.Append("<div class=\"small muted\" style=\"margin-top:6px\">保存后会写入 ").Append(H(DisplayPath(settingsPath))).AppendLine(" 并立即重新扫描当前目录；不会修改 Mod 文件。</div>");
        sb.AppendLine("</details>");
        sb.AppendLine("<div id=\"app\">");
        sb.Append(RenderFragment(report, history, actionMessage, actionRunning, actionOk));
        sb.AppendLine("</div>");
        string script = """
            <script>
            (function(){
              const app = document.getElementById('app');
              const stamp = document.getElementById('stamp');
              const live = document.getElementById('live');
              const record = document.getElementById('record');
              const rebuildAll = document.getElementById('rebuild-all');
              const saveSettings = document.getElementById('save-settings');
              const settingsMsg = document.getElementById('settings-msg');
              const refreshMs = __REFRESH_MS__;
              let filter = 'all';
              let query = '';
              let last = '';
              function visibleCount() {
                const rows = app.querySelectorAll('tbody tr');
                let shown = 0;
                for (const row of rows) {
                  const okQ = !query || (row.getAttribute('data-search') || '').includes(query);
                  let okF = true;
                  if (filter === 'updated') okF = row.getAttribute('data-update') === '1';
                  else if (filter === 'format') okF = row.getAttribute('data-format') === '1';
                  else if (filter === 'enabled') okF = row.getAttribute('data-enabled') === '1';
                  else if (filter === 'disabled') okF = row.getAttribute('data-enabled') === '0';
                  const visible = okQ && okF;
                  row.style.display = visible ? '' : 'none';
                  if (visible) shown++;
                }
                const count = app.querySelector('#count');
                if (count) count.textContent = shown + ' / ' + rows.length + ' 项';
              }
              function enhance() {
                const q = app.querySelector('#q');
                if (q) {
                  q.value = query;
                  q.addEventListener('input', function(){ query = q.value.trim().toLowerCase(); visibleCount(); });
                }
                for (const b of app.querySelectorAll('.toolbar .btn')) {
                  b.classList.toggle('active', b.getAttribute('data-filter') === filter);
                  b.addEventListener('click', function(){
                    filter = b.getAttribute('data-filter');
                    for (const x of app.querySelectorAll('.toolbar .btn')) x.classList.toggle('active', x === b);
                    visibleCount();
                  });
                }
                for (const b of app.querySelectorAll('.rebuild')) {
                  b.addEventListener('click', async function(){
                    b.disabled = true;
                    live.textContent = '正在开始重建…';
                    live.className = 'live wait';
                    try {
                      const res = await fetch('/rebuild-source?sourceId=' + encodeURIComponent(b.getAttribute('data-source')), { method: 'POST' });
                      const text = await res.text();
                      if (!res.ok) {
                        live.textContent = text === 'action:busy' ? '已有重建任务在运行' : ('启动失败：' + text);
                        live.className = 'live bad';
                        b.disabled = false;
                      }
                    } catch (e) {
                      live.textContent = '启动失败';
                      live.className = 'live bad';
                      b.disabled = false;
                    }
                  });
                }
                for (const b of app.querySelectorAll('.delete-source')) {
                  b.addEventListener('click', async function(){
                    const name = b.getAttribute('data-name') || b.getAttribute('data-source');
                    if (!confirm('从知识库中删除索引：' + name + '？\n这只删除看板/数据库里的索引，不会删除游戏或 Mod 文件。')) return;
                    b.disabled = true;
                    live.textContent = '正在开始删除索引…';
                    live.className = 'live wait';
                    try {
                      const res = await fetch('/delete-source?sourceId=' + encodeURIComponent(b.getAttribute('data-source')), { method: 'POST' });
                      const text = await res.text();
                      if (!res.ok) {
                        live.textContent = text === 'action:busy' ? '已有任务在运行' : ('启动失败：' + text);
                        live.className = 'live bad';
                        b.disabled = false;
                      }
                    } catch (e) {
                      live.textContent = '启动失败';
                      live.className = 'live bad';
                      b.disabled = false;
                    }
                  });
                }
                const busy = !!app.querySelector('.actionbar.running');
                if (record) record.disabled = busy;
                if (rebuildAll) rebuildAll.disabled = busy;
                visibleCount();
              }
              async function refresh() {
                try {
                  const res = await fetch('/fragment', { cache: 'no-store' });
                  if (!res.ok) throw new Error('HTTP ' + res.status);
                  const html = await res.text();
                  if (html !== last) {
                    last = html;
                    app.innerHTML = html;
                    enhance();
                  }
                  const s = res.headers.get('X-Generated-At');
                  if (s) stamp.textContent = s;
                  live.textContent = '实时连接';
                  live.className = 'live ok';
                } catch (e) {
                  live.textContent = '连接断开（服务已停止？）';
                  live.className = 'live bad';
                }
              }
              if (record) {
                record.addEventListener('click', async function(){
                  record.disabled = true;
                  try {
                    const res = await fetch('/record', { method: 'POST' });
                    if (!res.ok) throw new Error('HTTP ' + res.status);
                    const r = await res.text();
                    live.textContent = r === 'recorded:changed' ? '已记录当前版本' : '状态未变化，未追加记录';
                    live.className = 'live ok';
                    await refresh();
                  } catch (e) {
                    live.textContent = '记录失败';
                    live.className = 'live bad';
                  } finally {
                    record.disabled = !!app.querySelector('.actionbar.running');
                  }
                });
              }
              if (rebuildAll) {
                rebuildAll.addEventListener('click', async function(){
                  rebuildAll.disabled = true;
                  live.textContent = '正在开始全量重建…';
                  live.className = 'live wait';
                  try {
                    const res = await fetch('/rebuild-all', { method: 'POST' });
                    const text = await res.text();
                    if (!res.ok) {
                      live.textContent = text === 'action:busy' ? '已有重建任务在运行' : ('启动失败：' + text);
                      live.className = 'live bad';
                      rebuildAll.disabled = false;
                    }
                  } catch (e) {
                    live.textContent = '启动失败';
                    live.className = 'live bad';
                    rebuildAll.disabled = false;
                  }
                });
              }
              if (saveSettings) {
                saveSettings.addEventListener('click', async function(){
                  saveSettings.disabled = true;
                  settingsMsg.textContent = '正在保存并扫描…';
                  settingsMsg.className = 'settings-msg';
                  const params = new URLSearchParams({
                    game: document.getElementById('set-game').value,
                    mods: document.getElementById('set-mods').value,
                    workshop: document.getElementById('set-workshop').value,
                    modsConfig: document.getElementById('set-modsconfig').value
                  });
                  try {
                    const res = await fetch('/settings?' + params.toString(), { method: 'POST' });
                    const text = await res.text();
                    if (!res.ok) {
                      settingsMsg.textContent = text.replace(/^settings:/, '');
                      settingsMsg.className = 'settings-msg bad';
                    } else {
                      settingsMsg.textContent = '已保存并重新扫描';
                      settingsMsg.className = 'settings-msg ok';
                      await refresh();
                    }
                  } catch (e) {
                    settingsMsg.textContent = '保存失败';
                    settingsMsg.className = 'settings-msg bad';
                  } finally {
                    saveSettings.disabled = false;
                  }
                });
              }
              enhance();
              refresh();
              setInterval(refresh, refreshMs);
            })();
            </script>
            """;
        sb.AppendLine(script.Replace("__REFRESH_MS__", (Math.Max(1, refreshSeconds) * 1000).ToString()));
        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    public static string RenderFragment(ModsStatusReport r, ModHistoryFile? history,
        string? actionMessage = null, bool actionRunning = false, bool? actionOk = null)
    {
        var sb = new StringBuilder(32768);
        sb.AppendLine("<div class=\"cards\">");
        void Card(string label, int num) => sb.Append("<div class=\"card\"><div class=\"label\">").Append(H(label)).Append("</div><div class=\"num\">").Append(num).AppendLine("</div></div>");
        Card("已收录（含原版 / DLC）", r.ModCount);
        Card("当前启用", r.EnabledCount);
        Card("有更新/变化", r.UpdatedCount);
        Card("已是最新", r.UpToDateCount);
        Card("格式有警告/错误", r.FormatIssueCount);
        sb.AppendLine("</div>");
        if (!string.IsNullOrWhiteSpace(actionMessage))
        {
            string cls = actionRunning ? "running" : (actionOk == true ? "ok" : "bad");
            sb.Append("<div class=\"actionbar ").Append(cls).Append("\">").Append(H(actionMessage)).AppendLine("</div>");
        }
        sb.AppendLine("<div class=\"toolbar\"><input id=\"q\" placeholder=\"搜索名称、packageId、路径…\"><button class=\"btn active\" data-filter=\"all\">全部</button><button class=\"btn\" data-filter=\"updated\">有更新</button><button class=\"btn\" data-filter=\"format\">格式问题</button><button class=\"btn\" data-filter=\"enabled\">已启用</button><button class=\"btn\" data-filter=\"disabled\">已停用</button><span class=\"count\" id=\"count\"></span></div>");
        sb.AppendLine("<div class=\"tablewrap\"><table><thead><tr><th>来源 / Mod</th><th>版本</th><th>启用</th><th>更新状态</th><th>格式检查</th><th>操作</th></tr></thead><tbody>");
        foreach (var m in r.Mods)
        {
            string displayName = DisplayName(m);
            string search = $"{displayName} {m.Name} {m.SourceId} {m.PackageId} {m.RootPath} {m.UpdateState} {m.FormatState} {m.IndexedVersion} {m.CurrentVersion}".ToLowerInvariant();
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
            string ver;
            if (!string.IsNullOrWhiteSpace(m.IndexedVersion))
            {
                ver = H(m.IndexedVersion);
                if (!string.Equals(m.IndexedVersion, m.CurrentVersion, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(m.CurrentVersion))
                    ver += " → " + H(m.CurrentVersion);
            }
            else if (!string.IsNullOrWhiteSpace(m.CurrentVersion))
            {
                ver = H(m.CurrentVersion);
            }
            else
            {
                ver = "<span title=\"未获取到 modVersion，按本地记录日期显示\">" +
                      H(LatestRecordDate(history, m.SourceId, r.GeneratedAt)) + "</span>";
            }
            string summary = m.UpdateState == "updated"
                ? $"XML +{m.AddedXml} ~{m.ChangedXml} -{m.DeletedXml}；代码 +{m.AddedCode} ~{m.ChangedCode} -{m.DeletedCode}；元数据 {m.MetadataChanges}"
                : (m.UpdateState == "missing" ? "来源目录不存在" : "索引文件与当前磁盘一致");
            string formatSummary = m.FormatState == "ok" ? "无问题"
                : $"{m.FormatErrors.Count} 错误 / {m.FormatWarnings.Count} 警告";
            string? imageSrc = null;
            if (m.ImagePath is not null)
                imageSrc = "/image/" + Uri.EscapeDataString(m.SourceId) + "?v=" +
                           (m.Fingerprint.Length >= 12 ? m.Fingerprint[..12] : m.Fingerprint);
            string searchEncoded = H(search.Replace("\"", " "));
            string kindLabel = m.Kind.Equals("official", StringComparison.OrdinalIgnoreCase) ? "原版 / DLC" : m.Kind;
            sb.Append("<tr data-search=\"").Append(searchEncoded).Append("\" data-update=\"").Append(m.UpdateState == "updated" ? "1" : "0")
                .Append("\" data-format=\"").Append(m.FormatState == "ok" ? "0" : "1")
                .Append("\" data-enabled=\"").Append(m.EnabledInConfig ? "1" : "0").Append("\">");
            sb.Append("<td><div class=\"modcell\">");
            if (imageSrc is not null)
                sb.Append("<a class=\"thumb-link\" href=\"").Append(H(imageSrc)).Append("\" target=\"_blank\" rel=\"noopener\" title=\"查看 About 原图\"><img class=\"thumb\" src=\"")
                    .Append(H(imageSrc)).Append("\" alt=\"").Append(H(displayName)).Append("\" loading=\"lazy\"></a>");
            else
                sb.Append("<div class=\"thumb noimg\">无 About 图片</div>");
            sb.Append("<div><div class=\"name\">").Append(H(displayName)).Append("</div><div class=\"small\">")
                .Append(H(m.PackageId ?? m.SourceId)).Append(" · ").Append(H(kindLabel)).Append("</div>");
            if (m.ImagePath is not null)
                sb.Append("<div class=\"small\">图片：").Append(H(Path.GetFileName(m.ImagePath))).Append("</div>");
            sb.Append("</div></div></td>");
            sb.Append("<td>").Append(ver);
            if (!string.IsNullOrEmpty(m.Fingerprint))
                sb.Append("<div class=\"small\" title=\"About/XML/代码内容指纹\">内容 ").Append(H(ShortHash(m.Fingerprint))).Append("</div>");
            sb.Append("</td>");
            sb.Append("<td>").Append(enabledBadge).Append("</td>");
            sb.Append("<td>").Append(updateBadge).Append("<div class=\"small\">").Append(H(summary)).Append("</div></td>");
            sb.Append("<td>").Append(formatBadge).Append("<div class=\"small\">").Append(H(formatSummary)).Append("</div>");
            sb.Append("<details><summary>详情</summary><div class=\"detail\">");
            sb.Append("<div class=\"small\">路径：").Append(H(m.RootPath)).Append(" · 索引 XML ").Append(m.XmlFilesIndexed)
                .Append(" / 当前 ").Append(m.XmlFilesCurrent).Append(" · 代码文件 索引 ").Append(m.CodeFilesIndexed)
                .Append(" / 当前 ").Append(m.CodeFilesCurrent).Append(" · 指纹 ").Append(H(ShortHash(m.Fingerprint))).Append("</div>");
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
            AppendHistory(sb, history, m);
            sb.Append("</div></details></td><td class=\"actions\"><button class=\"btn mini rebuild\" data-source=\"")
                .Append(H(m.SourceId)).Append("\"").Append(actionRunning ? " disabled" : "")
                .Append(">").Append(m.Kind.Equals("official", StringComparison.OrdinalIgnoreCase) ? "重建此来源" : "重建此 Mod")
                .Append("</button>");
            if (!m.Kind.Equals("official", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("<button class=\"btn mini danger delete-source\" data-source=\"")
                    .Append(H(m.SourceId)).Append("\" data-name=\"").Append(H(displayName)).Append("\"")
                    .Append(actionRunning ? " disabled" : "")
                    .Append(">删除索引</button>");
            }
            sb.Append("</td></tr>");
        }
        sb.AppendLine("</tbody></table></div>");
        return sb.ToString();
    }

    private static void AppendHistory(StringBuilder sb, ModHistoryFile? history, ModStatusEntry m)
    {
        sb.Append("<div class=\"history\"><h4>本地版本记录（手动记录）</h4>");
        if (history is null || !history.Mods.TryGetValue(m.SourceId, out var entry) || entry.Snapshots.Count == 0)
        {
            sb.Append("<div class=\"small muted\">尚无历史快照；点击“记录当前版本”后开始记录。</div></div>");
            return;
        }
        sb.Append("<div class=\"small muted\">共 ").Append(entry.Snapshots.Count).Append(" 条记录（最新在前；版本号可能不变，内容变化以指纹区分）</div><ul class=\"histlist\">");
        foreach (var snap in entry.Snapshots.AsEnumerable().Reverse().Take(30))
        {
            string isUp = snap.UpdateState == "up_to_date" ? "b-ok" : (snap.UpdateState == "missing" ? "b-bad" : "b-info");
            string isUpLabel = snap.UpdateState == "up_to_date" ? "已同步" : (snap.UpdateState == "missing" ? "路径缺失" : "有更新/变化");
            string fmt = snap.FormatState == "ok" ? "b-ok" : (snap.FormatState == "invalid" ? "b-bad" : "b-warn");
            string fmtLabel = snap.FormatState == "ok" ? "正常" : (snap.FormatState == "invalid" ? "格式错误" : "格式警告");
            string versionLabel = string.IsNullOrWhiteSpace(snap.Version)
                ? "记录 " + RecordDate(snap.At)
                : "版本 " + snap.Version;
            sb.Append("<li><span class=\"mono\">").Append(H(snap.At)).Append("</span> <span class=\"badge b-muted\">")
                .Append(H(versionLabel)).Append("</span> <span class=\"badge ").Append(isUp).Append("\">")
                .Append(isUpLabel).Append("</span> <span class=\"badge ").Append(fmt).Append("\">").Append(fmtLabel).Append("</span>")
                .Append("<div class=\"small\">XML ").Append(snap.XmlFiles).Append(" · 代码 ").Append(snap.CodeFiles)
                .Append(" · 变化 ").Append(snap.ChangeCount).Append(" · 指纹 ").Append(H(ShortHash(snap.Fingerprint))).Append("</div>");
            if (snap.Changes.Count > 0)
            {
                string sample = string.Join("；", snap.Changes.Take(3).Select(c => $"{c.Category} {c.Change} {c.Path}"));
                if (snap.ChangeCount > 3) sample += $"；… 共 {snap.ChangeCount} 项";
                sb.Append("<div class=\"small muted\">").Append(H(sample)).Append("</div>");
            }
            sb.Append("</li>");
        }
        if (entry.Snapshots.Count > 30)
            sb.Append("<li class=\"small muted\">… 其余 ").Append(entry.Snapshots.Count - 30).Append(" 条历史未在此显示</li>");
        sb.Append("</ul></div>");
    }

    private static string ShortHash(string hash) => hash.Length <= 12 ? hash : hash[..12];

    private static string RecordDate(string? at)
        => string.IsNullOrWhiteSpace(at) ? "" : (at.Length >= 10 ? at[..10] : at);

    private static string LatestRecordDate(ModHistoryFile? history, string sourceId, string fallbackAt)
    {
        if (history is not null && history.Mods.TryGetValue(sourceId, out var entry) && entry.Snapshots.Count > 0)
            return RecordDate(entry.Snapshots[^1].At);
        return RecordDate(fallbackAt);
    }

    public static string RenderDllPage(DllVersionReport r)
    {
        var sb = new StringBuilder(32768);
        sb.AppendLine("<!doctype html>");
        sb.AppendLine("<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.AppendLine("<meta http-equiv=\"refresh\" content=\"10\">");
        sb.AppendLine("<title>RimCP v3 · 引擎 / DLL 版本与指纹</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("""
        :root { color-scheme: light; --ink:#0f172a; --muted:#64748b; --line:#e2e8f0; --bg:#f1f5f9; --card:#fff; --ok:#047857; --okbg:#d1fae5; --warn:#b45309; --warnbg:#fef3c7; --bad:#b91c1c; --badbg:#fee2e2; --accent:#2563eb; --accentbg:#dbeafe; }
        * { box-sizing: border-box; }
        body { margin:0; padding:28px; background:var(--bg); color:var(--ink); font: 14px/1.5 -apple-system, "Segoe UI", "Microsoft YaHei", sans-serif; }
        .head { display:flex; align-items:center; gap:12px; flex-wrap:wrap; }
        h1 { margin:0 0 4px; font-size:24px; } .sub { color:var(--muted); font-size:12px; margin-bottom:16px; word-break:break-all; }
        .btn { background:var(--card); border:1px solid var(--line); border-radius:8px; padding:7px 12px; cursor:pointer; font:inherit; color:var(--ink); text-decoration:none; display:inline-flex; align-items:center; }
        .alert { padding:10px 14px; border-radius:9px; margin-bottom:14px; background:var(--warnbg); border:1px solid #fdba74; color:#9a3412; font-weight:650; }
        .alert.ok { background:var(--okbg); border-color:#a7f3d0; color:var(--ok); }
        .cards { display:grid; grid-template-columns:repeat(auto-fit,minmax(140px,1fr)); gap:12px; margin-bottom:16px; }
        .card { background:var(--card); border:1px solid var(--line); border-radius:10px; padding:12px 14px; }
        .card .label { color:var(--muted); font-size:12px; } .card .num { font-size:22px; font-weight:700; margin-top:2px; }
        .tablewrap { overflow-x:auto; border-radius:10px; border:1px solid var(--line); background:var(--card); }
        table { width:100%; border-collapse:collapse; min-width:1400px; }
        th, td { text-align:left; padding:9px 10px; border-bottom:1px solid var(--line); vertical-align:top; }
        th { font-size:12px; color:var(--muted); background:#f8fafc; position:sticky; top:0; }
        tr:last-child td { border-bottom:0; }
        tr.changed td { background:#fffbeb; } tr.missing td { background:#fef2f2; } tr.new td { background:#eff6ff; }
        .name { font-weight:650; word-break:break-all; }
        .small { color:var(--muted); font-size:12px; word-break:break-all; }
        .mono, .hash { font-family:Consolas, "Courier New", monospace; font-size:11px; word-break:break-all; }
        .hash { color:#334155; max-width:230px; }
        .version { word-break:break-all; max-width:230px; font-family:Consolas, "Courier New", monospace; font-size:12px; }
        .badge { display:inline-block; padding:2px 8px; border-radius:999px; font-size:12px; font-weight:650; white-space:nowrap; }
        .b-ok { color:var(--ok); background:var(--okbg); } .b-warn { color:var(--warn); background:var(--warnbg); } .b-bad { color:var(--bad); background:var(--badbg); } .b-info { color:var(--accent); background:var(--accentbg); }
        .muted { color:var(--muted); }
        """);
        sb.AppendLine("</style></head><body>");
        sb.AppendLine("<div class=\"head\"><h1>RimCP v3 · 引擎 / DLL 版本与指纹</h1><a class=\"btn\" href=\"/\">← 返回看板</a></div>");
        sb.Append("<div class=\"sub\">游戏目录 ").Append(H(DisplayPath(r.GameDir)))
            .Append(" · 扫描时间 ").Append(H(r.GeneratedAt))
            .Append(" · 基线记录时间 ").Append(H(string.IsNullOrWhiteSpace(r.BaselineRecordedAt) ? "未记录" : r.BaselineRecordedAt))
            .Append(" · 基线文件 ").Append(H(DisplayPath(r.BaselinePath)))
            .Append("<br>基线由全量构建/首次运行写入。官方 Waylith 或游戏更新后，这里会显示变化；请回到看板执行“全量重建”来更新索引和基线。页面每 10 秒自动刷新。</div>").AppendLine();
        if (r.AttentionCount > 0)
        {
            sb.Append("<div class=\"alert\">检测到 ")
                .Append(r.ChangedCount).Append(" 个 DLL 已更新、")
                .Append(r.NewCount).Append(" 个新增、")
                .Append(r.MissingCount).Append(" 个缺失。请返回看板执行“全量重建”。</div>").AppendLine();
        }
        else
        {
            sb.AppendLine("<div class=\"alert ok\">当前 DLL 版本与指纹与本地基线一致。</div>");
        }
        foreach (string note in r.Notes)
            sb.Append("<div class=\"small muted\">").Append(H(note)).AppendLine("</div>");
        sb.AppendLine("<div class=\"cards\">");
        void Card(string label, int num) => sb.Append("<div class=\"card\"><div class=\"label\">").Append(H(label)).Append("</div><div class=\"num\">").Append(num).AppendLine("</div></div>");
        Card("跟踪的 DLL", r.Total);
        Card("一致", r.Total - r.AttentionCount);
        Card("已更新", r.ChangedCount);
        Card("新增", r.NewCount);
        Card("缺失", r.MissingCount);
        sb.AppendLine("</div>");
        sb.AppendLine("<div class=\"tablewrap\"><table><thead><tr><th>DLL / 类别</th><th>当前版本</th><th>当前 SHA-256 指纹</th><th>基线版本</th><th>基线 SHA-256 指纹</th><th>状态 / 变化</th></tr></thead><tbody>");
        foreach (var row in r.Dlls)
        {
            string cls = row.State is "changed" or "new" or "missing" ? row.State : "";
            (string badge, string badgeCls) = row.State switch
            {
                "changed" => ("已更新", "b-warn"),
                "new" => ("新增", "b-info"),
                "missing" => ("缺失", "b-bad"),
                _ => ("一致", "b-ok"),
            };
            sb.Append("<tr class=\"").Append(cls).Append("\">");
            sb.Append("<td><div class=\"name\">").Append(H(row.FileName)).Append("</div><div class=\"small\">")
                .Append(H(row.Category)).Append(" · ").Append(row.Bytes is null ? "当前缺失" : Mass(row.Bytes.Value)).Append("</div>");
            if (!string.IsNullOrWhiteSpace(row.LastWriteTime))
                sb.Append("<div class=\"small\">修改时间 ").Append(H(row.LastWriteTime)).Append("</div>");
            sb.Append("</td>");
            sb.Append("<td>").Append(VersionCell(row.ProductVersion, row.FileVersion, row.AssemblyVersion)).Append("</td>");
            sb.Append("<td>").Append(HashCell(row.Sha256)).Append("</td>");
            sb.Append("<td>").Append(VersionCell(row.BaseProductVersion, row.BaseFileVersion, row.BaseAssemblyVersion)).Append("</td>");
            sb.Append("<td>").Append(HashCell(row.BaseSha256)).Append("</td>");
            sb.Append("<td><span class=\"badge ").Append(badgeCls).Append("\">").Append(badge).Append("</span>");
            if (!string.IsNullOrWhiteSpace(row.ChangeSummary))
                sb.Append("<div class=\"small\">").Append(H(row.ChangeSummary)).Append("</div>");
            sb.Append("</td></tr>");
        }
        sb.AppendLine("</tbody></table></div>");
        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    private static string VersionCell(string? product, string? file, string? assembly)
    {
        string main = !string.IsNullOrWhiteSpace(product) ? product!
            : !string.IsNullOrWhiteSpace(file) ? file!
            : !string.IsNullOrWhiteSpace(assembly) ? assembly! : "";
        if (string.IsNullOrWhiteSpace(main)) return "<span class=\"muted\">—</span>";
        var sb = new StringBuilder();
        sb.Append("<div class=\"version\" title=\"").Append(H(main)).Append("\">").Append(H(main)).Append("</div>");
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(assembly) && !string.Equals(assembly, main, StringComparison.Ordinal))
            parts.Add("程序集 " + assembly);
        if (!string.IsNullOrWhiteSpace(file) && !string.Equals(file, main, StringComparison.Ordinal))
            parts.Add("文件 " + file);
        if (parts.Count > 0)
            sb.Append("<div class=\"small\">").Append(H(string.Join(" · ", parts))).Append("</div>");
        return sb.ToString();
    }

    private static string HashCell(string? hash)
        => string.IsNullOrWhiteSpace(hash)
            ? "<span class=\"muted\">—</span>"
            : "<div class=\"hash\" title=\"" + H(hash) + "\">" + H(hash) + "</div>";

    private static string Mass(long bytes)
    {
        if (bytes >= 1024 * 1024) return (bytes / 1024.0 / 1024.0).ToString("0.##") + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
        return bytes + " B";
    }

    private static string DisplayPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            string full = Path.GetFullPath(path);
            string cwd = Path.GetFullPath(Environment.CurrentDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.StartsWith(cwd + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return Path.GetRelativePath(cwd, full);
            return path;
        }
        catch { return path; }
    }

    public static string? ImageContentType(string path)
        => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => null,
        };
}
