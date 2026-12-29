using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RimcpV3.Probe;

/// <summary>
/// Tiny localhost-only, human-facing live dashboard. It serves one HTML page
/// (with an HTML fragment for in-page polling) plus images read directly from
/// each mod's About folder. It deliberately exposes no JSON API and never
/// modifies mods or the catalog. History is written only when the user clicks
/// "record current version" (or runs the static mods command).
/// </summary>
public static class ModDashboardServer
{
    private sealed class LiveState
    {
        public ModsStatusReport Report = null!;
        public ModHistoryFile History = null!;
    }

    public static int Run(CatalogStore store, ModStatusOptions options, string historyPath,
        int port, int intervalSeconds, bool openBrowser)
    {
        if (port < 0 || port > 65535) throw new ArgumentException("--port must be 0 (auto) or between 1 and 65535.");
        if (intervalSeconds < 1) throw new ArgumentException("--interval must be at least 1 second.");

        var gate = new object();
        var state = new LiveState();
        var scanLock = new SemaphoreSlim(1, 1);
        using var historyGate = new SemaphoreSlim(1, 1);

        // Initial scan; do not create history on startup (recording is manual).
        ScanAndCache(store, options, historyPath, state, scanLock, gate,
            recordHistory: false, CancellationToken.None).GetAwaiter().GetResult();

        TcpListener? listener = null;
        int actualPort = port;
        if (port == 0)
        {
            for (int candidatePort = 5188; candidatePort <= 5217; candidatePort++)
            {
                var candidate = new TcpListener(IPAddress.Loopback, candidatePort);
                try
                {
                    candidate.Start();
                    listener = candidate;
                    actualPort = candidatePort;
                    break;
                }
                catch (SocketException) { /* try the next localhost port */ }
            }
            if (listener is null)
                throw new InvalidOperationException("Cannot listen on any localhost port from 5188 to 5217.");
        }
        else
        {
            listener = new TcpListener(IPAddress.Loopback, port);
            try { listener.Start(); }
            catch (SocketException ex)
            {
                throw new InvalidOperationException($"Cannot listen on http://127.0.0.1:{port}/: {ex.Message}");
            }
        }

        string url = $"http://127.0.0.1:{actualPort}/";
        Console.Error.WriteLine($"mods live dashboard: {url}");
        Console.Error.WriteLine($"scan interval: {intervalSeconds}s; history file: {historyPath} (manual recording only)");
        Console.Error.WriteLine("press Ctrl+C to stop");
        Console.WriteLine(url);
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
                    await ScanAndCache(store, options, historyPath, state, scanLock, gate,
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
                _ = Task.Run(() => HandleClient(client, store, options, historyPath, state,
                    scanLock, gate, historyGate, intervalSeconds, cts.Token));
            }
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { scanner.Wait(5000); } catch { }
        }
        return 0;
    }

    private static async Task<bool> ScanAndCache(CatalogStore store, ModStatusOptions options,
        string historyPath, LiveState state, SemaphoreSlim scanLock, object gate,
        bool recordHistory, CancellationToken ct)
    {
        await scanLock.WaitAsync(ct);
        try
        {
            var report = ModStatusInspector.Inspect(store, options);
            var history = ModHistoryStore.Load(historyPath);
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
            }
            return changed;
        }
        finally
        {
            scanLock.Release();
        }
    }

    private static async Task HandleClient(TcpClient client, CatalogStore store, ModStatusOptions options,
        string historyPath, LiveState state, SemaphoreSlim scanLock, object gate,
        SemaphoreSlim historyGate, int intervalSeconds, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var request = await ReadRequestHead(stream, ct);
                if (request is null) return;
                string[] lines = request.Split("\r\n");
                string[] parts = lines[0].Split(' ');
                if (parts.Length < 2) { await WriteTextAsync(stream, 400, "text/plain; charset=utf-8", "bad request"); return; }
                string method = parts[0].ToUpperInvariant();
                string target = parts[1];
                int q = target.IndexOf('?');
                string path = q >= 0 ? target[..q] : target;
                bool headOnly = method == "HEAD";
                if (method != "GET" && method != "HEAD" && !(method == "POST" && path == "/record"))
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
                        intervalSeconds, historyPath);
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
                        html = ModDashboardRenderer.RenderFragment(state.Report, state.History);
                        stamp = state.Report.GeneratedAt;
                    }
                    await WriteTextAsync(stream, 200, "text/html; charset=utf-8", html, headOnly,
                        extraHeaders: $"X-Generated-At: {stamp}\r\n");
                    return;
                }
                if (path == "/record" && method == "POST")
                {
                    await historyGate.WaitAsync(ct);
                    bool changed;
                    try
                    {
                        changed = await ScanAndCache(store, options, historyPath, state, scanLock, gate,
                            recordHistory: true, ct);
                    }
                    finally
                    {
                        historyGate.Release();
                    }
                    await WriteTextAsync(stream, 200, "text/plain; charset=utf-8",
                        changed ? "recorded:changed" : "recorded:same");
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
                    byte[] bytes = await File.ReadAllBytesAsync(imagePath, ct);
                    await WriteResponseAsync(stream, 200, contentType, bytes, headOnly,
                        "Cache-Control: no-store\r\n");
                    return;
                }
                if (path == "/favicon.ico")
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"), ct);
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
            413 => "Payload Too Large", 415 => "Unsupported Media Type", 500 => "Internal Server Error",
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
