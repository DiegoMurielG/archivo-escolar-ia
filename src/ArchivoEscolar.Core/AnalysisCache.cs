using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ArchivoEscolar.Core;

public sealed class AnalysisCache : IDisposable
{
    private static string DbPath => Path.Combine(OrganizerConfig.AppDataDir, "cache_analisis.db");

    private readonly SqliteConnection _conn;
    private SqliteTransaction _tx;
    private readonly object _lock = new();
    private int _writes;

    private AnalysisCache()
    {
        Directory.CreateDirectory(OrganizerConfig.AppDataDir);
        _conn = new SqliteConnection($"Data Source={DbPath}");
        _conn.Open();
        using (var c = _conn.CreateCommand())
        {
            c.CommandText =
                "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; " +
                "CREATE TABLE IF NOT EXISTS doc_cache(" +
                "path TEXT NOT NULL COLLATE NOCASE, ocr INTEGER NOT NULL, size INTEGER NOT NULL, " +
                "mtime INTEGER NOT NULL, data_rows INTEGER NOT NULL, read_note TEXT NOT NULL, " +
                "used_ocr INTEGER NOT NULL, text BLOB NOT NULL, PRIMARY KEY(path, ocr));" +
                "CREATE TABLE IF NOT EXISTS llm_cache(" +
                "path TEXT NOT NULL COLLATE NOCASE, sig TEXT NOT NULL, size INTEGER NOT NULL, " +
                "mtime INTEGER NOT NULL, answer INTEGER NOT NULL, PRIMARY KEY(path, sig));";
            c.ExecuteNonQuery();
        }
        _tx = _conn.BeginTransaction();
    }

    public static AnalysisCache? Open()
    {
        if (!OrganizerConfig.Current.UseCache) return null;
        try { return new AnalysisCache(); }
        catch { return null; }
    }

    private SqliteCommand Cmd(string sql)
    {
        var c = _conn.CreateCommand();
        c.CommandText = sql;
        c.Transaction = _tx;
        return c;
    }

    public ExtractedDoc? Get(string path, long size, long mtime, bool ocr)
    {
        lock (_lock)
        {
            using var c = Cmd("SELECT data_rows, read_note, used_ocr, text FROM doc_cache " +
                              "WHERE path=$p AND ocr=$o AND size=$s AND mtime=$m");
            c.Parameters.AddWithValue("$p", path);
            c.Parameters.AddWithValue("$o", ocr ? 1 : 0);
            c.Parameters.AddWithValue("$s", size);
            c.Parameters.AddWithValue("$m", mtime);
            using var r = c.ExecuteReader();
            if (!r.Read()) return null;
            return new ExtractedDoc(Unpack((byte[])r["text"]), r.GetInt32(0), r.GetString(1), r.GetInt32(2) == 1);
        }
    }

    public void Put(string path, long size, long mtime, bool ocr, ExtractedDoc d)
    {
        lock (_lock)
        {
            using var c = Cmd("INSERT OR REPLACE INTO doc_cache(path,ocr,size,mtime,data_rows,read_note,used_ocr,text) " +
                              "VALUES($p,$o,$s,$m,$r,$n,$u,$t)");
            c.Parameters.AddWithValue("$p", path);
            c.Parameters.AddWithValue("$o", ocr ? 1 : 0);
            c.Parameters.AddWithValue("$s", size);
            c.Parameters.AddWithValue("$m", mtime);
            c.Parameters.AddWithValue("$r", d.DataRows);
            c.Parameters.AddWithValue("$n", d.ReadNote);
            c.Parameters.AddWithValue("$u", d.UsedOcr ? 1 : 0);
            c.Parameters.AddWithValue("$t", Pack(d.Text));
            c.ExecuteNonQuery();

            if (++_writes % 100 == 0)
            {
                _tx.Commit();
                _tx.Dispose();
                _tx = _conn.BeginTransaction();
            }
        }
    }

    public void Move(string from, string to)
    {
        lock (_lock)
        {
            using var c = Cmd("UPDATE OR REPLACE doc_cache SET path=$t WHERE path=$f");
            c.Parameters.AddWithValue("$f", from);
            c.Parameters.AddWithValue("$t", to);
            c.ExecuteNonQuery();
            using var c2 = Cmd("UPDATE OR REPLACE llm_cache SET path=$t WHERE path=$f");
            c2.Parameters.AddWithValue("$f", from);
            c2.Parameters.AddWithValue("$t", to);
            c2.ExecuteNonQuery();
        }
    }

    public int? GetLlm(string path, long size, long mtime, string sig)
    {
        lock (_lock)
        {
            using var c = Cmd("SELECT answer FROM llm_cache WHERE path=$p AND sig=$g AND size=$s AND mtime=$m");
            c.Parameters.AddWithValue("$p", path);
            c.Parameters.AddWithValue("$g", sig);
            c.Parameters.AddWithValue("$s", size);
            c.Parameters.AddWithValue("$m", mtime);
            var v = c.ExecuteScalar();
            return v == null || v is DBNull ? null : Convert.ToInt32(v);
        }
    }

    public void PutLlm(string path, long size, long mtime, string sig, int answer)
    {
        lock (_lock)
        {
            using var c = Cmd("INSERT OR REPLACE INTO llm_cache(path,sig,size,mtime,answer) VALUES($p,$g,$s,$m,$a)");
            c.Parameters.AddWithValue("$p", path);
            c.Parameters.AddWithValue("$g", sig);
            c.Parameters.AddWithValue("$s", size);
            c.Parameters.AddWithValue("$m", mtime);
            c.Parameters.AddWithValue("$a", answer);
            c.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _tx.Commit(); } catch { }
            _tx.Dispose();
            _conn.Dispose();
        }
    }

    public static long SizeBytes()
    {
        try
        {
            long s = 0;
            foreach (var f in new[] { DbPath, DbPath + "-wal", DbPath + "-shm" })
                if (File.Exists(f)) s += new FileInfo(f).Length;
            return s;
        }
        catch { return 0; }
    }

    public static void Clear()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { DbPath, DbPath + "-wal", DbPath + "-shm" })
        {
            try { if (File.Exists(f)) File.Delete(f); } catch { }
        }
    }

    private static byte[] Pack(string s)
    {
        var raw = Encoding.UTF8.GetBytes(s);
        using var ms = new MemoryStream();
        using (var br = new BrotliStream(ms, CompressionLevel.Fastest, true))
            br.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    private static string Unpack(byte[] b)
    {
        using var ms = new MemoryStream(b);
        using var br = new BrotliStream(ms, CompressionMode.Decompress);
        using var o = new MemoryStream();
        br.CopyTo(o);
        return Encoding.UTF8.GetString(o.ToArray());
    }
}