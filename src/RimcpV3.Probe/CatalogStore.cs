using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace RimcpV3.Probe;

/// <summary>
/// Single local SQLite catalog for the probe. One schema holds sources, files,
/// C#/XML symbols (with full XML text) and the FTS5 index. There are no
/// per-shard files and no global ordinal IDs exposed outside this class.
/// </summary>
public sealed class CatalogStore : IDisposable
{
    private readonly SqliteConnection _conn;
    private SqliteConnection? _baseConn;
    private readonly bool _layered;
    public string DbPath { get; }
    public string? OverlayPath { get; }
    public bool IsLayered => _layered;
    public bool FtsAvailable { get; private set; }

    public CatalogStore(string dbPath)
    {
        DbPath = Path.GetFullPath(dbPath);
        Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
        _conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            // Do not keep pooled handles alive: apply-base replaces the DB file
            // after closing the store and must be able to remove stale WAL/SHM.
            Pooling = false,
        }.ToString());
        _conn.Open();
        Execute("PRAGMA journal_mode=WAL;");
        Execute("PRAGMA synchronous=NORMAL;");
        EnsureSchema();
    }

    /// <summary>
    /// Layered mode: an immutable base pack plus a separate writable local
    /// overlay. All writes go to the overlay (main connection). The base pack
    /// is attached read-only in practice; only SELECT statements target the
    /// attached `base` schema. Queries merge both layers through temp views
    /// and a two-pass FTS search.
    /// </summary>
    public CatalogStore(string baseDbPath, string overlayDbPath)
    {
        DbPath = Path.GetFullPath(baseDbPath);
        OverlayPath = Path.GetFullPath(overlayDbPath);
        if (!File.Exists(DbPath))
            throw new FileNotFoundException("Base catalog database not found.", DbPath);
        if (DbPath.Equals(OverlayPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Base catalog and local overlay must be different files.");
        Directory.CreateDirectory(Path.GetDirectoryName(OverlayPath)!);
        _conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = OverlayPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString());
        _conn.Open();
        _layered = true;
        Execute("PRAGMA journal_mode=WAL;");
        Execute("PRAGMA synchronous=NORMAL;");
        EnsureSchema();
        AttachBasePack();
        CreateMergedViews();
        _baseConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        _baseConn.Open();
        bool baseFts = Convert.ToInt32(Scalar("SELECT COUNT(*) FROM base.sqlite_master WHERE type='table' AND name='symbols_fts';")) > 0;
        FtsAvailable = FtsAvailable && baseFts;
    }

    private void AttachBasePack()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"ATTACH DATABASE '{DbPath.Replace("'", "''")}' AS base;";
        cmd.ExecuteNonQuery();
    }

    private void CreateMergedViews()
    {
        Execute("""
        CREATE TEMP VIEW rimcp_merged_symbols AS
        SELECT b.id,b.ref,b.kind,b.source_id,b.name,b.qname,b.signature,b.file,b.line_start,b.line_end,b.parent_ref,b.metadata,b.content_text
        FROM base.symbols b
        WHERE NOT EXISTS (SELECT 1 FROM main.overlay_sources os WHERE os.source_id=b.source_id)
          AND NOT EXISTS (SELECT 1 FROM main.symbols o WHERE o.ref=b.ref)
        UNION ALL
        SELECT o.id,o.ref,o.kind,o.source_id,o.name,o.qname,o.signature,o.file,o.line_start,o.line_end,o.parent_ref,o.metadata,o.content_text
        FROM main.symbols o;

        CREATE TEMP VIEW rimcp_merged_sources AS
        SELECT source_id,kind,package_id,name,version,root_path,game_version,selection_basis,
               selected_folders,warnings,status,xml_files,indexed_xml_files,indexed_at
        FROM main.sources
        UNION ALL
        SELECT b.source_id,b.kind,b.package_id,b.name,b.version,b.root_path,b.game_version,b.selection_basis,
               b.selected_folders,b.warnings,b.status,b.xml_files,b.indexed_xml_files,b.indexed_at
        FROM base.sources b
        WHERE NOT EXISTS (SELECT 1 FROM main.sources o WHERE o.source_id=b.source_id);

        CREATE TEMP VIEW rimcp_merged_files AS
        SELECT source_id,rel_path,full_path,content_hash,bytes,kind,indexed_at FROM main.files
        UNION ALL
        SELECT b.source_id,b.rel_path,b.full_path,b.content_hash,b.bytes,b.kind,b.indexed_at
        FROM base.files b
        WHERE NOT EXISTS (SELECT 1 FROM main.overlay_sources os WHERE os.source_id=b.source_id)
          AND NOT EXISTS (SELECT 1 FROM main.files o WHERE o.source_id=b.source_id AND o.rel_path=b.rel_path);

        CREATE TEMP VIEW rimcp_merged_edges AS
        SELECT from_ref,to_ref,kind,evidence FROM main.edges
        UNION
        SELECT b.from_ref,b.to_ref,b.kind,b.evidence FROM base.edges b;
        """);
    }

    private object? Scalar(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    public static void DeleteDatabaseFiles(string dbPath)
    {
        string full = Path.GetFullPath(dbPath);
        foreach (string p in new[] { full, full + "-wal", full + "-shm", full + "-journal" })
        {
            if (File.Exists(p)) File.Delete(p);
        }
    }

    private void EnsureSchema()
    {
        Execute("""
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS sources(
          source_id TEXT PRIMARY KEY,
          kind TEXT NOT NULL,
          package_id TEXT,
          name TEXT NOT NULL,
          version TEXT,
          root_path TEXT NOT NULL,
          game_version TEXT NOT NULL,
          selection_basis TEXT NOT NULL,
          selected_folders TEXT NOT NULL DEFAULT '[]',
          warnings TEXT NOT NULL DEFAULT '[]',
          status TEXT NOT NULL,
          xml_files INTEGER NOT NULL DEFAULT 0,
          indexed_xml_files INTEGER NOT NULL DEFAULT 0,
          indexed_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS files(
          source_id TEXT NOT NULL,
          rel_path TEXT NOT NULL,
          full_path TEXT NOT NULL,
          content_hash TEXT NOT NULL,
          bytes INTEGER NOT NULL,
          kind TEXT NOT NULL,
          indexed_at TEXT NOT NULL,
          PRIMARY KEY(source_id, rel_path)
        );
        CREATE TABLE IF NOT EXISTS local_updates(
          source_id TEXT PRIMARY KEY,
          package_id TEXT NOT NULL,
          root_path TEXT NOT NULL,
          updated_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS overlay_sources(
          source_id TEXT PRIMARY KEY,
          snapshotted_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS symbols(
          id INTEGER PRIMARY KEY,
          ref TEXT NOT NULL UNIQUE,
          kind TEXT NOT NULL,
          source_id TEXT NOT NULL,
          name TEXT NOT NULL,
          qname TEXT NOT NULL,
          signature TEXT NOT NULL,
          file TEXT,
          line_start INTEGER,
          line_end INTEGER,
          parent_ref TEXT,
          metadata TEXT,
          content_text TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_symbols_source ON symbols(source_id);
        CREATE INDEX IF NOT EXISTS idx_symbols_name ON symbols(name COLLATE NOCASE);
        CREATE INDEX IF NOT EXISTS idx_symbols_file ON symbols(source_id, file);
        CREATE TABLE IF NOT EXISTS edges(
          from_ref TEXT NOT NULL,
          to_ref TEXT NOT NULL,
          kind TEXT NOT NULL,
          evidence TEXT,
          PRIMARY KEY(from_ref, to_ref, kind)
        );
        CREATE INDEX IF NOT EXISTS idx_edges_from ON edges(from_ref, kind);
        CREATE INDEX IF NOT EXISTS idx_edges_to ON edges(to_ref, kind);
        """);
        try
        {
            Execute("CREATE VIRTUAL TABLE IF NOT EXISTS symbols_fts USING fts5(name, signature, body, tokenize='unicode61');");
            FtsAvailable = true;
        }
        catch (Exception ex)
        {
            FtsAvailable = false;
            throw new InvalidOperationException("SQLite FTS5 is not available in this build: " + ex.Message, ex);
        }
    }

    public void SetMeta(string key, string value)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    public string? GetMeta(string key)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key=$k;";
        cmd.Parameters.AddWithValue("$k", key);
        if (cmd.ExecuteScalar() is string local) return local;
        if (!_layered) return null;
        using var baseCmd = _conn.CreateCommand();
        baseCmd.CommandText = "SELECT value FROM base.meta WHERE key=$k;";
        baseCmd.Parameters.AddWithValue("$k", key);
        return baseCmd.ExecuteScalar() as string;
    }

    public List<CodeAssemblyInfo> GetCodeAssemblies()
    {
        string? json = GetMeta("code_assemblies");
        if (string.IsNullOrWhiteSpace(json)) return new List<CodeAssemblyInfo>();
        try
        {
            return JsonSerializer.Deserialize<List<CodeAssemblyInfo>>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            }) ?? new List<CodeAssemblyInfo>();
        }
        catch
        {
            return new List<CodeAssemblyInfo>();
        }
    }

    public List<string> GetCodeSearchDirectories()
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            string full = Path.GetFullPath(dir);
            if (Directory.Exists(full) && seen.Add(full)) dirs.Add(full);
        }
        Add(GetMeta("game_dir"));
        foreach (var info in GetCodeAssemblies())
            if (!string.IsNullOrWhiteSpace(info.Path)) Add(Path.GetDirectoryName(info.Path));
        return dirs;
    }

    public void UpsertSource(SelectedSource source, string status, IReadOnlyList<string> warnings,
        int xmlFiles, int indexedXmlFiles)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        INSERT INTO sources(source_id,kind,package_id,name,version,root_path,game_version,selection_basis,
                            selected_folders,warnings,status,xml_files,indexed_xml_files,indexed_at)
        VALUES($id,$kind,$pkg,$name,$version,$root,$gamever,$basis,$folders,$warnings,$status,$xml,$idx,$at)
        ON CONFLICT(source_id) DO UPDATE SET
          kind=excluded.kind, package_id=excluded.package_id, name=excluded.name, version=excluded.version,
          root_path=excluded.root_path, game_version=excluded.game_version, selection_basis=excluded.selection_basis,
          selected_folders=excluded.selected_folders, warnings=excluded.warnings, status=excluded.status,
          xml_files=excluded.xml_files, indexed_xml_files=excluded.indexed_xml_files, indexed_at=excluded.indexed_at;
        """;
        cmd.Parameters.AddWithValue("$id", source.SourceId);
        cmd.Parameters.AddWithValue("$kind", source.Kind);
        cmd.Parameters.AddWithValue("$pkg", (object?)source.PackageId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$name", source.Name);
        cmd.Parameters.AddWithValue("$version", (object?)source.Version ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$root", source.RootPath);
        cmd.Parameters.AddWithValue("$gamever", source.GameVersion);
        cmd.Parameters.AddWithValue("$basis", source.SelectionBasis);
        cmd.Parameters.AddWithValue("$folders", JsonSerializer.Serialize(source.SelectedFolders));
        cmd.Parameters.AddWithValue("$warnings", JsonSerializer.Serialize(warnings));
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$xml", xmlFiles);
        cmd.Parameters.AddWithValue("$idx", indexedXmlFiles);
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public void InsertFiles(IEnumerable<IndexedFile> files)
    {
        using var tx = _conn.BeginTransaction();
        foreach (var f in files) UpsertFileNoTx(f, tx);
        tx.Commit();
    }

    /// <summary>Remember that a source was updated locally (not from the immutable base pack).</summary>
    public void RecordLocalUpdate(string sourceId, string packageId, string rootPath)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
        INSERT INTO local_updates(source_id,package_id,root_path,updated_at)
        VALUES($sid,$pkg,$root,$at)
        ON CONFLICT(source_id) DO UPDATE SET
          package_id=excluded.package_id, root_path=excluded.root_path, updated_at=excluded.updated_at;
        """;
        cmd.Parameters.AddWithValue("$sid", sourceId);
        cmd.Parameters.AddWithValue("$pkg", packageId);
        cmd.Parameters.AddWithValue("$root", rootPath);
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public List<LocalUpdateRecord> ListLocalUpdates()
    {
        var rows = new List<LocalUpdateRecord>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT source_id,package_id,root_path,updated_at FROM local_updates ORDER BY source_id;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(new LocalUpdateRecord(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        return rows;
    }

    public void ReplaceLocalUpdates(IEnumerable<LocalUpdateRecord> rows)
    {
        using var tx = _conn.BeginTransaction();
        using (var del = _conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM local_updates;";
            del.ExecuteNonQuery();
        }
        foreach (var row in rows)
        {
            using var ins = _conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO local_updates(source_id,package_id,root_path,updated_at) VALUES($sid,$pkg,$root,$at);";
            ins.Parameters.AddWithValue("$sid", row.SourceId);
            ins.Parameters.AddWithValue("$pkg", row.PackageId);
            ins.Parameters.AddWithValue("$root", row.RootPath);
            ins.Parameters.AddWithValue("$at", row.UpdatedAt);
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private void UpsertFileNoTx(IndexedFile file, SqliteTransaction tx)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
        INSERT INTO files(source_id,rel_path,full_path,content_hash,bytes,kind,indexed_at)
        VALUES($sid,$rel,$full,$hash,$bytes,$kind,$at)
        ON CONFLICT(source_id,rel_path) DO UPDATE SET
          full_path=excluded.full_path, content_hash=excluded.content_hash, bytes=excluded.bytes, kind=excluded.kind, indexed_at=excluded.indexed_at;
        """;
        cmd.Parameters.AddWithValue("$sid", file.SourceId);
        cmd.Parameters.AddWithValue("$rel", file.RelPath);
        cmd.Parameters.AddWithValue("$full", file.FullPath);
        cmd.Parameters.AddWithValue("$hash", file.ContentHash);
        cmd.Parameters.AddWithValue("$bytes", file.Bytes);
        cmd.Parameters.AddWithValue("$kind", file.Kind);
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public void InsertSymbols(IEnumerable<IndexedSymbol> symbols)
    {
        using var tx = _conn.BeginTransaction();
        foreach (var s in symbols) InsertSymbolNoTx(s, tx);
        tx.Commit();
    }

    public void InsertEdges(IEnumerable<IndexedEdge> edges)
    {
        using var tx = _conn.BeginTransaction();
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
        INSERT OR IGNORE INTO edges(from_ref,to_ref,kind,evidence)
        VALUES($from,$to,$kind,$evidence);
        """;
        var pFrom = cmd.Parameters.Add("$from", SqliteType.Text);
        var pTo = cmd.Parameters.Add("$to", SqliteType.Text);
        var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
        var pEvidence = cmd.Parameters.Add("$evidence", SqliteType.Text);
        foreach (var e in edges)
        {
            pFrom.Value = e.FromRef;
            pTo.Value = e.ToRef;
            pKind.Value = e.Kind;
            pEvidence.Value = (object?)e.Evidence ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public int CountEdges()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = _layered ? "SELECT COUNT(*) FROM temp.rimcp_merged_edges;" : "SELECT COUNT(*) FROM edges;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>
    /// Direct static relationships only. mode: uses, used_by,
    /// inheritors_down, inheritors_up. This is not a transitive closure.
    /// </summary>
    public (List<GraphNeighbor> Results, int TotalCount) QueryGraph(string reference, string mode, int limit)
    {
        limit = Math.Clamp(limit, 1, 200);
        string neighbor;
        string where;
        switch (mode.ToLowerInvariant())
        {
            case "uses":
                where = "e.from_ref = $ref";
                neighbor = "e.to_ref";
                break;
            case "used_by":
                where = "e.to_ref = $ref";
                neighbor = "e.from_ref";
                break;
            case "inheritors_down":
                // Edges are stored derived -> base, so direct subclasses are
                // incoming edges from their derived types.
                where = "e.to_ref = $ref AND e.kind = 'inherits'";
                neighbor = "e.from_ref";
                break;
            case "inheritors_up":
                where = "e.from_ref = $ref AND e.kind = 'inherits'";
                neighbor = "e.to_ref";
                break;
            default:
                throw new ArgumentException("Unknown graph mode: " + mode);
        }

        string edgeTable = _layered ? "temp.rimcp_merged_edges" : "edges";
        string symTable = _layered ? "temp.rimcp_merged_symbols" : "symbols";
        int total;
        using (var countCmd = _conn.CreateCommand())
        {
            countCmd.CommandText = $"SELECT COUNT(*) FROM {edgeTable} e WHERE {where};";
            countCmd.Parameters.AddWithValue("$ref", reference);
            total = Convert.ToInt32(countCmd.ExecuteScalar());
        }

        var list = new List<GraphNeighbor>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"""
        SELECT n.ref, n.kind, n.name, n.qname, n.signature, n.source_id, n.file, n.line_start, e.kind
        FROM {edgeTable} e JOIN {symTable} n ON n.ref = {neighbor}
        WHERE {where}
        ORDER BY n.name, n.qname, e.kind
        LIMIT $limit;
        """;
        cmd.Parameters.AddWithValue("$ref", reference);
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new GraphNeighbor(
                r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6),
                r.IsDBNull(7) ? null : r.GetInt32(7), r.GetString(8)));
        }
        return (list, total);
    }

    private long InsertSymbolNoTx(IndexedSymbol s, SqliteTransaction tx)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
        INSERT INTO symbols(ref,kind,source_id,name,qname,signature,file,line_start,line_end,parent_ref,metadata,content_text)
        VALUES($ref,$kind,$sid,$name,$q,$sig,$file,$line,$end,$parent,$meta,$content);
        SELECT last_insert_rowid();
        """;
        cmd.Parameters.AddWithValue("$ref", s.Ref);
        cmd.Parameters.AddWithValue("$kind", s.Kind);
        cmd.Parameters.AddWithValue("$sid", s.SourceId);
        cmd.Parameters.AddWithValue("$name", s.Name);
        cmd.Parameters.AddWithValue("$q", s.QName);
        cmd.Parameters.AddWithValue("$sig", s.Signature);
        cmd.Parameters.AddWithValue("$file", (object?)s.File ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$line", (object?)s.LineStart ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$end", (object?)s.LineEnd ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$parent", (object?)s.ParentRef ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$meta", (object?)s.MetadataJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$content", (object?)s.ContentText ?? DBNull.Value);
        long id;
        try
        {
            id = Convert.ToInt64(cmd.ExecuteScalar());
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Failed inserting symbol ref='{s.Ref}' kind='{s.Kind}' source='{s.SourceId}': {ex.Message}", ex);
        }
        InsertFtsNoTx(id, s.Name, s.Signature, s.FtsBody ?? s.ContentText ?? string.Empty, tx);
        return id;
    }

    private void InsertFtsNoTx(long rowid, string name, string signature, string body, SqliteTransaction tx)
    {
        using var cmd = _conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO symbols_fts(rowid,name,signature,body) VALUES($id,$name,$sig,$body);";
        cmd.Parameters.AddWithValue("$id", rowid);
        cmd.Parameters.AddWithValue("$name", TextTokenizer.ExpandForIndex(name));
        cmd.Parameters.AddWithValue("$sig", TextTokenizer.ExpandForIndex(signature));
        cmd.Parameters.AddWithValue("$body", TextTokenizer.ExpandForIndex(body));
        cmd.ExecuteNonQuery();
    }

    public SymbolRecord? LookupSymbol(string reference)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"""
        SELECT id,ref,kind,source_id,name,qname,signature,file,line_start,parent_ref,metadata,content_text
        FROM {(_layered ? "temp.rimcp_merged_symbols" : "symbols")} WHERE ref = $ref;
        """;
        cmd.Parameters.AddWithValue("$ref", reference);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new SymbolRecord(
            r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
            r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetInt32(8),
            r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11));
    }

    /// <summary>Raw XML Def/Patch symbols in build insertion order (source load order, file order, operation order).</summary>
    public List<XmlSymbolRecord> GetXmlSymbols()
    {
        var rows = new List<XmlSymbolRecord>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"""
        SELECT id,ref,source_id,kind,file,line_start,content_text,metadata
        FROM {(_layered ? "temp.rimcp_merged_symbols" : "symbols")}
        WHERE kind IN ('XmlDef','XmlPatch') AND content_text IS NOT NULL
        ORDER BY id;
        """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            rows.Add(new XmlSymbolRecord(
                r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetInt32(5),
                r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7)));
        }
        return rows;
    }

    /// <summary>Decompile/cached full type source: fill content and update FTS body.</summary>
    public void SaveTypeSource(string typeRef, string sourceText)
    {
        if (_layered)
        {
            SaveTypeSourceLayered(typeRef, sourceText);
            return;
        }
        using var tx = _conn.BeginTransaction();
        SymbolRecord? sym = LookupSymbol(typeRef);
        if (sym is null) throw new KeyNotFoundException("Type symbol not found: " + typeRef);
        using (var del = _conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM symbols_fts WHERE rowid=$id;";
            del.Parameters.AddWithValue("$id", sym.Id);
            del.ExecuteNonQuery();
        }
        using (var upd = _conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "UPDATE symbols SET content_text=$content WHERE id=$id;";
            upd.Parameters.AddWithValue("$content", sourceText);
            upd.Parameters.AddWithValue("$id", sym.Id);
            upd.ExecuteNonQuery();
        }
        InsertFtsNoTx(sym.Id, sym.Name, sym.Signature, sourceText, tx);
        tx.Commit();
    }

    private void SaveTypeSourceLayered(string typeRef, string sourceText)
    {
        using var tx = _conn.BeginTransaction();
        long id;
        string name, signature;
        using (var q = _conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT id,name,signature FROM main.symbols WHERE ref=$ref;";
            q.Parameters.AddWithValue("$ref", typeRef);
            using var r = q.ExecuteReader();
            if (r.Read())
            {
                id = r.GetInt64(0);
                name = r.GetString(1);
                signature = r.GetString(2);
            }
            else
            {
                r.Close();
                using var b = _conn.CreateCommand();
                b.Transaction = tx;
                b.CommandText = """
                SELECT b.name,b.signature FROM base.symbols b
                WHERE b.ref=$ref AND NOT EXISTS (SELECT 1 FROM main.overlay_sources os WHERE os.source_id=b.source_id);
                """;
                b.Parameters.AddWithValue("$ref", typeRef);
                using var br = b.ExecuteReader();
                if (!br.Read()) throw new KeyNotFoundException("Type symbol not found: " + typeRef);
                name = br.GetString(0);
                signature = br.GetString(1);
                br.Close();
                using var ins = _conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                INSERT INTO main.symbols(ref,kind,source_id,name,qname,signature,file,line_start,line_end,parent_ref,metadata,content_text)
                SELECT b.ref,b.kind,b.source_id,b.name,b.qname,b.signature,b.file,b.line_start,b.line_end,b.parent_ref,b.metadata,$content
                FROM base.symbols b
                WHERE b.ref=$ref AND NOT EXISTS (SELECT 1 FROM main.overlay_sources os WHERE os.source_id=b.source_id);
                SELECT last_insert_rowid();
                """;
                ins.Parameters.AddWithValue("$ref", typeRef);
                ins.Parameters.AddWithValue("$content", sourceText);
                id = Convert.ToInt64(ins.ExecuteScalar());
            }
        }
        using (var del = _conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM main.symbols_fts WHERE rowid=$id;";
            del.Parameters.AddWithValue("$id", id);
            del.ExecuteNonQuery();
        }
        using (var upd = _conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "UPDATE main.symbols SET content_text=$content WHERE id=$id;";
            upd.Parameters.AddWithValue("$content", sourceText);
            upd.Parameters.AddWithValue("$id", id);
            upd.ExecuteNonQuery();
        }
        InsertFtsNoTx(id, name, signature, sourceText, tx);
        tx.Commit();
    }

    /// <summary>
    /// Bulk warm-up of full type sources from an exported dnSpy tree. Type refs
    /// are matched semantically by their full type name (including `arity` for
    /// generics), not by file name. Overwrites are optional so an existing
    /// on-demand decompiler cache can be kept.
    /// </summary>
    public (int TotalTypes, List<string> NeedHydration) GetGameTypeHydrationTargets(bool overwrite)
        => GetTypeHydrationTargets("game.assembly-csharp", overwrite);

    public (int TotalTypes, List<string> NeedHydration) GetTypeHydrationTargets(string sourceId, bool overwrite,
        string? assemblyName = null)
    {
        string table = _layered ? "temp.rimcp_merged_symbols" : "symbols";
        var need = new List<string>();
        int total = 0;
        using var cmd = _conn.CreateCommand();
        string assemblyFilter = string.IsNullOrWhiteSpace(assemblyName) ? string.Empty : " AND ref LIKE $refPrefix";
        cmd.CommandText = $"""
        SELECT ref, CASE WHEN content_text IS NOT NULL AND length(content_text)>0 THEN 1 ELSE 0 END AS has_content
        FROM {table}
        WHERE parent_ref IS NULL
          AND source_id = $sid
          AND kind IN ('CsClass','CsStruct','CsInterface','CsEnum')
          {assemblyFilter}
        ORDER BY id;
        """;
        cmd.Parameters.AddWithValue("$sid", sourceId);
        if (!string.IsNullOrWhiteSpace(assemblyName))
            cmd.Parameters.AddWithValue("$refPrefix", $"cs:{assemblyName}!%");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            total++;
            if (!overwrite && r.GetInt32(1) != 0) continue;
            string reference = r.GetString(0);
            int bang = reference.IndexOf('!');
            need.Add(bang >= 0 ? reference[(bang + 1)..] : reference);
        }
        return (total, need);
    }

    public (int Hydrated, int SkippedExisting, List<string> MissingFullNames) HydrateTypes(
        IReadOnlyDictionary<string, string> sourceByFullName, bool overwrite)
    {
        if (_layered)
            return HydrateTypesLayered(sourceByFullName, overwrite);
        var types = new Dictionary<string, (long Id, string Name, string Signature, string? Content)>(StringComparer.Ordinal);
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = """
            SELECT id,ref,name,signature,content_text FROM symbols
            WHERE parent_ref IS NULL AND kind IN ('CsClass','CsStruct','CsInterface','CsEnum');
            """;
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                string reference = r.GetString(1);
                int bang = reference.IndexOf('!');
                string fullName = bang >= 0 ? reference[(bang + 1)..] : reference;
                types[fullName] = (r.GetInt64(0), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4));
            }
        }

        int hydrated = 0, skipped = 0;
        var missing = new List<string>();
        using var tx = _conn.BeginTransaction();
        using var delFts = _conn.CreateCommand();
        delFts.Transaction = tx;
        delFts.CommandText = "DELETE FROM symbols_fts WHERE rowid=$id;";
        var delParam = delFts.Parameters.Add("$id", SqliteType.Integer);
        delFts.Prepare();
        using var upd = _conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE symbols SET content_text=$content WHERE id=$id;";
        var updContent = upd.Parameters.Add("$content", SqliteType.Text);
        var updId = upd.Parameters.Add("$id", SqliteType.Integer);
        upd.Prepare();

        foreach (var kv in sourceByFullName)
        {
            if (!types.TryGetValue(kv.Key, out var t))
            {
                missing.Add(kv.Key);
                continue;
            }
            if (!overwrite && !string.IsNullOrEmpty(t.Content))
            {
                skipped++;
                continue;
            }
            delParam.Value = t.Id;
            delFts.ExecuteNonQuery();
            updContent.Value = kv.Value;
            updId.Value = t.Id;
            upd.ExecuteNonQuery();
            InsertFtsNoTx(t.Id, t.Name, t.Signature, kv.Value, tx);
            hydrated++;
        }
        tx.Commit();
        return (hydrated, skipped, missing);
    }

    private (int Hydrated, int SkippedExisting, List<string> MissingFullNames) HydrateTypesLayered(
        IReadOnlyDictionary<string, string> sourceByFullName, bool overwrite)
    {
        var overlayTypes = new Dictionary<string, (long Id, string Name, string Signature, bool HasContent)>(StringComparer.Ordinal);
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = """
            SELECT id,ref,name,signature,
                   CASE WHEN content_text IS NOT NULL AND length(content_text)>0 THEN 1 ELSE 0 END
            FROM main.symbols
            WHERE parent_ref IS NULL AND kind IN ('CsClass','CsStruct','CsInterface','CsEnum');
            """;
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                string reference = r.GetString(1);
                int bang = reference.IndexOf('!');
                string fullName = bang >= 0 ? reference[(bang + 1)..] : reference;
                overlayTypes[fullName] = (r.GetInt64(0), r.GetString(2), r.GetString(3), r.GetInt32(4) != 0);
            }
        }

        var baseTypes = new Dictionary<string, (string Ref, string Name, string Signature, bool HasContent)>(StringComparer.Ordinal);
        using (var sel = _conn.CreateCommand())
        {
            sel.CommandText = """
            SELECT b.ref,b.name,b.signature,
                   CASE WHEN b.content_text IS NOT NULL AND length(b.content_text)>0 THEN 1 ELSE 0 END
            FROM base.symbols b
            WHERE b.parent_ref IS NULL AND b.kind IN ('CsClass','CsStruct','CsInterface','CsEnum')
              AND NOT EXISTS (SELECT 1 FROM main.overlay_sources os WHERE os.source_id=b.source_id)
              AND NOT EXISTS (SELECT 1 FROM main.symbols o WHERE o.ref=b.ref);
            """;
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                string reference = r.GetString(0);
                int bang = reference.IndexOf('!');
                string fullName = bang >= 0 ? reference[(bang + 1)..] : reference;
                baseTypes[fullName] = (reference, r.GetString(1), r.GetString(2), r.GetInt32(3) != 0);
            }
        }

        int hydrated = 0, skipped = 0;
        var missing = new List<string>();
        using var tx = _conn.BeginTransaction();
        using var delFts = _conn.CreateCommand();
        delFts.Transaction = tx;
        delFts.CommandText = "DELETE FROM main.symbols_fts WHERE rowid=$id;";
        var delParam = delFts.Parameters.Add("$id", SqliteType.Integer);
        delFts.Prepare();
        using var upd = _conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE main.symbols SET content_text=$content WHERE id=$id;";
        var updContent = upd.Parameters.Add("$content", SqliteType.Text);
        var updId = upd.Parameters.Add("$id", SqliteType.Integer);
        upd.Prepare();
        using var insBase = _conn.CreateCommand();
        insBase.Transaction = tx;
        insBase.CommandText = """
        INSERT INTO main.symbols(ref,kind,source_id,name,qname,signature,file,line_start,line_end,parent_ref,metadata,content_text)
        SELECT b.ref,b.kind,b.source_id,b.name,b.qname,b.signature,b.file,b.line_start,b.line_end,b.parent_ref,b.metadata,$content
        FROM base.symbols b WHERE b.ref=$ref;
        SELECT last_insert_rowid();
        """;
        var insContent = insBase.Parameters.Add("$content", SqliteType.Text);
        var insRef = insBase.Parameters.Add("$ref", SqliteType.Text);
        insBase.Prepare();

        foreach (var kv in sourceByFullName)
        {
            if (overlayTypes.TryGetValue(kv.Key, out var o))
            {
                if (!overwrite && o.HasContent) { skipped++; continue; }
                delParam.Value = o.Id;
                delFts.ExecuteNonQuery();
                updContent.Value = kv.Value;
                updId.Value = o.Id;
                upd.ExecuteNonQuery();
                InsertFtsNoTx(o.Id, o.Name, o.Signature, kv.Value, tx);
                hydrated++;
            }
            else if (baseTypes.TryGetValue(kv.Key, out var b))
            {
                if (!overwrite && b.HasContent) { skipped++; continue; }
                insContent.Value = kv.Value;
                insRef.Value = b.Ref;
                long id = Convert.ToInt64(insBase.ExecuteScalar());
                InsertFtsNoTx(id, b.Name, b.Signature, kv.Value, tx);
                hydrated++;
            }
            else
            {
                missing.Add(kv.Key);
            }
        }
        tx.Commit();
        return (hydrated, skipped, missing);
    }

    public Dictionary<string, string> GetFileHashes(string sourceId)
    {
        if (_layered && !IsOverlaySource(sourceId))
            return ReadFileHashes("base.files", sourceId);
        return ReadFileHashes("files", sourceId);
    }

    private Dictionary<string, string> ReadFileHashes(string table, string sourceId)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT rel_path,content_hash FROM {table} WHERE source_id=$sid AND kind='xml';";
        cmd.Parameters.AddWithValue("$sid", sourceId);
        using var r = cmd.ExecuteReader();
        while (r.Read()) map[r.GetString(0)] = r.GetString(1);
        return map;
    }

    public List<ModFileRow> GetFiles(string sourceId)
    {
        string table = _layered ? "temp.rimcp_merged_files" : "files";
        var list = new List<ModFileRow>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = $"SELECT rel_path,content_hash,kind,full_path,bytes FROM {table} WHERE source_id=$sid ORDER BY rel_path;";
        cmd.Parameters.AddWithValue("$sid", sourceId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new ModFileRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4)));
        return list;
    }

    public void ApplyFileChanges(string sourceId, IReadOnlyList<string> deletedRelPaths,
        IReadOnlyList<IndexedFile> upsertFiles, IReadOnlyList<IndexedSymbol> symbols)
    {
        if (_layered) EnsureOverlaySourceSnapshot(sourceId);
        using var tx = _conn.BeginTransaction();
        foreach (string rel in deletedRelPaths) DeleteFileNoTx(sourceId, rel, tx);
        var byFile = symbols.Where(s => s.File is not null)
            .GroupBy(s => s.File!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var file in upsertFiles)
        {
            DeleteFileNoTx(sourceId, file.RelPath, tx);
            UpsertFileNoTx(file, tx);
            if (byFile.TryGetValue(file.RelPath, out var list))
                foreach (var s in list) InsertSymbolNoTx(s, tx);
            else
            {
                // Valid empty XML file: file row changes but no symbols remain.
            }
        }
        tx.Commit();
    }

    private void DeleteFileNoTx(string sourceId, string relPath, SqliteTransaction tx)
    {
        using (var delFts = _conn.CreateCommand())
        {
            delFts.Transaction = tx;
            delFts.CommandText = """
            DELETE FROM symbols_fts WHERE rowid IN
              (SELECT id FROM symbols WHERE source_id=$sid AND file=$file);
            """;
            delFts.Parameters.AddWithValue("$sid", sourceId);
            delFts.Parameters.AddWithValue("$file", relPath);
            delFts.ExecuteNonQuery();
        }
        using (var delSym = _conn.CreateCommand())
        {
            delSym.Transaction = tx;
            delSym.CommandText = "DELETE FROM symbols WHERE source_id=$sid AND file=$file;";
            delSym.Parameters.AddWithValue("$sid", sourceId);
            delSym.Parameters.AddWithValue("$file", relPath);
            delSym.ExecuteNonQuery();
        }
        using (var delFile = _conn.CreateCommand())
        {
            delFile.Transaction = tx;
            delFile.CommandText = "DELETE FROM files WHERE source_id=$sid AND rel_path=$file;";
            delFile.Parameters.AddWithValue("$sid", sourceId);
            delFile.Parameters.AddWithValue("$file", relPath);
            delFile.ExecuteNonQuery();
        }
    }

    private bool IsOverlaySource(string sourceId)
    {
        if (!_layered) return true;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM main.overlay_sources WHERE source_id=$sid LIMIT 1;";
        cmd.Parameters.AddWithValue("$sid", sourceId);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>
    /// On the first local update of a source, copy that source's complete base
    /// snapshot (source row, file rows, XML symbols and their FTS rows) into
    /// the overlay. From then on the source is served exclusively from the
    /// overlay, so deleted files/symbols disappear cleanly without touching
    /// the base pack. Other sources remain in the base untouched.
    /// </summary>
    private void EnsureOverlaySourceSnapshot(string sourceId)
    {
        if (!_layered || IsOverlaySource(sourceId)) return;
        using var tx = _conn.BeginTransaction();
        using (var check = _conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT COUNT(*) FROM base.sources WHERE source_id=$sid;";
            check.Parameters.AddWithValue("$sid", sourceId);
            if (Convert.ToInt32(check.ExecuteScalar()) == 0)
                throw new InvalidOperationException($"Source '{sourceId}' was not found in the base catalog; cannot create a local overlay snapshot.");
        }
        foreach (string copy in new[]
        {
            """
            INSERT OR REPLACE INTO main.sources(source_id,kind,package_id,name,version,root_path,game_version,selection_basis,
                selected_folders,warnings,status,xml_files,indexed_xml_files,indexed_at)
            SELECT source_id,kind,package_id,name,version,root_path,game_version,selection_basis,
                selected_folders,warnings,status,xml_files,indexed_xml_files,indexed_at
            FROM base.sources WHERE source_id=$sid;
            """,
            """
            INSERT OR REPLACE INTO main.files(source_id,rel_path,full_path,content_hash,bytes,kind,indexed_at)
            SELECT source_id,rel_path,full_path,content_hash,bytes,kind,indexed_at
            FROM base.files WHERE source_id=$sid;
            """,
        })
        {
            using var cmd = _conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = copy;
            cmd.Parameters.AddWithValue("$sid", sourceId);
            cmd.ExecuteNonQuery();
        }

        var copied = new List<IndexedSymbol>();
        using (var sel = _conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = """
            SELECT ref,kind,source_id,name,qname,signature,file,line_start,line_end,parent_ref,metadata,content_text
            FROM base.symbols WHERE source_id=$sid ORDER BY id;
            """;
            sel.Parameters.AddWithValue("$sid", sourceId);
            using var r = sel.ExecuteReader();
            while (r.Read())
            {
                copied.Add(new IndexedSymbol(
                    r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                    r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetInt32(7),
                    r.IsDBNull(8) ? null : r.GetInt32(8), r.IsDBNull(9) ? null : r.GetString(9),
                    r.IsDBNull(10) ? null : r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11),
                    r.IsDBNull(11) ? null : r.GetString(11)));
            }
        }
        foreach (var s in copied) InsertSymbolNoTx(s, tx);
        using (var mark = _conn.CreateCommand())
        {
            mark.Transaction = tx;
            mark.CommandText = "INSERT OR REPLACE INTO main.overlay_sources(source_id,snapshotted_at) VALUES($sid,$at);";
            mark.Parameters.AddWithValue("$sid", sourceId);
            mark.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            mark.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<SearchHit> Search(string query, int limit, string? kindFilter, string? sourceFilter,
        IReadOnlyCollection<string>? allowedSources = null)
    {
        limit = Math.Clamp(limit, 1, 100);
        if (!_layered)
            return SearchIn(_conn, query, limit, kindFilter, sourceFilter, allowedSources);

        // Two-pass search: the immutable base and the local overlay each query
        // their own FTS index. Base hits are excluded where the overlay replaces
        // the whole source or the exact symbol ref; overlay hits win.
        int wide = Math.Max(limit * 3, 80);
        var fullSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overlayRefs = new HashSet<string>(StringComparer.Ordinal);
        using (var ls = _conn.CreateCommand())
        {
            ls.CommandText = "SELECT source_id FROM main.overlay_sources;";
            using var r = ls.ExecuteReader();
            while (r.Read()) fullSources.Add(r.GetString(0));
        }
        using (var lr = _conn.CreateCommand())
        {
            lr.CommandText = "SELECT ref FROM main.symbols;";
            using var r = lr.ExecuteReader();
            while (r.Read()) overlayRefs.Add(r.GetString(0));
        }
        var baseHits = SearchIn(_baseConn!, query, wide, kindFilter, sourceFilter, allowedSources)
            .Where(h => !fullSources.Contains(h.SourceId) && !overlayRefs.Contains(h.Ref)).ToList();
        // BM25 over the tiny local overlay corpus is not comparable to BM25
        // over the full base corpus (a term present in every overlay document
        // gets near-zero IDF). Offset overlay scores so local updates remain
        // visible instead of being buried under generic base hits; exact-name
        // and body-channel boosts are still applied on top.
        const double overlayScoreOffset = 25.0;
        var overlayHits = SearchIn(_conn, query, wide, kindFilter, sourceFilter, allowedSources)
            .Select(h => h with { Score = Math.Round(h.Score + overlayScoreOffset, 4) }).ToList();
        var merged = new Dictionary<string, SearchHit>(StringComparer.Ordinal);
        foreach (var h in baseHits) merged[h.Ref] = h;
        foreach (var h in overlayHits) merged[h.Ref] = h;
        return merged.Values.OrderByDescending(h => h.Score).ThenBy(h => h.Signature.Length).Take(limit).ToList();
    }

    private List<SearchHit> SearchIn(SqliteConnection conn, string query, int limit,
        string? kindFilter, string? sourceFilter, IReadOnlyCollection<string>? allowedSources)
    {
        var tokens = TextTokenizer.QueryTokens(query);
        if (tokens.Count == 0) return new List<SearchHit>();
        string match = TextTokenizer.BuildMatchExpression(tokens);
        string kindSql = KindSql(kindFilter, out string? exactKind);
        string sourceSql = string.Empty;
        var sourceParams = new List<KeyValuePair<string, string>>();
        if (!string.IsNullOrWhiteSpace(sourceFilter))
        {
            // An explicit source filter is an intentional override: the caller
            // may inspect a source that is not enabled in its workspace.
            sourceSql = " AND s.source_id = $source";
            sourceParams.Add(new("$source", sourceFilter));
        }
        else if (allowedSources is not null)
        {
            var allowed = allowedSources.Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (allowed.Count == 0) return new List<SearchHit>();
            var names = new List<string>(allowed.Count);
            for (int i = 0; i < allowed.Count; i++)
            {
                string p = "$ws" + i;
                names.Add(p);
                sourceParams.Add(new(p, allowed[i]));
            }
            sourceSql = " AND s.source_id IN (" + string.Join(",", names) + ")";
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
        SELECT s.id, s.ref, s.kind, s.name, s.qname, s.signature, s.source_id, s.file, s.line_start,
               bm25(symbols_fts, 8.0, 4.0, 1.0) AS rank
        FROM symbols_fts JOIN symbols s ON s.id = symbols_fts.rowid
        WHERE symbols_fts MATCH $match {kindSql} {sourceSql}
        ORDER BY rank ASC
        LIMIT $candidates;
        """;
        cmd.Parameters.AddWithValue("$match", match);
        cmd.Parameters.AddWithValue("$candidates", Math.Max(limit * 5, 60));
        if (exactKind is not null) cmd.Parameters.AddWithValue("$kind", exactKind);
        foreach (var p in sourceParams) cmd.Parameters.AddWithValue(p.Key, p.Value);
        var hits = new List<SearchHit>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string name = r.GetString(3);
            string sig = r.GetString(5);
            double rank = r.GetDouble(9);
            double score = -rank;
            if (name.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase)) score += 100.0;
            else if (name.StartsWith(query.Trim(), StringComparison.OrdinalIgnoreCase)) score += 20.0;
            if (sig.StartsWith(query.Trim(), StringComparison.OrdinalIgnoreCase)) score += 3.0;
            hits.Add(new SearchHit(
                r.GetString(1), r.GetString(2), name, r.GetString(4), sig, r.GetString(6),
                r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetInt32(8), Math.Round(score, 4)));
        }
        r.Dispose();

        // Body channel: only hydrated/cached type rows have full source in
        // their FTS body. Require all expanded code terms to match and rank
        // these type hits separately, otherwise a huge type body loses to many
        // short field/name matches in the normal OR search.
        string? kf = kindFilter?.Trim().ToLowerInvariant();
        bool allowBody = string.IsNullOrEmpty(kf) || kf is "all" or "csharp" or "type";
        if (allowBody)
        {
            var bodyTokens = TextTokenizer.BodyQueryTokens(query);
            if (bodyTokens.Count > 0)
            {
                string bodyExpr = "body : (" + TextTokenizer.BuildAndExpression(bodyTokens) + ")";
                using var bodyCmd = conn.CreateCommand();
                bodyCmd.CommandText = $"""
                SELECT s.id, s.ref, s.kind, s.name, s.qname, s.signature, s.source_id, s.file, s.line_start,
                       bm25(symbols_fts, 8.0, 4.0, 1.0) AS rank
                FROM symbols_fts JOIN symbols s ON s.id = symbols_fts.rowid
                WHERE symbols_fts MATCH $match
                  AND s.kind IN ('CsClass','CsStruct','CsInterface','CsEnum')
                  {sourceSql}
                ORDER BY rank ASC
                LIMIT $limit;
                """;
                bodyCmd.Parameters.AddWithValue("$match", bodyExpr);
                bodyCmd.Parameters.AddWithValue("$limit", limit);
                foreach (var p in sourceParams) bodyCmd.Parameters.AddWithValue(p.Key, p.Value);
                using var br = bodyCmd.ExecuteReader();
                while (br.Read())
                {
                    string bodyRef = br.GetString(1);
                    double bodyScore = 50.0 + (-br.GetDouble(9));
                    int existingIdx = hits.FindIndex(h => h.Ref == bodyRef);
                    if (existingIdx >= 0)
                    {
                        if (hits[existingIdx].Score < bodyScore)
                            hits[existingIdx] = hits[existingIdx] with { Score = Math.Round(bodyScore, 4) };
                    }
                    else
                    {
                        hits.Add(new SearchHit(
                            bodyRef, br.GetString(2), br.GetString(3), br.GetString(4), br.GetString(5), br.GetString(6),
                            br.IsDBNull(7) ? null : br.GetString(7), br.IsDBNull(8) ? null : br.GetInt32(8), Math.Round(bodyScore, 4)));
                    }
                }
            }
        }
        return hits.OrderByDescending(h => h.Score).ThenBy(h => h.Signature.Length).Take(limit).ToList();
    }

    private static string KindSql(string? kindFilter, out string? exactKind)
    {
        exactKind = null;
        if (string.IsNullOrWhiteSpace(kindFilter) || kindFilter.Equals("all", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        string k = kindFilter.Trim();
        switch (k.ToLowerInvariant())
        {
            case "csharp": return " AND s.kind LIKE 'Cs%'";
            case "xml": return " AND s.kind LIKE 'Xml%'";
            case "type": return " AND s.kind IN ('CsClass','CsStruct','CsInterface','CsEnum')";
            case "field": exactKind = "CsField"; break;
            case "property": exactKind = "CsProperty"; break;
            case "method": exactKind = "CsMethod"; break;
            case "event": exactKind = "CsEvent"; break;
            case "def": exactKind = "XmlDef"; break;
            case "patch": exactKind = "XmlPatch"; break;
            default: exactKind = k; break;
        }
        return " AND s.kind = $kind";
    }

    public int CountSymbols(string? kindPrefix = null)
    {
        string table = _layered ? "temp.rimcp_merged_symbols" : "symbols";
        using var cmd = _conn.CreateCommand();
        if (kindPrefix is null)
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM {table};";
        }
        else
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM {table} WHERE kind LIKE $k;";
            cmd.Parameters.AddWithValue("$k", kindPrefix + "%");
        }
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public int CountSources()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = _layered ? "SELECT COUNT(*) FROM temp.rimcp_merged_sources;" : "SELECT COUNT(*) FROM sources;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public int CountFiles()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = _layered ? "SELECT COUNT(*) FROM temp.rimcp_merged_files;" : "SELECT COUNT(*) FROM files;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public long DatabaseBytes()
    {
        long total = 0;
        foreach (string p in new[] { DbPath, DbPath + "-wal", DbPath + "-shm" })
            if (File.Exists(p)) total += new FileInfo(p).Length;
        if (_layered && !string.IsNullOrWhiteSpace(OverlayPath))
        {
            foreach (string p in new[] { OverlayPath, OverlayPath + "-wal", OverlayPath + "-shm" })
                if (File.Exists(p)) total += new FileInfo(p).Length;
        }
        return total;
    }

    public List<string> ListOverlaySources()
    {
        if (!_layered) return new List<string>();
        var list = new List<string>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT source_id FROM main.overlay_sources ORDER BY source_id;";
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    /// <summary>
    /// Remove the local overlay for one source so queries fall back to the
    /// immutable base version. Does not touch the base pack file.
    /// </summary>
    public RevertReport RevertSource(string sourceId)
    {
        if (!_layered)
            throw new InvalidOperationException("Reverting a local update requires layered mode (--overlay).");
        using var tx = _conn.BeginTransaction();
        string? packageId = null;
        using (var pkgCmd = _conn.CreateCommand())
        {
            pkgCmd.Transaction = tx;
            pkgCmd.CommandText = "SELECT package_id FROM main.sources WHERE source_id=$sid;";
            pkgCmd.Parameters.AddWithValue("$sid", sourceId);
            packageId = pkgCmd.ExecuteScalar() as string;
        }
        bool wasOverlay = false;
        using (var ov = _conn.CreateCommand())
        {
            ov.Transaction = tx;
            ov.CommandText = "SELECT COUNT(*) FROM main.overlay_sources WHERE source_id=$sid;";
            ov.Parameters.AddWithValue("$sid", sourceId);
            wasOverlay = Convert.ToInt32(ov.ExecuteScalar()) > 0;
        }
        var refs = new List<string>();
        using (var selRefs = _conn.CreateCommand())
        {
            selRefs.Transaction = tx;
            selRefs.CommandText = "SELECT ref FROM main.symbols WHERE source_id=$sid;";
            selRefs.Parameters.AddWithValue("$sid", sourceId);
            using var r = selRefs.ExecuteReader();
            while (r.Read()) refs.Add(r.GetString(0));
        }
        int removedEdges = 0;
        using (var delEdges = _conn.CreateCommand())
        {
            delEdges.Transaction = tx;
            delEdges.CommandText = "DELETE FROM main.edges WHERE from_ref=$ref OR to_ref=$ref;";
            var p = delEdges.Parameters.Add("$ref", SqliteType.Text);
            delEdges.Prepare();
            foreach (string reference in refs)
            {
                p.Value = reference;
                removedEdges += delEdges.ExecuteNonQuery();
            }
        }
        int symbols, files, updates;
        using (var delFts = _conn.CreateCommand())
        {
            delFts.Transaction = tx;
            delFts.CommandText = "DELETE FROM main.symbols_fts WHERE rowid IN (SELECT id FROM main.symbols WHERE source_id=$sid);";
            delFts.Parameters.AddWithValue("$sid", sourceId);
            delFts.ExecuteNonQuery();
        }
        using (var delSym = _conn.CreateCommand())
        {
            delSym.Transaction = tx;
            delSym.CommandText = "DELETE FROM main.symbols WHERE source_id=$sid;";
            delSym.Parameters.AddWithValue("$sid", sourceId);
            symbols = delSym.ExecuteNonQuery();
        }
        using (var delFiles = _conn.CreateCommand())
        {
            delFiles.Transaction = tx;
            delFiles.CommandText = "DELETE FROM main.files WHERE source_id=$sid;";
            delFiles.Parameters.AddWithValue("$sid", sourceId);
            files = delFiles.ExecuteNonQuery();
        }
        using (var delSrc = _conn.CreateCommand())
        {
            delSrc.Transaction = tx;
            delSrc.CommandText = "DELETE FROM main.sources WHERE source_id=$sid;";
            delSrc.Parameters.AddWithValue("$sid", sourceId);
            delSrc.ExecuteNonQuery();
        }
        using (var delUpd = _conn.CreateCommand())
        {
            delUpd.Transaction = tx;
            delUpd.CommandText = "DELETE FROM main.local_updates WHERE source_id=$sid;";
            delUpd.Parameters.AddWithValue("$sid", sourceId);
            updates = delUpd.ExecuteNonQuery();
        }
        using (var delOv = _conn.CreateCommand())
        {
            delOv.Transaction = tx;
            delOv.CommandText = "DELETE FROM main.overlay_sources WHERE source_id=$sid;";
            delOv.Parameters.AddWithValue("$sid", sourceId);
            delOv.ExecuteNonQuery();
        }
        tx.Commit();
        return new RevertReport(sourceId, packageId, wasOverlay, symbols, files, updates, removedEdges);
    }

    /// <summary>
    /// Fully replace one source (XML + code symbols/files/edges) inside the
    /// working catalog. Layered mode writes a complete overlay replacement so
    /// the base pack stays untouched; single-file mode updates in place.
    /// This is a manual, whole-source rebuild, not an XML delta patch.
    /// </summary>
    public void ReplaceSourceFull(SelectedSource source, string status, IReadOnlyList<string> warnings,
        int xmlFiles, int indexedXmlFiles, IReadOnlyList<IndexedFile> files,
        IReadOnlyList<IndexedSymbol> symbols, IReadOnlyList<IndexedEdge> edges,
        IReadOnlyDictionary<string, string>? metaUpdates = null)
    {
        string sourceId = source.SourceId;
        using var tx = _conn.BeginTransaction();

        var oldRefs = new List<string>();
        using (var sel = _conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT ref FROM main.symbols WHERE source_id=$sid;";
            sel.Parameters.AddWithValue("$sid", sourceId);
            using var r = sel.ExecuteReader();
            while (r.Read()) oldRefs.Add(r.GetString(0));
        }
        using (var delEdge = _conn.CreateCommand())
        {
            delEdge.Transaction = tx;
            delEdge.CommandText = "DELETE FROM main.edges WHERE from_ref=$ref OR to_ref=$ref;";
            var p = delEdge.Parameters.Add("$ref", SqliteType.Text);
            delEdge.Prepare();
            foreach (string reference in oldRefs)
            {
                p.Value = reference;
                delEdge.ExecuteNonQuery();
            }
        }
        foreach (string sql in new[]
        {
            "DELETE FROM main.symbols_fts WHERE rowid IN (SELECT id FROM main.symbols WHERE source_id=$sid);",
            "DELETE FROM main.symbols WHERE source_id=$sid;",
            "DELETE FROM main.files WHERE source_id=$sid;",
            "DELETE FROM main.sources WHERE source_id=$sid;",
            "DELETE FROM main.local_updates WHERE source_id=$sid;",
            "DELETE FROM main.overlay_sources WHERE source_id=$sid;",
        })
        {
            using var del = _conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = sql;
            del.Parameters.AddWithValue("$sid", sourceId);
            del.ExecuteNonQuery();
        }
        if (_layered)
        {
            using var mark = _conn.CreateCommand();
            mark.Transaction = tx;
            mark.CommandText = "INSERT OR REPLACE INTO main.overlay_sources(source_id,snapshotted_at) VALUES($sid,$at);";
            mark.Parameters.AddWithValue("$sid", sourceId);
            mark.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            mark.ExecuteNonQuery();
        }
        using (var ins = _conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
            INSERT INTO main.sources(source_id,kind,package_id,name,version,root_path,game_version,selection_basis,
                selected_folders,warnings,status,xml_files,indexed_xml_files,indexed_at)
            VALUES($id,$kind,$pkg,$name,$version,$root,$gamever,$basis,$folders,$warnings,$status,$xml,$idx,$at);
            """;
            ins.Parameters.AddWithValue("$id", source.SourceId);
            ins.Parameters.AddWithValue("$kind", source.Kind);
            ins.Parameters.AddWithValue("$pkg", (object?)source.PackageId ?? DBNull.Value);
            ins.Parameters.AddWithValue("$name", source.Name);
            ins.Parameters.AddWithValue("$version", (object?)source.Version ?? DBNull.Value);
            ins.Parameters.AddWithValue("$root", source.RootPath);
            ins.Parameters.AddWithValue("$gamever", source.GameVersion);
            ins.Parameters.AddWithValue("$basis", source.SelectionBasis);
            ins.Parameters.AddWithValue("$folders", JsonSerializer.Serialize(source.SelectedFolders));
            ins.Parameters.AddWithValue("$warnings", JsonSerializer.Serialize(warnings));
            ins.Parameters.AddWithValue("$status", status);
            ins.Parameters.AddWithValue("$xml", xmlFiles);
            ins.Parameters.AddWithValue("$idx", indexedXmlFiles);
            ins.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            ins.ExecuteNonQuery();
        }
        foreach (var file in files) UpsertFileNoTx(file, tx);
        foreach (var symbol in symbols) InsertSymbolNoTx(symbol, tx);
        using (var insEdge = _conn.CreateCommand())
        {
            insEdge.Transaction = tx;
            insEdge.CommandText = "INSERT OR IGNORE INTO main.edges(from_ref,to_ref,kind,evidence) VALUES($from,$to,$kind,$evidence);";
            var pFrom = insEdge.Parameters.Add("$from", SqliteType.Text);
            var pTo = insEdge.Parameters.Add("$to", SqliteType.Text);
            var pKind = insEdge.Parameters.Add("$kind", SqliteType.Text);
            var pEvidence = insEdge.Parameters.Add("$evidence", SqliteType.Text);
            foreach (var e in edges)
            {
                pFrom.Value = e.FromRef;
                pTo.Value = e.ToRef;
                pKind.Value = e.Kind;
                pEvidence.Value = (object?)e.Evidence ?? DBNull.Value;
                insEdge.ExecuteNonQuery();
            }
        }
        using (var insUpdate = _conn.CreateCommand())
        {
            insUpdate.Transaction = tx;
            insUpdate.CommandText = """
            INSERT INTO main.local_updates(source_id,package_id,root_path,updated_at)
            VALUES($sid,$pkg,$root,$at)
            ON CONFLICT(source_id) DO UPDATE SET package_id=excluded.package_id,root_path=excluded.root_path,updated_at=excluded.updated_at;
            """;
            insUpdate.Parameters.AddWithValue("$sid", sourceId);
            insUpdate.Parameters.AddWithValue("$pkg", source.PackageId ?? sourceId);
            insUpdate.Parameters.AddWithValue("$root", source.RootPath);
            insUpdate.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
            insUpdate.ExecuteNonQuery();
        }
        if (metaUpdates is not null)
        {
            foreach (var kv in metaUpdates)
            {
                using var meta = _conn.CreateCommand();
                meta.Transaction = tx;
                meta.CommandText = "INSERT INTO main.meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value;";
                meta.Parameters.AddWithValue("$k", kv.Key);
                meta.Parameters.AddWithValue("$v", kv.Value);
                meta.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    /// <summary>
    /// Drop derived type-source overrides from the overlay (they belong to the
    /// previous base version). Keeps XML local-mod snapshots intact. Called by
    /// layered apply-base after replacing the base pack.
    /// </summary>
    /// <summary>
    /// Delete every indexed row for one source from the working catalog. In
    /// layered mode this also removes the source from the base pack, because a
    /// dashboard delete is meant to purge that Mod/source from the knowledge
    /// base, not merely hide the local overlay override. Does not touch game or
    /// Mod files on disk.
    /// </summary>
    public DeleteSourceResult DeleteSourceFull(string sourceId)
    {
        var codeAssemblies = GetCodeAssemblies();
        var keptAssemblies = codeAssemblies
            .Where(a => !a.SourceId.Equals(sourceId, StringComparison.OrdinalIgnoreCase)).ToList();
        using var tx = _conn.BeginTransaction();
        int removedMainEdges = 0, removedBaseEdges = 0;
        int removedMainSymbols = 0, removedMainFiles = 0;
        int removedBaseSymbols = 0, removedBaseFiles = 0;

        var mainRefs = new List<string>();
        using (var sel = _conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT ref FROM main.symbols WHERE source_id=$sid;";
            sel.Parameters.AddWithValue("$sid", sourceId);
            using var r = sel.ExecuteReader();
            while (r.Read()) mainRefs.Add(r.GetString(0));
        }
        using (var delEdge = _conn.CreateCommand())
        {
            delEdge.Transaction = tx;
            delEdge.CommandText = "DELETE FROM main.edges WHERE from_ref=$ref OR to_ref=$ref;";
            var p = delEdge.Parameters.Add("$ref", SqliteType.Text);
            delEdge.Prepare();
            foreach (string reference in mainRefs)
            {
                p.Value = reference;
                removedMainEdges += delEdge.ExecuteNonQuery();
            }
        }
        foreach (string sql in new[]
        {
            "DELETE FROM main.symbols_fts WHERE rowid IN (SELECT id FROM main.symbols WHERE source_id=$sid);",
            "DELETE FROM main.symbols WHERE source_id=$sid;",
            "DELETE FROM main.files WHERE source_id=$sid;",
            "DELETE FROM main.sources WHERE source_id=$sid;",
            "DELETE FROM main.local_updates WHERE source_id=$sid;",
            "DELETE FROM main.overlay_sources WHERE source_id=$sid;",
        })
        {
            using var del = _conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = sql;
            del.Parameters.AddWithValue("$sid", sourceId);
            int n = del.ExecuteNonQuery();
            if (sql.Contains("symbols WHERE", StringComparison.Ordinal)) removedMainSymbols = n;
            if (sql.Contains("files WHERE", StringComparison.Ordinal)) removedMainFiles = n;
        }

        if (_layered)
        {
            var baseRefs = new List<string>();
            using (var sel = _conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT ref FROM base.symbols WHERE source_id=$sid;";
                sel.Parameters.AddWithValue("$sid", sourceId);
                using var r = sel.ExecuteReader();
                while (r.Read()) baseRefs.Add(r.GetString(0));
            }
            using (var delEdge = _conn.CreateCommand())
            {
                delEdge.Transaction = tx;
                delEdge.CommandText = "DELETE FROM base.edges WHERE from_ref=$ref OR to_ref=$ref;";
                var p = delEdge.Parameters.Add("$ref", SqliteType.Text);
                delEdge.Prepare();
                foreach (string reference in baseRefs)
                {
                    p.Value = reference;
                    removedBaseEdges += delEdge.ExecuteNonQuery();
                }
            }
            foreach (string sql in new[]
            {
                "DELETE FROM base.symbols_fts WHERE rowid IN (SELECT id FROM base.symbols WHERE source_id=$sid);",
                "DELETE FROM base.symbols WHERE source_id=$sid;",
                "DELETE FROM base.files WHERE source_id=$sid;",
                "DELETE FROM base.sources WHERE source_id=$sid;",
            })
            {
                using var del = _conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = sql;
                del.Parameters.AddWithValue("$sid", sourceId);
                int n = del.ExecuteNonQuery();
                if (sql.Contains("symbols WHERE", StringComparison.Ordinal)) removedBaseSymbols = n;
                if (sql.Contains("files WHERE", StringComparison.Ordinal)) removedBaseFiles = n;
            }
        }

        if (keptAssemblies.Count != codeAssemblies.Count)
        {
            string json = JsonSerializer.Serialize(keptAssemblies,
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            using var meta = _conn.CreateCommand();
            meta.Transaction = tx;
            meta.CommandText = """
            INSERT INTO main.meta(key,value) VALUES('code_assemblies',$v)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value;
            """;
            meta.Parameters.AddWithValue("$v", json);
            meta.ExecuteNonQuery();
            if (_layered)
            {
                using var baseMeta = _conn.CreateCommand();
                baseMeta.Transaction = tx;
                baseMeta.CommandText = """
                INSERT INTO base.meta(key,value) VALUES('code_assemblies',$v)
                ON CONFLICT(key) DO UPDATE SET value=excluded.value;
                """;
                baseMeta.Parameters.AddWithValue("$v", json);
                baseMeta.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return new DeleteSourceResult(sourceId, removedMainSymbols, removedMainFiles, removedMainEdges,
            removedBaseSymbols, removedBaseFiles, removedBaseEdges, _layered);
    }

    public int ClearTypeOverrides()
    {
        if (!_layered) return 0;
        using var tx = _conn.BeginTransaction();
        int count;
        using (var ids = _conn.CreateCommand())
        {
            ids.Transaction = tx;
            ids.CommandText = """
            SELECT o.id FROM main.symbols o
            WHERE NOT EXISTS (SELECT 1 FROM main.overlay_sources os WHERE os.source_id=o.source_id);
            """;
            var idList = new List<long>();
            using var r = ids.ExecuteReader();
            while (r.Read()) idList.Add(r.GetInt64(0));
            r.Close();
            count = idList.Count;
            using var delFts = _conn.CreateCommand();
            delFts.Transaction = tx;
            delFts.CommandText = "DELETE FROM main.symbols_fts WHERE rowid=$id;";
            var pFts = delFts.Parameters.Add("$id", SqliteType.Integer);
            delFts.Prepare();
            using var delSym = _conn.CreateCommand();
            delSym.Transaction = tx;
            delSym.CommandText = "DELETE FROM main.symbols WHERE id=$id;";
            var pSym = delSym.Parameters.Add("$id", SqliteType.Integer);
            delSym.Prepare();
            foreach (long id in idList)
            {
                pFts.Value = id; delFts.ExecuteNonQuery();
                pSym.Value = id; delSym.ExecuteNonQuery();
            }
        }
        using (var meta = _conn.CreateCommand())
        {
            meta.Transaction = tx;
            meta.CommandText = "DELETE FROM main.meta WHERE key IN ('code_assemblies','mod_code_sources','cross_graph_edges');";
            meta.ExecuteNonQuery();
        }
        tx.Commit();
        return count;
    }

    /// <summary>Merge the write-ahead log so reported DB size is the on-disk catalog, not transient WAL.</summary>
    public void Checkpoint()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
        cmd.ExecuteNonQuery();
    }

    public List<SourceInfoRow> ListSources()
    {
        return _layered ? ReadSourceRows(_conn, "temp.rimcp_merged_sources") : ReadSourceRows(_conn);
    }

    /// <summary>
    /// Read source rows from a catalog file without opening it read-write.
    /// Used to validate a new base pack (workspace sources present) before
    /// apply-base replaces the working catalog.
    /// </summary>
    public static List<SourceInfoRow> ReadSourcesReadOnly(string dbPath)
    {
        string full = Path.GetFullPath(dbPath);
        if (!File.Exists(full)) throw new FileNotFoundException("Catalog database not found.", full);
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = full,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        conn.Open();
        return ReadSourceRows(conn);
    }

    private static List<SourceInfoRow> ReadSourceRows(SqliteConnection conn, string table = "sources")
    {
        var list = new List<SourceInfoRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
        SELECT source_id,kind,package_id,name,version,root_path,game_version,selection_basis,
               selected_folders,warnings,status,xml_files,indexed_xml_files,indexed_at
        FROM {table} ORDER BY source_id;
        """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new SourceInfoRow(
                r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7),
                ParseList(r.GetString(8)), ParseList(r.GetString(9)), r.GetString(10),
                r.GetInt32(11), r.GetInt32(12), r.GetString(13)));
        }
        return list;
    }

    private static List<string> ParseList(string json)
    {
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>(); }
        catch { return new List<string>(); }
    }

    private void Execute(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _baseConn?.Dispose();
        _conn.Dispose();
    }
}
