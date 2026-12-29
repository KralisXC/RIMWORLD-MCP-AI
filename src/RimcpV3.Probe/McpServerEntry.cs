using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace RimcpV3.Probe;

public static class McpServerEntry
{
    public static async Task RunAsync(string dbPath, string? workspacePath = null, string? overlayPath = null)
    {
        dbPath = Path.GetFullPath(dbPath);
        if (!File.Exists(dbPath)) throw new FileNotFoundException("Catalog database not found.", dbPath);
        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            workspacePath = Path.GetFullPath(workspacePath);
            if (!File.Exists(workspacePath)) throw new FileNotFoundException("Workspace config not found.", workspacePath);
        }
        if (!string.IsNullOrWhiteSpace(overlayPath)) overlayPath = Path.GetFullPath(overlayPath);
        McpTools.Initialize(dbPath, workspacePath, overlayPath);

        var builder = Host.CreateApplicationBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Information);
        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithToolsFromAssembly(typeof(McpServerEntry).Assembly);

        using var app = builder.Build();
        await app.RunAsync();
    }
}
