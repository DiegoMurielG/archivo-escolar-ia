using Microsoft.Data.Sqlite;
using System.Security.Cryptography;

namespace ArchivoEscolar.Core;
public record ScanSummary(int NewFiles, int Modified, int Reused, int Missing, int Errors);

public sealed class MemoryEngine
{
    public string DatabasePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ArchivoEscolarIA", "Datos", "archivo_escolar.sqlite3");

    SqliteConnection Connect()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath,
            ForeignKeys = true, DefaultTimeout = 30 }.ToString());
        db.Open(); return db;
    }
    static object? One(SqliteConnection db, SqliteTransaction? tx, string sql, params (string,object?)[] ps)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var (key,val) in ps) cmd.Parameters.AddWithValue(key,val ?? DBNull.Value);
        return cmd.ExecuteScalar();
    }
    static void Run(SqliteConnection db, SqliteTransaction? tx, string sql, params (string,object?)[] ps)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var (key,val) in ps) cmd.Parameters.AddWithValue(key,val ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }
    static string Utc(DateTime t) => t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ");
    static string Id() => Guid.NewGuid().ToString("N");

    private void InitializeCore(Func<string> schema)
    {
        using var db = Connect();
        long version = Convert.ToInt64(One(db,null,"PRAGMA user_version;"));
        if (version > 1) throw new InvalidOperationException("Esquema mas reciente que la aplicacion.");
        if (version == 1) return;
        if (One(db,null,"SELECT 1 FROM sqlite_master WHERE name='workspaces';") is not null)
            throw new InvalidOperationException("Base parcial: requiere revision antes de migrar.");
        var sql = schema();
        Run(db,null,sql);
    }

    public void Initialize() => InitializeCore(ReadEmbeddedSchema);
    public void Initialize(string schemaFile) => InitializeCore(() => File.ReadAllText(schemaFile));

    private static string ReadEmbeddedSchema()
    {
        var asm = typeof(MemoryEngine).Assembly;
        string? name = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("archivo_escolar_schema_v1.sql", StringComparison.OrdinalIgnoreCase));
        if (name == null) throw new InvalidOperationException("Falta el esquema de la base de datos dentro de la aplicación.");
        using var s = asm.GetManifestResourceStream(name)!;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
    public string? ActiveRootPath()
    {
        using var db = Connect();
        return One(db,null,"SELECT root_path FROM workspaces WHERE is_active=1;") as string;
    }
    public void ChooseFolder(string rootPath)
    {
        var root = Path.GetFullPath(rootPath);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        Directory.CreateDirectory(Path.Combine(root,"Por organizar"));
        Directory.CreateDirectory(Path.Combine(root,"Organizados"));
        using var db = Connect(); using var tx=db.BeginTransaction();
        var existing = One(db,tx,"SELECT id FROM workspaces WHERE root_path=$p COLLATE NOCASE;",("$p",root)) as string;
        string id = existing ?? Id();
        Run(db,tx,"UPDATE workspaces SET is_active=0 WHERE is_active=1;");
        Run(db,tx,"INSERT INTO workspaces(id,name,root_path,backup_path,is_active) VALUES($id,$name,$r,$b,1) ON CONFLICT(id) DO UPDATE SET is_active=1;",
            ("$id",id),("$name",Path.GetFileName(Path.TrimEndingDirectorySeparator(root))),
            ("$r",root),("$b",Path.Combine(Path.GetDirectoryName(DatabasePath)!,"Copias",id)));
        tx.Commit();
    }
    static IEnumerable<string> EnumerateSafely(string folder)
    {
        var folders=new Stack<string>(); folders.Push(folder);
        while (folders.Count>0)
        {
            var dir=folders.Pop();
            foreach(var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                var at=File.GetAttributes(entry);
                if ((at & FileAttributes.ReparsePoint)!=0) continue;
                if ((at & FileAttributes.Directory)!=0) folders.Push(entry);
                else yield return entry;
            }
        }
    }
    static string Folder(SqliteConnection db,SqliteTransaction tx,string ws,string rel)
    {
        var found=One(db,tx,"SELECT id FROM folders WHERE workspace_id=$w AND relative_path=$p;",("$w",ws),("$p",rel)) as string;
        if(found!=null) return found;
        var i=rel.LastIndexOf('/');
        string? parent=i<0?null:Folder(db,tx,ws,rel[..i]);
        string id=Id();
        Run(db,tx,"INSERT INTO folders(id,workspace_id,parent_id,relative_path,role) VALUES($id,$w,$parent,$rel,'input');",
            ("$id",id),("$w",ws),("$parent",parent),("$rel",rel));
        return id;
    }
    public ScanSummary Scan()
    {
        using var db=Connect();
        using var wsCmd=db.CreateCommand();
        wsCmd.CommandText="SELECT id,root_path FROM workspaces WHERE is_active=1;";
        string ws,root;
        using(var reader=wsCmd.ExecuteReader())
        {
            if(!reader.Read()) throw new InvalidOperationException("Primero selecciona una carpeta.");
            ws=reader.GetString(0); root=reader.GetString(1);
        }
        string inbound=Path.Combine(root,"Por organizar");
        if(!Directory.Exists(inbound)) throw new DirectoryNotFoundException(inbound);
        int newly=0, modified=0, reused=0, failures=0, missing=0;
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var run=Id();
        Run(db,null,"INSERT INTO analysis_runs(id,workspace_id,mode,status) VALUES($id,$w,'incremental','running');",("$id",run),("$w",ws));
        bool fullScan=false;
        try
        {
            foreach(var path in EnumerateSafely(inbound))
            {
                try
                {
                    var f=new FileInfo(path);
                    if(!f.Exists) continue;
                    var rel=Path.GetRelativePath(root,path).Replace('\\','/');
                    seen.Add(rel);
                    using var check=db.CreateCommand();
                    check.CommandText="SELECT id,size_bytes,fs_modified_at,state,current_version_id FROM files WHERE workspace_id=$w AND relative_path=$rel;";
                    check.Parameters.AddWithValue("$w",ws);check.Parameters.AddWithValue("$rel",rel);
                    string? fileId=null, oldVer=null; bool unchanged=false;
                    using(var reader=check.ExecuteReader())
                    {
                        if(reader.Read())
                        {
                            fileId=reader.GetString(0);
                            oldVer=reader.IsDBNull(4)?null:reader.GetString(4);
                            unchanged=reader.GetInt64(1)==f.Length &&
                                (!reader.IsDBNull(2) && reader.GetString(2)==Utc(f.LastWriteTimeUtc)) &&
                                reader.GetString(3)!="missing";
                        }
                    }
                    if(unchanged){reused++;continue;}
                    string hash;
                    using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
                        hash=Convert.ToHexStringLower(SHA256.HashData(stream));
                    using var tx=db.BeginTransaction();
                    var folderRel=Path.GetDirectoryName(rel.Replace('/','\\'))!.Replace('\\','/');
                    var folderId=Folder(db,tx,ws,folderRel);
                    bool exists=fileId is not null;
                    fileId ??=Id();
                    if(!exists)
                        Run(db,tx,"INSERT INTO files(id,workspace_id,folder_id,relative_path,original_name,current_name,extension,size_bytes,fs_created_at,fs_modified_at,state) VALUES($id,$w,$dir,$rel,$name,$name,$ext,$size,$created,$mod,'pending');",
                            ("$id",fileId),("$w",ws),("$dir",folderId),("$rel",rel),("$name",f.Name),("$ext",f.Extension.ToLowerInvariant()),
                            ("$size",f.Length),("$created",Utc(f.CreationTimeUtc)),("$mod",Utc(f.LastWriteTimeUtc)));
                    var oldHash=oldVer is null?null:One(db,tx,"SELECT sha256 FROM file_versions WHERE id=$v;",("$v",oldVer)) as string;
                    string? nextVer=null;
                    if(hash!=oldHash)
                    {
                        nextVer=Id();
                        long n=Convert.ToInt64(One(db,tx,"SELECT COALESCE(MAX(version_no),0)+1 FROM file_versions WHERE file_id=$id;",("$id",fileId)));
                        Run(db,tx,"UPDATE file_versions SET status='superseded' WHERE file_id=$id AND status='current';",("$id",fileId));
                        Run(db,tx,"INSERT INTO file_versions(id,file_id,version_no,byte_size,fs_modified_at,sha256) VALUES($v,$id,$n,$size,$mod,$hash);",
                            ("$v",nextVer),("$id",fileId),("$n",n),("$size",f.Length),("$mod",Utc(f.LastWriteTimeUtc)),("$hash",hash));
                    }
                    Run(db,tx,"UPDATE files SET folder_id=$dir,current_name=$name,size_bytes=$size,fs_modified_at=$mod,fs_created_at=$created,last_seen_at=$now,current_version_id=COALESCE($version,current_version_id),state=CASE WHEN $changed=1 OR state='missing' THEN 'pending' ELSE state END WHERE id=$id;",
                        ("$dir",folderId),("$name",f.Name),("$size",f.Length),("$mod",Utc(f.LastWriteTimeUtc)),
                        ("$created",Utc(f.CreationTimeUtc)),("$now",Utc(DateTime.UtcNow)),("$version",nextVer),
                        ("$changed", nextVer is null?0:1),("$id",fileId));
                    tx.Commit();
                    if(exists) modified++; else newly++;
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or SqliteException)
                {failures++;}
            }
            // No marcar ausentes si hubo errores puntuales, para evitar falsos negativos.
            if(failures==0)
            {
                using var list=db.CreateCommand();
                list.CommandText="SELECT id,relative_path FROM files WHERE workspace_id=$w AND state<>'missing' AND relative_path LIKE 'Por organizar/%';";
                list.Parameters.AddWithValue("$w",ws);
                var absent=new List<string>();
                using(var r=list.ExecuteReader()) while(r.Read()) if(!seen.Contains(r.GetString(1))) absent.Add(r.GetString(0));
                foreach(var id in absent)
                {
                    Run(db,null,"UPDATE files SET state='missing' WHERE id=$id;",("$id",id));missing++;
                }
            }
            fullScan=true;
            return new ScanSummary(newly,modified,reused,missing,failures);
        }
        finally
        {
            Run(db,null,"UPDATE analysis_runs SET status=$status,finished_at=$at,scanned_count=$total,analyzed_count=0,failed_count=$bad WHERE id=$id;",
                ("$status",fullScan?"completed":"failed"),("$at",Utc(DateTime.UtcNow)),
                ("$total",newly+modified+reused),("$bad",failures),("$id",run));
        }
    }
}
