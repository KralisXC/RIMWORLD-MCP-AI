using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RimcpV3.Probe;

public sealed class DllBaselineFile
{
    public string Schema { get; set; } = "rimcp-dll-baseline-1";
    public string RecordedAt { get; set; } = "";
    public string GameDir { get; set; } = "";
    public List<DllVersionSnapshot> Dlls { get; set; } = new();
}

public sealed class DllVersionSnapshot
{
    public string FileName { get; set; } = "";
    public string Category { get; set; } = "";
    public string Assembly { get; set; } = "";
    public string? AssemblyVersion { get; set; }
    public string? FileVersion { get; set; }
    public string? ProductVersion { get; set; }
    public long Bytes { get; set; }
    public string Sha256 { get; set; } = "";
    public string LastWriteTime { get; set; } = "";
}

public sealed class DllVersionRow
{
    public string FileName { get; set; } = "";
    public string Category { get; set; } = "";
    public string? AssemblyVersion { get; set; }
    public string? FileVersion { get; set; }
    public string? ProductVersion { get; set; }
    public long? Bytes { get; set; }
    public string? Sha256 { get; set; }
    public string? LastWriteTime { get; set; }
    public string? BaseAssemblyVersion { get; set; }
    public string? BaseFileVersion { get; set; }
    public string? BaseProductVersion { get; set; }
    public long? BaseBytes { get; set; }
    public string? BaseSha256 { get; set; }
    public string? BaseLastWriteTime { get; set; }
    public string State { get; set; } = "same";
    public string ChangeSummary { get; set; } = "";
}

public sealed class DllVersionReport
{
    public string GameDir { get; set; } = "";
    public string BaselinePath { get; set; } = "";
    public string GeneratedAt { get; set; } = "";
    public string BaselineRecordedAt { get; set; } = "";
    public bool BaselineInitializedNow { get; set; }
    public int Total { get; set; }
    public int ChangedCount { get; set; }
    public int NewCount { get; set; }
    public int MissingCount { get; set; }
    public int AttentionCount => ChangedCount + NewCount + MissingCount;
    public List<DllVersionRow> Dlls { get; set; } = new();
    public List<string> Notes { get; set; } = new();
}

/// <summary>
/// Local baseline of official engine/game DLL versions and SHA-256
/// fingerprints. A full build records the current DLLs as the baseline; the
/// dashboard compares against it and can show changed/new/missing DLLs.
/// </summary>
public static class DllVersionInspector
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string BaselinePathForDb(string dbPath)
    {
        string full = Path.GetFullPath(dbPath);
        string dir = Path.GetDirectoryName(full) ?? Environment.CurrentDirectory;
        return Path.Combine(dir, Path.GetFileNameWithoutExtension(full) + ".dll-baseline.json");
    }

    public static DllVersionReport Inspect(string gameDir, string baselinePath)
    {
        gameDir = Path.GetFullPath(gameDir);
        var current = Scan(gameDir);
        DllBaselineFile? baseline = Load(baselinePath);
        bool initializedNow = false;
        var notes = new List<string>();
        if (baseline is null)
        {
            baseline = new DllBaselineFile
            {
                RecordedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
                GameDir = gameDir,
                Dlls = current,
            };
            Save(baselinePath, baseline);
            initializedNow = true;
            notes.Add("首次运行：已用当前 DLL 建立本地基线。");
        }

        var currentMap = current.ToDictionary(d => d.FileName, StringComparer.OrdinalIgnoreCase);
        var baselineMap = baseline.Dlls.ToDictionary(d => d.FileName, StringComparer.OrdinalIgnoreCase);
        var names = currentMap.Keys.Concat(baselineMap.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => CategoryRank((currentMap.TryGetValue(n, out var c) ? c : baselineMap[n]).Category))
            .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var rows = new List<DllVersionRow>();
        foreach (string name in names)
        {
            currentMap.TryGetValue(name, out var cur);
            baselineMap.TryGetValue(name, out var old);
            var source = cur ?? old!;
            string state;
            if (cur is null) state = "missing";
            else if (old is null) state = "new";
            else if (string.Equals(cur.Sha256, old.Sha256, StringComparison.OrdinalIgnoreCase)
                     && cur.AssemblyVersion == old.AssemblyVersion
                     && cur.FileVersion == old.FileVersion
                     && cur.ProductVersion == old.ProductVersion)
                state = "same";
            else state = "changed";

            rows.Add(new DllVersionRow
            {
                FileName = name,
                Category = source.Category,
                AssemblyVersion = cur?.AssemblyVersion,
                FileVersion = cur?.FileVersion,
                ProductVersion = cur?.ProductVersion,
                Bytes = cur?.Bytes,
                Sha256 = cur?.Sha256,
                LastWriteTime = cur?.LastWriteTime,
                BaseAssemblyVersion = old?.AssemblyVersion,
                BaseFileVersion = old?.FileVersion,
                BaseProductVersion = old?.ProductVersion,
                BaseBytes = old?.Bytes,
                BaseSha256 = old?.Sha256,
                BaseLastWriteTime = old?.LastWriteTime,
                State = state,
                ChangeSummary = DescribeChanges(cur, old),
            });
        }

        return new DllVersionReport
        {
            GameDir = gameDir,
            BaselinePath = Path.GetFullPath(baselinePath),
            GeneratedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            BaselineRecordedAt = baseline.RecordedAt,
            BaselineInitializedNow = initializedNow,
            Total = rows.Count,
            ChangedCount = rows.Count(r => r.State == "changed"),
            NewCount = rows.Count(r => r.State == "new"),
            MissingCount = rows.Count(r => r.State == "missing"),
            Dlls = rows,
            Notes = notes,
        };
    }

    public static void RecordBaseline(string dbPath, string gameDir)
    {
        gameDir = Path.GetFullPath(gameDir);
        var file = new DllBaselineFile
        {
            RecordedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            GameDir = gameDir,
            Dlls = Scan(gameDir),
        };
        Save(BaselinePathForDb(dbPath), file);
    }

    private static DllBaselineFile? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var file = JsonSerializer.Deserialize<DllBaselineFile>(File.ReadAllText(path), JsonOptions);
            if (file is null) return null;
            file.Dlls ??= new();
            return file;
        }
        catch { return null; }
    }

    private static void Save(string path, DllBaselineFile file)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = full + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(file, JsonOptions), new UTF8Encoding(false));
        File.Move(tmp, full, overwrite: true);
    }

    private static List<DllVersionSnapshot> Scan(string gameDir)
    {
        var list = new List<DllVersionSnapshot>();
        if (!Directory.Exists(gameDir)) return list;
        foreach (string path in Directory.EnumerateFiles(gameDir, "*.dll", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(path);
            if (!IsTracked(name)) continue;
            try
            {
                var fi = new FileInfo(path);
                string? assemblyVersion = null;
                try { assemblyVersion = AssemblyName.GetAssemblyName(path).Version?.ToString(); }
                catch { }
                string? fileVersion = null, productVersion = null;
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(path);
                    fileVersion = string.IsNullOrWhiteSpace(vi.FileVersion) ? null : vi.FileVersion.Trim();
                    productVersion = string.IsNullOrWhiteSpace(vi.ProductVersion) ? null : vi.ProductVersion.Trim();
                }
                catch { }
                list.Add(new DllVersionSnapshot
                {
                    FileName = name,
                    Category = Category(name),
                    Assembly = Path.GetFileNameWithoutExtension(name),
                    AssemblyVersion = assemblyVersion,
                    FileVersion = fileVersion,
                    ProductVersion = productVersion,
                    Bytes = fi.Length,
                    Sha256 = Sha256File(path),
                    LastWriteTime = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                });
            }
            catch { /* unreadable file: leave it out of the current inventory */ }
        }
        list.Sort((a, b) =>
        {
            int c = CategoryRank(a.Category).CompareTo(CategoryRank(b.Category));
            return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.FileName, b.FileName);
        });
        return list;
    }

    private static bool IsTracked(string name)
        => name.Equals("Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase)
           || name.Equals("RimWorld.dll", StringComparison.OrdinalIgnoreCase)
           || name.Equals("UnityStubs.dll", StringComparison.OrdinalIgnoreCase)
           || name.Equals("RimWorldWaylith.PrepatcherCompat.dll", StringComparison.OrdinalIgnoreCase)
           || (name.StartsWith("Waylith", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
           || (name.StartsWith("Brutal", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));

    private static string Category(string name)
    {
        if (name.Equals("Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase)) return "游戏逻辑";
        if (name.StartsWith("Waylith", StringComparison.OrdinalIgnoreCase)) return "Waylith 引擎";
        if (name.StartsWith("Brutal", StringComparison.OrdinalIgnoreCase)) return "BRUTAL 引擎";
        return "宿主 / 兼容";
    }

    private static int CategoryRank(string category) => category switch
    {
        "游戏逻辑" => 0,
        "Waylith 引擎" => 1,
        "BRUTAL 引擎" => 2,
        _ => 3,
    };

    private static string? PreferredVersion(DllVersionSnapshot? s)
        => s is null ? null
            : !string.IsNullOrWhiteSpace(s.ProductVersion) ? s.ProductVersion
            : !string.IsNullOrWhiteSpace(s.FileVersion) ? s.FileVersion
            : s.AssemblyVersion;

    private static string ShortHash(string? hash)
        => string.IsNullOrWhiteSpace(hash) ? "" : (hash.Length <= 12 ? hash : hash[..12]);

    private static string DescribeChanges(DllVersionSnapshot? cur, DllVersionSnapshot? old)
    {
        if (cur is null && old is null) return "";
        if (old is null) return "基线中没有这个 DLL";
        if (cur is null) return "当前游戏目录中找不到这个 DLL";
        var parts = new List<string>();
        if (!string.Equals(cur.Sha256, old.Sha256, StringComparison.OrdinalIgnoreCase))
            parts.Add($"指纹 {ShortHash(old.Sha256)} → {ShortHash(cur.Sha256)}");
        string? oldVer = PreferredVersion(old), newVer = PreferredVersion(cur);
        if (!string.Equals(oldVer, newVer, StringComparison.Ordinal))
            parts.Add($"版本 {(string.IsNullOrWhiteSpace(oldVer) ? "?" : oldVer)} → {(string.IsNullOrWhiteSpace(newVer) ? "?" : newVer)}");
        if (!string.Equals(old.FileVersion, cur.FileVersion, StringComparison.Ordinal))
            parts.Add($"文件版本 {old.FileVersion ?? "?"} → {cur.FileVersion ?? "?"}");
        if (old.Bytes != cur.Bytes) parts.Add($"大小 {old.Bytes} → {cur.Bytes}");
        return string.Join("；", parts);
    }

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
