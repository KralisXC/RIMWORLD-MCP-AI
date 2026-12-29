namespace RimcpV3.Probe;

/// <summary>Metadata for one game/mod source selected by the phase-1 probe.</summary>
public sealed class SelectedSource
{
    public required string SourceId { get; init; }
    public required string Kind { get; init; } // official | local_mod | workshop_mod | game_assembly
    public string? PackageId { get; init; }
    public required string Name { get; init; }
    public string? Version { get; init; }
    public required string RootPath { get; init; }
    public required string GameVersion { get; init; }
    public required string SelectionBasis { get; init; }
    public IReadOnlyList<string> SelectedFolders { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public string Status { get; init; } = "indexed";
    public string? DllPath { get; init; }
}

/// <summary>A row to insert into the single local catalog.</summary>
public sealed record IndexedSymbol(
    string Ref,
    string Kind,
    string SourceId,
    string Name,
    string QName,
    string Signature,
    string? File,
    int? LineStart,
    int? LineEnd,
    string? ParentRef,
    string? MetadataJson,
    string? ContentText,
    string? FtsBody);

public sealed record IndexedFile(
    string SourceId,
    string RelPath,
    string FullPath,
    string ContentHash,
    long Bytes,
    string Kind);

public sealed record SourceReport(
    string SourceId,
    string Kind,
    string? PackageId,
    string Name,
    string? Version,
    string SelectionBasis,
    IReadOnlyList<string> SelectedFolders,
    IReadOnlyList<string> Warnings,
    string Status,
    int XmlFiles,
    int IndexedXmlFiles);

public sealed record BuildReport(
    string DbPath,
    string GameVersion,
    double ElapsedSeconds,
    double PeakWorkingSetMb,
    long DbBytes,
    int SourceCount,
    int SymbolCount,
    int TypeCount,
    int MemberCount,
    int XmlDefCount,
    int XmlPatchCount,
    int EdgeCount,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<SourceReport> Sources,
    bool FtsAvailable,
    IReadOnlyDictionary<string, double>? Phases = null);

public sealed record ResolvedSource(SelectedSource Source, IReadOnlyList<string> XmlFiles);

public sealed record SymbolRecord(
    long Id,
    string Ref,
    string Kind,
    string SourceId,
    string Name,
    string QName,
    string Signature,
    string? File,
    int? LineStart,
    string? ParentRef,
    string? MetadataJson,
    string? ContentText);

public sealed record SearchHit(
    string Ref,
    string Kind,
    string Name,
    string QName,
    string Signature,
    string SourceId,
    string? File,
    int? LineStart,
    double Score);

public sealed record SourceInfoRow(
    string SourceId,
    string Kind,
    string? PackageId,
    string Name,
    string? Version,
    string RootPath,
    string GameVersion,
    string SelectionBasis,
    IReadOnlyList<string> SelectedFolders,
    IReadOnlyList<string> Warnings,
    string Status,
    int XmlFiles,
    int IndexedXmlFiles,
    string IndexedAt);

public sealed record IndexedEdge(string FromRef, string ToRef, string Kind, string? Evidence);

public sealed record GraphNeighbor(
    string Ref,
    string Kind,
    string Name,
    string QName,
    string Signature,
    string SourceId,
    string? File,
    int? LineStart,
    string EdgeKind);

public sealed record XmlSymbolRecord(
    long Id,
    string Ref,
    string SourceId,
    string Kind,
    string? File,
    int? LineStart,
    string ContentText,
    string? MetadataJson);

public sealed record EffectiveParentLink(
    string DefType,
    string Name,
    string SourceId,
    string? File,
    int? LineStart);

public sealed record EffectivePatchRecord(
    string SourceId,
    string? File,
    int? LineStart,
    string OpClass,
    string XPath,
    string TargetDef,
    string Status,
    string? Reason,
    IReadOnlyList<string> TopLevelFields);

public sealed record EffectiveIssue(
    string Kind,
    string Message,
    string? SourceId = null,
    string? File = null);

public sealed class EffectiveDefResult
{
    public string DefType { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = "not_found";
    public string? SourceId { get; set; }
    public string? File { get; set; }
    public int? LineStart { get; set; }
    public List<EffectiveParentLink> ParentChain { get; set; } = new();
    public string EffectiveXml { get; set; } = string.Empty;
    public List<EffectivePatchRecord> Patches { get; set; } = new();
    public Dictionary<string, string> TopLevelOrigin { get; set; } = new();
    public List<EffectiveIssue> Issues { get; set; } = new();
    public string Semantics { get; set; } = string.Empty;
    // Present only when a workspace config supplied the active load order.
    public string? Workspace { get; set; }
    public IReadOnlyList<string>? WorkspaceActiveMods { get; set; }
}

public sealed record LocalUpdateRecord(
    string SourceId,
    string PackageId,
    string RootPath,
    string UpdatedAt);

public sealed record RevertReport(
    string SourceId,
    string? PackageId,
    bool WasOverlaySource,
    int RemovedSymbols,
    int RemovedFiles,
    int RemovedLocalUpdates,
    int RemovedEdges);

public sealed record DeleteSourceResult(
    string SourceId,
    int RemovedMainSymbols,
    int RemovedMainFiles,
    int RemovedMainEdges,
    int RemovedBaseSymbols,
    int RemovedBaseFiles,
    int RemovedBaseEdges,
    bool RemovedFromBase);

public sealed record ModUpdateReport(
    string PackageId,
    string SourceId,
    string Name,
    string SelectionBasis,
    IReadOnlyList<string> SelectedFolders,
    int XmlFiles,
    int UnchangedFiles,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<string> DeletedFiles,
    int ParseFailures,
    int InsertedSymbols,
    int IndexedXmlFilesAfter,
    IReadOnlyList<string> Warnings,
    double ElapsedSeconds,
    double PeakWorkingSetMb,
    long DbBytes,
    IReadOnlyDictionary<string, double> Phases)
{
    public string? Workspace { get; init; }
    public IReadOnlyList<string>? WorkspaceActiveMods { get; init; }
    public string? OverlayPath { get; init; }
}

public sealed class XmlFileParseResult
{
    public List<IndexedSymbol> Symbols { get; } = new();
    public List<string> Warnings { get; } = new();
}

public sealed class ModPackage
{
    public required string PackageId { get; init; }
    public required string Name { get; init; }
    public string? Version { get; init; }
    public required string RootPath { get; init; }
    public required string Kind { get; init; } // official | local_mod | workshop_mod
    public bool IsOfficial { get; init; }
    public string? OfficialDataFolder { get; init; }
    public List<string> SupportedVersions { get; init; } = new();
}

public sealed class GameInstallation
{
    public required string GameDir { get; init; }
    public required string GameVersionFull { get; init; }
    public required string TargetVersion { get; init; }
    public required IReadOnlyList<string> ActivePackageIds { get; init; }
}
