using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace RimcpV3.Probe;

public sealed class ModHistorySnapshot
{
    public string At { get; set; } = "";
    public string? Version { get; set; }
    public string Fingerprint { get; set; } = "";
    public string UpdateState { get; set; } = "";
    public string FormatState { get; set; } = "";
    public int XmlFiles { get; set; }
    public int CodeFiles { get; set; }
    public int ChangeCount { get; set; }
    public List<ModFileChange> Changes { get; set; } = new();
    public List<string> FormatErrors { get; set; } = new();
    public List<string> FormatWarnings { get; set; } = new();
}

public sealed class ModHistoryEntry
{
    public string SourceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? PackageId { get; set; }
    public string Kind { get; set; } = "";
    public string RootPath { get; set; } = "";
    public List<ModHistorySnapshot> Snapshots { get; set; } = new();
}

public sealed class ModHistoryFile
{
    public string Schema { get; set; } = ModHistoryStore.SchemaVersion;
    public string UpdatedAt { get; set; } = "";
    public Dictionary<string, ModHistoryEntry> Mods { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Local append-only history of observed mod versions/states. Snapshots are
/// only added when something meaningful changes (version, file fingerprint,
/// pending-update state, format state or details). This is local history, not
/// a Steam remote version feed.
/// </summary>
public static class ModHistoryStore
{
    public const string SchemaVersion = "rimcp-mods-history-1";
    private const int MaxSnapshotsPerMod = 200;
    private const int MaxStoredChanges = 200;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static ModHistoryFile Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var history = JsonSerializer.Deserialize<ModHistoryFile>(File.ReadAllText(path), JsonOptions);
                if (history is not null)
                {
                    history.Schema = SchemaVersion;
                    history.Mods ??= new(StringComparer.OrdinalIgnoreCase);
                    return history;
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"warning: could not read history {path}: {ex.Message}");
        }
        return new ModHistoryFile
        {
            Schema = SchemaVersion,
            UpdatedAt = "",
            Mods = new(StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <summary>Load, record, and atomically save. Returns true when history changed.</summary>
    public static bool Record(string path, ModsStatusReport report)
    {
        var history = Load(path);
        bool changed = Apply(history, report);
        if (changed) Save(path, history);
        return changed;
    }

    public static bool RemoveSource(string path, string sourceId)
    {
        var history = Load(path);
        if (!history.Mods.Remove(sourceId)) return false;
        history.UpdatedAt = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz");
        Save(path, history);
        return true;
    }

    public static bool Apply(ModHistoryFile history, ModsStatusReport report)
    {
        bool changed = false;
        string now = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz");
        history.Mods ??= new(StringComparer.OrdinalIgnoreCase);
        foreach (var m in report.Mods)
        {
            if (!history.Mods.TryGetValue(m.SourceId, out var entry) || entry is null)
            {
                entry = new ModHistoryEntry { SourceId = m.SourceId };
                history.Mods[m.SourceId] = entry;
                changed = true;
            }
            if (!string.Equals(entry.Name, m.Name, StringComparison.Ordinal)
                || !string.Equals(entry.PackageId, m.PackageId, StringComparison.Ordinal)
                || !string.Equals(entry.Kind, m.Kind, StringComparison.Ordinal)
                || !string.Equals(entry.RootPath, m.RootPath, StringComparison.Ordinal))
            {
                entry.Name = m.Name;
                entry.PackageId = m.PackageId;
                entry.Kind = m.Kind;
                entry.RootPath = m.RootPath;
                changed = true;
            }
            entry.Snapshots ??= new();
            var snapshot = new ModHistorySnapshot
            {
                At = now,
                Version = m.CurrentVersion ?? m.IndexedVersion,
                Fingerprint = m.Fingerprint,
                UpdateState = m.UpdateState,
                FormatState = m.FormatState,
                XmlFiles = m.XmlFilesCurrent,
                CodeFiles = m.CodeFilesCurrent,
                ChangeCount = m.Changes.Count,
                Changes = m.Changes.Take(MaxStoredChanges).ToList(),
                FormatErrors = m.FormatErrors.Take(100).ToList(),
                FormatWarnings = m.FormatWarnings.Take(100).ToList(),
            };
            if (entry.Snapshots.Count == 0 || !SameSnapshot(entry.Snapshots[^1], snapshot))
            {
                entry.Snapshots.Add(snapshot);
                if (entry.Snapshots.Count > MaxSnapshotsPerMod)
                    entry.Snapshots.RemoveRange(0, entry.Snapshots.Count - MaxSnapshotsPerMod);
                changed = true;
            }
        }
        if (changed) history.UpdatedAt = now;
        return changed;
    }

    private static bool SameSnapshot(ModHistorySnapshot a, ModHistorySnapshot b)
        => a.Fingerprint == b.Fingerprint
           && a.Version == b.Version
           && a.UpdateState == b.UpdateState
           && a.FormatState == b.FormatState
           && a.XmlFiles == b.XmlFiles
           && a.CodeFiles == b.CodeFiles
           && a.ChangeCount == b.ChangeCount
           && a.FormatErrors.SequenceEqual(b.FormatErrors)
           && a.FormatWarnings.SequenceEqual(b.FormatWarnings)
           && SameChanges(a.Changes, b.Changes);

    private static bool SameChanges(IReadOnlyList<ModFileChange> a, IReadOnlyList<ModFileChange> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Category, b[i].Category, StringComparison.Ordinal)
                || !string.Equals(a[i].Change, b[i].Change, StringComparison.Ordinal)
                || !string.Equals(a[i].Path, b[i].Path, StringComparison.Ordinal)
                || !string.Equals(a[i].Detail, b[i].Detail, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    public static void Save(string path, ModHistoryFile history)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string temp = full + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(history, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, full, overwrite: true);
    }
}
