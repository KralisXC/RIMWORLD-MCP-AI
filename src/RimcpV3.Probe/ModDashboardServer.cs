using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RimcpV3.Probe;

/// <summary>
/// Localhost-only, human-facing live dashboard. It serves one HTML page, an
/// HTML fragment for in-page polling, and images streamed directly from each
/// source's About folder. Build actions are triggered from the page:
///   - full rebuild: spawns the same exe with "pack" (all selected sources)
///   - per-source rebuild: replaces that source completely in the overlay
///     (XML + DLL + raw source), without incremental XML patch-style updates.
/// There is deliberately no JSON API. History is written only on an explicit
/// manual record/build action.
/// </summary>
public static class ModDashboardServer
{
    private sealed class LiveState
    {
        public CatalogStore? Store;
        public RuntimePaths Paths = null!;
        public ModsStatusReport Report = null!;
        public ModHistoryFile History = null!;
        public DllVersionReport DllReport = null!;
        public string DllBaselinePath = "";
        public bool ActionRunning;
        public string? ActionKind;
        public string? ActionTarget;
        public string? ActionMessage;
        public bool? ActionOk;
    }

    private sealed class RuntimePaths
    {
        public string Game { get; set; } = "";
        public string ModsConfig { get; set; } = "";
        public string LocalMods { get; set; } = "";
        public string Workshop { get; set; } = "";
        public ModStatusOptions ToOptions()
            => new() { Game = Game, ModsConfig = ModsConfig, LocalMods = LocalMods, Workshop = Workshop };
    }

    private static string Now() => DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz");

    private static CatalogStore OpenStore(string dbPath, string? overlayPath)
        => string.IsNullOrWhiteSpace(overlayPath)
            ? new CatalogStore(dbPath)
            : new CatalogStore(dbPath, overlayPath);

    public static int Run(string dbPath, string? overlayPath, ModStatusOptions options, string historyPath,
        int port, int intervalSeconds, bool openBrowser)
    {
        dbPath = Path.GetFullPath(dbPath);
        if (overlayPath is not null) overlayPath = Path.GetFullPath(overlayPath);
        if (port < 0 || port > 65535) throw new ArgumentException("--port must be 0 (auto) or between 1 and 65535.");
        if (intervalSeconds < 1) throw new ArgumentException("--interval must be at least 1 second.");

        var gate = new object();
        var scanLock = new SemaphoreSlim(1, 1);
        var historyGate = new SemaphoreSlim(1, 1);
        var state = new LiveState
        {
            Store = OpenStore(dbPath, overlayPath),
        };
        var initial = ModStatusInspector.ResolveCurrentSources(state.Store!, options);
        state.Paths = new RuntimePaths
        {
            Game = initial.GameDir,
            ModsConfig = initial.ModsConfig,
            LocalMods = initial.LocalMods,
            Workshop = initial.Workshop ?? "",
        };
        state.DllBaselinePath = DllVersionInspector.BaselinePathForDb(dbPath);
        string settingsPath = Path.Combine(Path.GetDirectoryName(dbPath) ?? Environment.CurrentDirectory, "rimcp-paths.cmd");

        // Initial scan; do not create history on startup (recording is manual).
        ScanAndCache(state, historyPath, scanLock, gate, recordHistory: false, CancellationToken.None)
            .GetAwaiter().GetResult();

        TcpListener? listener = null;
        int actualPort = port;
        if (port == 0)
        {
            for (int candidatePort = 5188; candidatePort <= 5217; candidatePort++)
            {
                var candidate = new TcpListener(IPAddress.Loopback, candidatePort);
                try { candidate.Start(); listener = candidate; actualPort = candidatePort; break; }
                catch (SocketException) { /* try the next localhost port */ }
            }
            if (listener is null)
            {
                state.Store?.Dispose();
                throw new InvalidOperationException("Cannot listen on any localhost port from 5188 to 5217.");
            }
        }
        else
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            try { listener.Start(); }
            catch (SocketException ex)
            {
                state.Store?.Dispose();
                throw new InvalidOperationException($"Cannot listen on http://127.0.0.1:{port}/: {ex.Message}");
            }
        }

        string url = $"http://127.0.0.1:{actualPort}/";
        Console.WriteLine(url);
        Console.Error.WriteLine($"mods live dashboard: {url}");
        Console.Error.WriteLine($"scan interval: {intervalSeconds}s; history file: {historyPath} (manual recording only)");
        Console.Error.WriteLine("press Ctrl+C to stop");
        if (openBrowser)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { Console.Error.WriteLine($"could not open browser: {ex.Message}"); }
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
            try { listener.Stop(); } catch { }
        };

        var scanner = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(intervalSeconds * 1000, cts.Token); }
                catch (OperationCanceledException) { break; }
                try
                {
                    await ScanAndCache(state, historyPath, scanLock, gate,
                        recordHistory: false, cts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"scan failed: {ex.Message}");
                }
            }
        });

        try
        {
            while (!cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (SocketException) { break; }
                catch (ObjectDisposedException) { break; }
                _ = Task.Run(() => HandleClient(client, dbPath, overlayPath, historyPath, settingsPath, state,
                    scanLock, gate, historyGate, intervalSeconds, cts));
            }
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { scanner.Wait(5000); } catch { }
            lock (gate)
            {
                try { state.Store?.Dispose(); } catch { }
                state.Store = null;
            }
        }
        return 0;
    }

    private static async Task<bool> ScanAndCache(LiveState state, string historyPath,
        SemaphoreSlim scanLock, object gate, bool recordHistory, CancellationToken ct)
    {
        await scanLock.WaitAsync(ct);
        try
        {
            CatalogStore store;
            lock (gate) store = state.Store ?? throw new InvalidOperationException("Catalog is temporarily unavailable.");
            var report = ModStatusInspector.Inspect(store, state.Paths.ToOptions());
            var history = ModHistoryStore.Load(historyPath);
            var dllReport = DllVersionInspector.Inspect(state.Paths.Game, state.DllBaselinePath);
            bool changed = false;
            if (recordHistory)
            {
                changed = ModHistoryStore.Apply(history, report);
                if (changed) ModHistoryStore.Save(historyPath, history);
            }
            lock (gate)
            {
                state.Report = report;
                state.History = history;
                state.DllReport = dllReport;
            }
            return changed;
        }
        finally
        {
            scanLock.Release();
        }
    }

    private static bool TryStartAction(object gate, LiveState state, string kind, string target,
        Func<CancellationToken, Task<string>> work, CancellationToken ct)
    {
        lock (gate)
        {
            if (state.ActionRunning) return false;
            state.ActionRunning = true;
            state.ActionKind = kind;
            state.ActionTarget = target;
            state.ActionMessage = kind switch
            {
                "all" => "正在全量重建（pack），可能需要几分钟…",
                "delete" => $"正在删除索引 {target}…",
                _ => $"正在完整重建 {target}…",
            };
            state.ActionOk = null;
        }
        _ = Task.Run(async () =>
        {
            string message;
            bool ok = true;
            try
            {
                message = await work(ct);
            }
            catch (OperationCanceledException)
            {
                ok = false;
                message = "操作已取消";
            }
            catch (Exception ex)
            {
                ok = false;
                message = "失败：" + ex.Message;
            }
            lock (gate)
            {
                state.ActionRunning = false;
                state.ActionMessage = message + " · " + Now();
                state.ActionOk = ok;
            }
        });
        return true;
    }

    private static async Task<string> RebuildAllAsync(LiveState state, string historyPath,
        string dbPath, string? overlayPath, SemaphoreSlim scanLock, object gate, CancellationToken ct)
    {
        await scanLock.WaitAsync(ct);
        try
        {
            CatalogStore old;
            lock (gate) old = state.Store ?? throw new InvalidOperationException("Catalog is unavailable.");
            var ctx = ModStatusInspector.ResolveCurrentSources(old, state.Paths.ToOptions());
            string gameDir = ctx.GameDir;
            string modsConfig = ctx.ModsConfig;
            string localMods = ctx.LocalMods;
            string? workshop = ctx.Workshop;
            old.Dispose();
            lock (gate) state.Store = null;

            // A full rebuild must also drop previous per-source overlay
            // replacements; otherwise they would keep shadowing the fresh base.
            if (overlayPath is not null)
            {
                using var cleanup = OpenStore(dbPath, overlayPath);
                foreach (string sourceId in cleanup.ListOverlaySources())
                    cleanup.RevertSource(sourceId);
                cleanup.Checkpoint();
            }

            var psi = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate current executable for full rebuild."),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            void Arg(string value) => psi.ArgumentList.Add(value);
            Arg("pack");
            Arg("--db"); Arg(dbPath);
            if (overlayPath is not null) { Arg("--overlay"); Arg(overlayPath); }
            Arg("--game"); Arg(gameDir);
            Arg("--mods-config"); Arg(modsConfig);
            Arg("--local-mods"); Arg(localMods);
            if (!string.IsNullOrWhiteSpace(workshop)) { Arg("--workshop"); Arg(workshop); }
            Arg("--include-engine"); Arg("--include-mod-code"); Arg("--include-nested"); Arg("--include-cross-graph");
            Arg("--out"); Arg(Path.Combine(Path.GetDirectoryName(dbPath) ?? Environment.CurrentDirectory, "hybrid_pack.json"));

            string output = "";
            int exitCode;
            using (var proc = new Process { StartInfo = psi })
            {
                if (!proc.Start()) throw new InvalidOperationException("Could not start full rebuild process.");
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                try
                {
                    await proc.WaitForExitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    throw;
                }
                output = (await stdoutTask) + "\n" + (await stderrTask);
                exitCode = proc.ExitCode;
            }
            // Always reopen the store before reporting failure so the dashboard
            // can recover and show the current state.
            var reopened = OpenStore(dbPath, overlayPath);
            lock (gate) state.Store = reopened;
            if (exitCode != 0)
            {
                string tail = Tail(output, 600);
                throw new InvalidOperationException($"全量重建失败（exit {exitCode}）：{tail}");
            }
            var report = ModStatusInspector.Inspect(reopened, state.Paths.ToOptions());
            var history = ModHistoryStore.Load(historyPath);
            var dllReport = DllVersionInspector.Inspect(state.Paths.Game, state.DllBaselinePath);
            bool changed = ModHistoryStore.Apply(history, report);
            if (changed) ModHistoryStore.Save(historyPath, history);
            lock (gate)
            {
                state.Report = report;
                state.History = history;
                state.DllReport = dllReport;
            }
            return $"全量重建完成：{report.ModCount} 个来源，已更新/变化 {report.UpdatedCount} 项";
        }
        finally
        {
            if (state.Store is null)
            {
                // If startup or child launch failed before reopening, restore a usable store.
                try
                {
                    var restored = OpenStore(dbPath, overlayPath);
                    lock (gate) state.Store ??= restored;
                }
                catch { /* keep original error */ }
            }
            scanLock.Release();
        }
    }

    private static async Task<string> RebuildSourceAsync(LiveState state, string historyPath,
        string sourceId, SemaphoreSlim scanLock, object gate, CancellationToken ct)
    {
        await scanLock.WaitAsync(ct);
        try
        {
            CatalogStore store;
            lock (gate) store = state.Store ?? throw new InvalidOperationException("Catalog is unavailable.");
            var res = SingleSourceRebuilder.Rebuild(store, state.Paths.ToOptions(), sourceId);
            var report = ModStatusInspector.Inspect(store, state.Paths.ToOptions());
            var history = ModHistoryStore.Load(historyPath);
            var dllReport = DllVersionInspector.Inspect(state.Paths.Game, state.DllBaselinePath);
            bool changed = ModHistoryStore.Apply(history, report);
            if (changed) ModHistoryStore.Save(historyPath, history);
            lock (gate)
            {
                state.Report = report;
                state.History = history;
                state.DllReport = dllReport;
            }
            string warn = res.Warnings.Count > 0 ? $"（{res.Warnings.Count} 条警告）" : "";
            return $"已完整重建 {res.Name}：XML {res.XmlFiles}，DLL {res.CodeAssemblies}，源码 {res.SourceFiles}，符号 {res.Symbols}，边 {res.Edges}，{res.ElapsedSeconds:0.0}s{warn}";
        }
        finally
        {
            scanLock.Release();
        }
    }

    private static async Task<string> DeleteSourceAsync(LiveState state, string historyPath, string sourceId,
        SemaphoreSlim scanLock, object gate, CancellationToken ct)
    {
        await scanLock.WaitAsync(ct);
        try
        {
            CatalogStore store;
            string displayName;
            lock (gate)
            {
                store = state.Store ?? throw new InvalidOperationException("Catalog is unavailable.");
                var entry = state.Report.Mods.FirstOrDefault(m =>
                    string.Equals(m.SourceId, sourceId, StringComparison.OrdinalIgnoreCase));
                if (entry is not null && entry.Kind.Equals("official", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("原版 / DLC 不能删除索引，请使用重建。");
                displayName = entry?.Name ?? sourceId;
            }
            var res = store.DeleteSourceFull(sourceId);
            int symbols = res.RemovedMainSymbols + res.RemovedBaseSymbols;
            int files = res.RemovedMainFiles + res.RemovedBaseFiles;
            int edges = res.RemovedMainEdges + res.RemovedBaseEdges;
            if (symbols == 0 && files == 0 && edges == 0)
                return $"{displayName} 尚未建立索引，无需删除";
            ModHistoryStore.RemoveSource(historyPath, sourceId);
            store.Checkpoint();
            var report = ModStatusInspector.Inspect(store, state.Paths.ToOptions());
            var history = ModHistoryStore.Load(historyPath);
            var dllReport = DllVersionInspector.Inspect(state.Paths.Game, state.DllBaselinePath);
            lock (gate)
            {
                state.Report = report;
                state.History = history;
                state.DllReport = dllReport;
            }
            return $"已删除索引：{displayName}（符号 {symbols}，文件 {files}，边 {edges}）";
        }
        finally
        {
            scanLock.Release();
        }
    }

    private static void WritePathsFile(string settingsPath, RuntimePaths paths)
    {
        var lines = new[]
        {
            "@echo off",
            "set \"GAME=" + paths.Game + "\"",
            "set \"MODS=" + paths.LocalMods + "\"",
            "set \"WORKSHOP=" + paths.Workshop + "\"",
            "set \"MODSCONFIG=" + paths.ModsConfig + "\"",
        };
        string? dir = Path.GetDirectoryName(settingsPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllLines(settingsPath, lines, new UTF8Encoding(false));
    }

    private static async Task<string> UpdateSettingsAsync(LiveState state, string historyPath, string settingsPath,
        string game, string mods, string? workshop, string modsConfig,
        SemaphoreSlim scanLock, object gate, CancellationToken ct)
    {
        string Clean(string value) => value.Trim().Trim('"');
        game = Clean(game);
        mods = Clean(mods);
        modsConfig = Clean(modsConfig);
        workshop = string.IsNullOrWhiteSpace(workshop) ? null : Clean(workshop);
        if (game.Length == 0 || !Directory.Exists(game))
            throw new InvalidOperationException("游戏目录不存在：" + game);
        if (mods.Length == 0 || !Directory.Exists(mods))
            throw new InvalidOperationException("本地 Mod 目录不存在：" + mods);
        if (workshop is not null && !Directory.Exists(workshop))
            throw new InvalidOperationException("创意工坊目录不存在：" + workshop);
        if (modsConfig.Length == 0 || !File.Exists(modsConfig))
            throw new InvalidOperationException("ModsConfig.xml 不存在：" + modsConfig);
        foreach (string p in new[] { game, mods, modsConfig, workshop ?? "" })
            if (p.Contains('"')) throw new InvalidOperationException("路径不能包含双引号。");

        await scanLock.WaitAsync(ct);
        try
        {
            CatalogStore store;
            lock (gate)
            {
                if (state.ActionRunning) throw new InvalidOperationException("当前有重建任务在运行，请稍后再修改目录。");
                store = state.Store ?? throw new InvalidOperationException("Catalog is unavailable.");
            }
            var next = new RuntimePaths
            {
                Game = Path.GetFullPath(game),
                ModsConfig = Path.GetFullPath(modsConfig),
                LocalMods = Path.GetFullPath(mods),
                Workshop = workshop is null ? "" : Path.GetFullPath(workshop),
            };
            RuntimePaths old;
            lock (gate)
            {
                old = state.Paths;
                state.Paths = next;
            }
            ModsStatusReport report;
            ModHistoryFile history;
            DllVersionReport dllReport;
            try
            {
                store.SetMeta("game_dir", next.Game);
                store.SetMeta("local_mods", next.LocalMods);
                store.SetMeta("mods_config", next.ModsConfig);
                store.SetMeta("workshop_root", next.Workshop);
                report = ModStatusInspector.Inspect(store, next.ToOptions());
                history = ModHistoryStore.Load(historyPath);
                dllReport = DllVersionInspector.Inspect(next.Game, state.DllBaselinePath);
            }
            catch
            {
                lock (gate) state.Paths = old;
                throw;
            }
            WritePathsFile(settingsPath, next);
            lock (gate)
            {
                state.Report = report;
                state.History = history;
                state.DllReport = dllReport;
            }
            return "目录已保存并重新扫描";
        }
        finally
        {
            scanLock.Release();
        }
    }

    private static string Tail(string text, int max)
    {
        text = text.Trim();
        return text.Length <= max ? text : text[^max..];
    }

    private static async Task HandleClient(TcpClient client, string dbPath, string? overlayPath,
        string historyPath, string settingsPath, LiveState state, SemaphoreSlim scanLock, object gate,
        SemaphoreSlim historyGate, int intervalSeconds, CancellationTokenSource cts)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var request = await ReadRequestHead(stream, cts.Token);
                if (request is null) return;
                string[] lines = request.Split("\r\n");
                string[] parts = lines[0].Split(' ');
                if (parts.Length < 2) { await WriteTextAsync(stream, 400, "text/plain; charset=utf-8", "bad request"); return; }
                string method = parts[0].ToUpperInvariant();
                string target = parts[1];
                int q = target.IndexOf('?');
                string path = q >= 0 ? target[..q] : target;
                string query = q >= 0 ? target[(q + 1)..] : "";
                bool headOnly = method == "HEAD";
                if (method != "GET" && method != "HEAD" &&
                    !(method == "POST" && (path == "/record" || path == "/rebuild-all" || path == "/rebuild-source"
                                           || path == "/delete-source" || path == "/settings")))
                {
                    await WriteTextAsync(stream, 405, "text/plain; charset=utf-8", "method not allowed");
                    return;
                }

                if (path == "/" || path == "/index.html")
                {
                    string html;
                    lock (gate)
                    {
                        html = ModDashboardRenderer.RenderHtml(state.Report, state.History,
                            intervalSeconds, historyPath, state.ActionMessage, state.ActionRunning, state.ActionOk,
                            state.Paths.Game, state.Paths.LocalMods, state.Paths.Workshop, state.Paths.ModsConfig,
                            settingsPath, state.DllReport);
                    }
                    await WriteTextAsync(stream, 200, "text/html; charset=utf-8", html, headOnly);
                    return;
                }
                if (path == "/fragment")
                {
                    string html;
                    string stamp;
                    lock (gate)
                    {
                        html = ModDashboardRenderer.RenderFragment(state.Report, state.History,
                            state.ActionMessage, state.ActionRunning, state.ActionOk);
                        stamp = state.Report.GeneratedAt;
                    }
                    await WriteTextAsync(stream, 200, "text/html; charset=utf-8", html, headOnly,
                        extraHeaders: $"X-Generated-At: {stamp}\r\n");
                    return;
                }
                if (path == "/dlls" || path == "/dlls.html")
                {
                    string html;
                    lock (gate) html = ModDashboardRenderer.RenderDllPage(state.DllReport);
                    await WriteTextAsync(stream, 200, "text/html; charset=utf-8", html, headOnly);
                    return;
                }
                if (path == "/record" && method == "POST")
                {
                    await historyGate.WaitAsync(cts.Token);
                    bool changed;
                    try
                    {
                        changed = await ScanAndCache(state, historyPath, scanLock, gate,
                            recordHistory: true, cts.Token);
                    }
                    finally
                    {
                        historyGate.Release();
                    }
                    await WriteTextAsync(stream, 200, "text/plain; charset=utf-8",
                        changed ? "recorded:changed" : "recorded:same");
                    return;
                }
                if (path == "/rebuild-all" && method == "POST")
                {
                    bool started = TryStartAction(gate, state, "all", "全部来源", async token =>
                    {
                        await historyGate.WaitAsync(token);
                        try
                        {
                            return await RebuildAllAsync(state, historyPath, dbPath, overlayPath,
                                scanLock, gate, token);
                        }
                        finally { historyGate.Release(); }
                    }, cts.Token);
                    await WriteTextAsync(stream, started ? 200 : 409, "text/plain; charset=utf-8",
                        started ? "action:started" : "action:busy");
                    return;
                }
                if (path == "/rebuild-source" && method == "POST")
                {
                    string sourceId = QueryValue(query, "sourceId") ?? "";
                    if (string.IsNullOrWhiteSpace(sourceId))
                    {
                        await WriteTextAsync(stream, 400, "text/plain; charset=utf-8", "missing sourceId");
                        return;
                    }
                    bool started = TryStartAction(gate, state, "source", sourceId, async token =>
                    {
                        await historyGate.WaitAsync(token);
                        try
                        {
                            return await RebuildSourceAsync(state, historyPath, sourceId,
                                scanLock, gate, token);
                        }
                        finally { historyGate.Release(); }
                    }, cts.Token);
                    await WriteTextAsync(stream, started ? 200 : 409, "text/plain; charset=utf-8",
                        started ? "action:started" : "action:busy");
                    return;
                }
                if (path == "/delete-source" && method == "POST")
                {
                    string sourceId = QueryValue(query, "sourceId") ?? "";
                    if (string.IsNullOrWhiteSpace(sourceId))
                    {
                        await WriteTextAsync(stream, 400, "text/plain; charset=utf-8", "missing sourceId");
                        return;
                    }
                    string targetName;
                    lock (gate)
                    {
                        targetName = state.Report.Mods.FirstOrDefault(m =>
                            string.Equals(m.SourceId, sourceId, StringComparison.OrdinalIgnoreCase))?.Name ?? sourceId;
                    }
                    bool started = TryStartAction(gate, state, "delete", targetName, async token =>
                    {
                        await historyGate.WaitAsync(token);
                        try
                        {
                            return await DeleteSourceAsync(state, historyPath, sourceId,
                                scanLock, gate, token);
                        }
                        finally { historyGate.Release(); }
                    }, cts.Token);
                    await WriteTextAsync(stream, started ? 200 : 409, "text/plain; charset=utf-8",
                        started ? "action:started" : "action:busy");
                    return;
                }
                if (path == "/settings" && method == "POST")
                {
                    string game = QueryValue(query, "game") ?? "";
                    string mods = QueryValue(query, "mods") ?? "";
                    string workshop = QueryValue(query, "workshop") ?? "";
                    string modsConfig = QueryValue(query, "modsConfig") ?? "";
                    try
                    {
                        await UpdateSettingsAsync(state, historyPath, settingsPath, game, mods, workshop, modsConfig,
                            scanLock, gate, cts.Token);
                        await WriteTextAsync(stream, 200, "text/plain; charset=utf-8", "settings:saved");
                    }
                    catch (Exception ex)
                    {
                        await WriteTextAsync(stream, 400, "text/plain; charset=utf-8", "settings:" + ex.Message);
                    }
                    return;
                }
                if (path.StartsWith("/image/", StringComparison.Ordinal))
                {
                    string id;
                    try { id = Uri.UnescapeDataString(path["/image/".Length..]); }
                    catch { id = ""; }
                    string? imagePath;
                    lock (gate)
                    {
                        imagePath = state.Report.Mods.FirstOrDefault(m =>
                            string.Equals(m.SourceId, id, StringComparison.OrdinalIgnoreCase))?.ImagePath;
                    }
                    if (imagePath is null || !File.Exists(imagePath))
                    {
                        await WriteTextAsync(stream, 404, "text/plain; charset=utf-8", "no image");
                        return;
                    }
                    string? contentType = ModDashboardRenderer.ImageContentType(imagePath);
                    if (contentType is null)
                    {
                        await WriteTextAsync(stream, 415, "text/plain; charset=utf-8", "unsupported image");
                        return;
                    }
                    var info = new FileInfo(imagePath);
                    if (info.Length > 32L * 1024 * 1024)
                    {
                        await WriteTextAsync(stream, 413, "text/plain; charset=utf-8", "image too large");
                        return;
                    }
                    byte[] bytes = await File.ReadAllBytesAsync(imagePath, cts.Token);
                    await WriteResponseAsync(stream, 200, contentType, bytes, headOnly, "Cache-Control: no-store\r\n");
                    return;
                }
                if (path == "/favicon.ico")
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"), cts.Token);
                    return;
                }
                await WriteTextAsync(stream, 404, "text/plain; charset=utf-8", "not found");
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"http error: {ex.Message}");
            }
        }
    }

    private static string? QueryValue(string query, string name)
    {
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string key = eq >= 0 ? pair[..eq] : pair;
            if (!Uri.UnescapeDataString(key).Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            string value = eq >= 0 ? pair[(eq + 1)..] : "";
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        return null;
    }

    private static async Task<string?> ReadRequestHead(NetworkStream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        while (ms.Length <= 16384)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(), ct);
            if (n <= 0) break;
            ms.Write(buffer, 0, n);
            byte[] data = ms.GetBuffer();
            int len = (int)ms.Length;
            for (int i = 0; i + 3 < len; i++)
            {
                if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
                    return Encoding.ASCII.GetString(data, 0, i);
            }
        }
        return null;
    }

    private static async Task WriteTextAsync(NetworkStream stream, int status, string contentType,
        string text, bool headOnly = false, string extraHeaders = "")
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        await WriteResponseAsync(stream, status, contentType, bytes, headOnly, extraHeaders);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string contentType,
        byte[] body, bool headOnly, string extraHeaders = "")
    {
        string reason = status switch
        {
            200 => "OK", 400 => "Bad Request", 404 => "Not Found", 405 => "Method Not Allowed",
            409 => "Conflict", 413 => "Payload Too Large", 415 => "Unsupported Media Type", 500 => "Internal Server Error",
            _ => "OK",
        };
        var headers = new StringBuilder();
        headers.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
        headers.Append("Content-Type: ").Append(contentType).Append("\r\n");
        headers.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        headers.Append("Cache-Control: no-store\r\n");
        headers.Append(extraHeaders);
        headers.Append("Connection: close\r\n\r\n");
        byte[] head = Encoding.ASCII.GetBytes(headers.ToString());
        await stream.WriteAsync(head);
        if (!headOnly && body.Length > 0) await stream.WriteAsync(body);
        await stream.FlushAsync();
    }
}
