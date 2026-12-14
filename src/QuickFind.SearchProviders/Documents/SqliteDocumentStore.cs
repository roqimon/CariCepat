using Microsoft.Data.Sqlite;
using QuickFind.ApplicationCore.Models;
using QuickFind.ApplicationCore.Services;

namespace QuickFind.SearchProviders.Documents;

/// <summary>Disk-resident sections and trigram candidate index. No corpus-sized managed object graph.</summary>
internal sealed class SqliteDocumentStore
{
    private readonly string _connectionString;
    private readonly bool _wordsFtsReady;
    public SqliteDocumentStore(string path)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 2 }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS documents(id INTEGER PRIMARY KEY, path_key TEXT UNIQUE NOT NULL, path TEXT NOT NULL, stamp INTEGER NOT NULL, size INTEGER NOT NULL, version INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS sections(id INTEGER PRIMARY KEY, doc_id INTEGER NOT NULL REFERENCES documents(id) ON DELETE CASCADE, ordinal INTEGER NOT NULL, location TEXT NOT NULL, page INTEGER, raw_text TEXT NOT NULL, normalized_text TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS section_doc ON sections(doc_id, ordinal);
            CREATE VIRTUAL TABLE IF NOT EXISTS section_fts USING fts5(normalized_text,content='sections',content_rowid='id',tokenize='trigram case_sensitive 1',detail='none');
            CREATE VIRTUAL TABLE IF NOT EXISTS section_words_fts USING fts5(normalized_text,content='sections',content_rowid='id',tokenize='unicode61 remove_diacritics 2');
            CREATE TRIGGER IF NOT EXISTS section_insert AFTER INSERT ON sections BEGIN
                INSERT INTO section_fts(rowid,normalized_text) VALUES(new.id,new.normalized_text);
                INSERT INTO section_words_fts(rowid,normalized_text) VALUES(new.id,new.normalized_text);
            END;
            CREATE TRIGGER IF NOT EXISTS section_delete AFTER DELETE ON sections BEGIN
                INSERT INTO section_fts(section_fts,rowid,normalized_text) VALUES('delete',old.id,old.normalized_text);
                INSERT INTO section_words_fts(section_words_fts,rowid,normalized_text) VALUES('delete',old.id,old.normalized_text);
            END;
            CREATE TABLE IF NOT EXISTS store_state(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            """;
        cmd.ExecuteNonQuery();
        _wordsFtsReady = ResolveWordsFtsState(db);
    }

    private static bool ResolveWordsFtsState(SqliteConnection db)
    {
        using var check = db.CreateCommand();
        check.CommandText = "SELECT value FROM store_state WHERE key='words_fts_ready'";
        if (check.ExecuteScalar() is string existing)
            return existing == "1";

        // Fast non-blocking check: empty/new DBs can use section_words_fts immediately;
        // pre-existing large DBs keep instant startup and use section_fts trigram queries for boolean terms.
        using var hasSections = db.CreateCommand();
        hasSections.CommandText = "SELECT EXISTS(SELECT 1 FROM sections LIMIT 1)";
        bool populated = Convert.ToInt64(hasSections.ExecuteScalar()) != 0;
        string state = populated ? "0" : "1";

        using var mark = db.CreateCommand();
        mark.CommandText = "INSERT OR REPLACE INTO store_state(key,value) VALUES('words_fts_ready',$v)";
        mark.Parameters.AddWithValue("$v", state);
        mark.ExecuteNonQuery();
        return !populated;
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA cache_size=-2048; PRAGMA temp_store=FILE;";
        cmd.ExecuteNonQuery();
        return db;
    }
    public IEnumerable<CachedDocumentEntry> LoadMetadata()
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT path,stamp,size,version FROM documents";
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) yield return Metadata(rows);
    }
    private static CachedDocumentEntry Metadata(SqliteDataReader row) => new() {
        FullPath = row.GetString(0), LastWriteTimeUtc = new DateTime(row.GetInt64(1), DateTimeKind.Utc),
        FileSize = row.GetInt64(2), Content = new() { ExtractorVersion = row.GetInt32(3) }
    };
    public void Put(CachedDocumentEntry entry, CancellationToken token)
    {
        using var db = Open(); using var transaction = db.BeginTransaction();
        using var cmd = db.CreateCommand(); cmd.Transaction = transaction;
        cmd.CommandText = "INSERT INTO documents(path_key,path,stamp,size,version) VALUES($key,$path,$stamp,$size,$version) ON CONFLICT(path_key) DO UPDATE SET path=excluded.path,stamp=excluded.stamp,size=excluded.size,version=excluded.version RETURNING id";
        cmd.Parameters.AddWithValue("$key", Path.GetFullPath(entry.FullPath).ToUpperInvariant());
        cmd.Parameters.AddWithValue("$path", entry.FullPath); cmd.Parameters.AddWithValue("$stamp", entry.LastWriteTimeUtc.Ticks);
        cmd.Parameters.AddWithValue("$size", entry.FileSize); cmd.Parameters.AddWithValue("$version", entry.Content.ExtractorVersion);
        long id = (long)cmd.ExecuteScalar()!;
        cmd.Parameters.Clear(); cmd.CommandText = "DELETE FROM sections WHERE doc_id=$id"; cmd.Parameters.AddWithValue("$id", id); cmd.ExecuteNonQuery();
        cmd.Parameters.Clear();
        cmd.CommandText = "INSERT INTO sections(doc_id,ordinal,location,page,raw_text,normalized_text) VALUES($doc,$ord,$loc,$page,$raw,$norm)";
        cmd.Parameters.AddWithValue("$doc", id);
        var ordinal = cmd.Parameters.Add("$ord", SqliteType.Integer);
        var location = cmd.Parameters.Add("$loc", SqliteType.Text);
        var page = cmd.Parameters.Add("$page", SqliteType.Integer);
        var raw = cmd.Parameters.Add("$raw", SqliteType.Text);
        var normalized = cmd.Parameters.Add("$norm", SqliteType.Text);
        for (int i = 0; i < entry.Content.Sections.Count; i++)
        {
            token.ThrowIfCancellationRequested(); var section = entry.Content.Sections[i];
            ordinal.Value = i; location.Value = section.Location; page.Value = section.PageNumber is int n ? n : DBNull.Value;
            raw.Value = section.Text; normalized.Value = DocumentMatcher.Normalize(section.Text).ToUpperInvariant();
            cmd.ExecuteNonQuery();
        }
        token.ThrowIfCancellationRequested(); transaction.Commit();
    }
    public void Remove(string path)
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "DELETE FROM documents WHERE path_key=$key";
        cmd.Parameters.AddWithValue("$key", Path.GetFullPath(path).ToUpperInvariant()); cmd.ExecuteNonQuery();
    }
    private static string EscapeGlob(string text) => text.Replace("[", "[[]").Replace("*", "[*]").Replace("?", "[?]");

    private static string AppendRootFilters(SqliteCommand cmd, IReadOnlyCollection<string>? roots)
    {
        if (roots == null) return string.Empty;
        var filters = new List<string>();
        int i = 0;
        foreach (string root in roots)
        {
            string key = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant();
            filters.Add($"(d.path_key=$r{i} OR d.path_key GLOB $p{i})");
            cmd.Parameters.AddWithValue($"$r{i}", key);
            cmd.Parameters.AddWithValue($"$p{i}", EscapeGlob(key + Path.DirectorySeparatorChar) + "*");
            i++;
        }
        return " AND (" + string.Join(" OR ", filters) + ")";
    }

    public IEnumerable<CachedDocumentEntry> Candidates(string query, IReadOnlyCollection<string>? roots, CancellationToken token) =>
        CandidatesForQuery(ContentQueryEvaluator.Parse(query), roots, token).Select(x => x.Entry);

    public IEnumerable<(CachedDocumentEntry Entry, double Bm25Rank)> CandidatesForQuery(
        ParsedContentQuery query, IReadOnlyCollection<string>? roots, CancellationToken token)
    {
        if (roots is { Count: 0 }) yield break;

        if (query.Mode == ContentQueryMode.ExactPhrase)
        {
            string needle = DocumentMatcher.Normalize(query.ExactPhrase).ToUpperInvariant();
            if (needle.Length == 0) yield break;

            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT d.path,d.stamp,d.size,d.version FROM section_fts JOIN sections s ON s.id=section_fts.rowid JOIN documents d ON d.id=s.doc_id WHERE section_fts.normalized_text GLOB $pattern"
                + AppendRootFilters(cmd, roots);
            cmd.Parameters.AddWithValue("$pattern", "*" + EscapeGlob(needle) + "*");
            using var cancellation = token.Register(cmd.Cancel);
            using var rows = cmd.ExecuteReader();
            while (rows.Read()) { token.ThrowIfCancellationRequested(); yield return (Metadata(rows), 0.0); }
            yield break;
        }

        if (query.Mode == ContentQueryMode.Regex)
        {
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT d.path,d.stamp,d.size,d.version FROM documents d WHERE 1=1" + AppendRootFilters(cmd, roots);
            using var cancellation = token.Register(cmd.Cancel);
            using var rows = cmd.ExecuteReader();
            while (rows.Read()) { token.ThrowIfCancellationRequested(); yield return (Metadata(rows), 0.0); }
            yield break;
        }

        // BooleanTerms: match each required term / OR group at document level using FTS5 word index (or trigram fallback)
        if (query.PositiveTerms.Count == 0) yield break;

        bool anyYielded = false;
        foreach (var entry in RunBooleanTerms(query, roots, token, useWordsFts: _wordsFtsReady))
        {
            anyYielded = true;
            yield return entry;
        }

        // Indeks kata bisa tertinggal untuk sebagian dokumen (nomor model yang hanya
        // muncul di tabel, mis. "H44000"). Bila kata tidak menghasilkan apa pun,
        // ulangi lewat trigram supaya pencarian tidak berakhir "tidak ditemukan".
        if (!anyYielded && _wordsFtsReady)
        {
            foreach (var entry in RunBooleanTerms(query, roots, token, useWordsFts: false))
                yield return entry;
        }
    }

    private IEnumerable<(CachedDocumentEntry Entry, double Bm25Rank)> RunBooleanTerms(
        ParsedContentQuery query, IReadOnlyCollection<string>? roots, CancellationToken token, bool useWordsFts)
    {
        var positiveTerms = query.PositiveTerms;

        using var db = Open();
        using var cmd = db.CreateCommand();
        {
            var whereClauses = new List<string>();
            int paramIdx = 0;

            foreach (string req in query.RequiredTerms)
            {
                whereClauses.Add(BuildTermDocPredicate(cmd, req, useWordsFts, ref paramIdx));
            }

            foreach (var group in query.OrGroups)
            {
                var groupPreds = group.Select(t => BuildTermDocPredicate(cmd, t, useWordsFts, ref paramIdx)).ToList();
                if (groupPreds.Count > 0)
                    whereClauses.Add("(" + string.Join(" OR ", groupPreds) + ")");
            }

            foreach (string neg in query.ExcludedTerms)
            {
                whereClauses.Add("NOT (" + BuildTermDocPredicate(cmd, neg, useWordsFts, ref paramIdx) + ")");
            }

            string anyPositiveFts = useWordsFts
                ? string.Join(" OR ", positiveTerms.Select(FormatFtsPhrase).Where(s => s != null))
                : string.Empty;

            string sql;
            if (!string.IsNullOrEmpty(anyPositiveFts))
            {
                cmd.Parameters.AddWithValue("$bm25match", anyPositiveFts);
                sql = $"""
                    WITH fts_hits AS MATERIALIZED (
                        SELECT rowid AS sec_id, bm25(section_words_fts) AS sec_rank
                        FROM section_words_fts
                        WHERE section_words_fts MATCH $bm25match
                    ),
                    doc_ranks AS (
                        SELECT s.doc_id AS doc_id, MIN(f.sec_rank) AS rank
                        FROM fts_hits f
                        JOIN sections s ON s.id = f.sec_id
                        GROUP BY s.doc_id
                    )
                    SELECT d.path, d.stamp, d.size, d.version, COALESCE(r.rank, 0.0) AS score
                    FROM documents d
                    LEFT JOIN doc_ranks r ON r.doc_id = d.id
                    WHERE {string.Join(" AND ", whereClauses)}
                    {AppendRootFilters(cmd, roots)}
                    ORDER BY score ASC
                    """;
            }
            else
            {
                sql = $"""
                    SELECT d.path, d.stamp, d.size, d.version, 0.0 AS score
                    FROM documents d
                    WHERE {string.Join(" AND ", whereClauses)}
                    {AppendRootFilters(cmd, roots)}
                    """;
            }

            cmd.CommandText = sql;
            using var cancellation = token.Register(cmd.Cancel);
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                yield return (Metadata(rows), rows.GetDouble(4));
            }
        }
    }

    private static string BuildTermDocPredicate(SqliteCommand cmd, string term, bool useWordsFts, ref int paramIdx)
    {
        string norm = DocumentMatcher.Normalize(term).ToUpperInvariant();
        string pName = $"$t{paramIdx++}";
        string? fts = useWordsFts ? FormatFtsPhrase(term) : null;
        bool hasSpecialChars = norm.Any(c => !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c));
        if (fts != null && !hasSpecialChars && norm.Length >= 2)
        {
            cmd.Parameters.AddWithValue(pName, fts);
            return $"d.id IN (SELECT s.doc_id FROM section_words_fts JOIN sections s ON s.id = section_words_fts.rowid WHERE section_words_fts MATCH {pName})";
        }

        cmd.Parameters.AddWithValue(pName, "*" + EscapeGlob(norm) + "*");
        return $"d.id IN (SELECT s.doc_id FROM section_fts JOIN sections s ON s.id = section_fts.rowid WHERE section_fts.normalized_text GLOB {pName})";
    }

    private static string? FormatFtsPhrase(string term)
    {
        string norm = DocumentMatcher.Normalize(term).ToUpperInvariant();
        var words = new List<string>();
        var sb = new System.Text.StringBuilder();
        foreach (char ch in norm)
        {
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
            else if (sb.Length > 0) { words.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.Length > 0) words.Add(sb.ToString());
        if (words.Count == 0) return null;
        return "\"" + string.Join(' ', words) + "\"";
    }
    public DocumentContent LoadContent(string path)
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT s.location,s.page,s.raw_text,d.version FROM sections s JOIN documents d ON d.id=s.doc_id WHERE d.path_key=$key ORDER BY s.ordinal";
        cmd.Parameters.AddWithValue("$key", Path.GetFullPath(path).ToUpperInvariant());
        var content = new DocumentContent(); using var rows = cmd.ExecuteReader();
        while (rows.Read())
        {
            content.ExtractorVersion = rows.GetInt32(3);
            content.Sections.Add(new DocumentSection { Location = rows.GetString(0), PageNumber = rows.IsDBNull(1) ? null : rows.GetInt32(1), Text = rows.GetString(2) });
        }
        return content;
    }
    public bool LegacyImportFinished()
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT value FROM store_state WHERE key='legacy_import_done'";
        return cmd.ExecuteScalar() as string == "1";
    }
    public void MarkLegacyImportFinished()
    {
        using var db = Open(); using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO store_state(key,value) VALUES('legacy_import_done','1')"; cmd.ExecuteNonQuery();
    }
}