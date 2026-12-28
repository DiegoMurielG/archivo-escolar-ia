using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ArchivoEscolar.Core;

public class UserFacingException : Exception
{
    public UserFacingException(string message) : base(message) { }
}

public class Proposal
{
    private string _category = "";
    public string SourcePath { get; set; } = "";
    public string FileName => Path.GetFileName(SourcePath);
    public string Category
    {
        get => _category;
        set { if (!string.IsNullOrEmpty(value)) _category = value; }
    }
    public bool IsTemplate { get; set; }
    public string Confidence { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? DuplicateOf { get; set; }
    public bool Approved { get; set; } = true;
    public long SizeBytes { get; set; }
    public DateTime Modified { get; set; }
    public string OriginalCategory { get; set; } = "";
    public string Signature { get; set; } = "";

    public bool IsTrash => Category == OrganizerConfig.TrashCategory;
    public bool CanEdit => DuplicateOf == null;

    public string Detail
    {
        get
        {
            if (DuplicateOf != null) return $"Duplicado de \"{DuplicateOf}\". No se moverá.";
            if (IsTrash)
                return $"Se enviará a la papelera (modificado en {Modified.Year}). " +
                       $"Se borra definitivamente a los {OrganizerConfig.Current.TrashRetentionDays} días.";
            return (IsTemplate ? "Plantilla vacía" : "Documento cumplimentado")
                 + (Confidence == "Baja" ? "  ⚠ Revisar" : "")
                 + (Reason.Contains("IA local") ? "  · Sugerido por IA" : "");
        }
    }
}

public record MoveEntry(string From, string To);
public record FailedItem(string FileName, string Reason);
public record ApplySummary(int Moved, int SkippedDuplicates, int Unchanged, int Errors,
    string BatchId, int Trashed, List<FailedItem> Failures);
public record InterruptedBatch(string JournalPath, int MovedFiles);

public class Organizer
{
    private readonly string _root;
    private readonly string _inbox;
    private readonly string _output;
    private readonly string _trashRoot;
    private readonly string _undoDir;
    private readonly string _logDir;

    public Organizer(string workRoot)
    {
        _root = workRoot;
        _inbox = Path.Combine(workRoot, "Por organizar");
        _output = Path.Combine(workRoot, "Organizados");
        _trashRoot = Path.Combine(workRoot, "Papelera");
        _undoDir = Path.Combine(OrganizerConfig.AppDataDir, "undo");
        _logDir = Path.Combine(OrganizerConfig.AppDataDir, "logs");
        Directory.CreateDirectory(_inbox);
        Directory.CreateDirectory(_output);
        Directory.CreateDirectory(_undoDir);
        Directory.CreateDirectory(_logDir);
        _ = OrganizerConfig.Current;
    }

    public string TrashFolder => _trashRoot;
    public string LogFolder => _logDir;

    // ---------- Planes ----------
    public List<Proposal> BuildPlan(IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
        => BuildPlanFrom(_inbox, true, progress, ct);

    public List<Proposal> BuildReorganizePlan(IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
        => BuildPlanFrom(_output, false, progress, ct)
            .Where(p => !SameDir(Path.GetDirectoryName(p.SourcePath)!, DestinationFolder(p)))
            .ToList();

    private List<Proposal> BuildPlanFrom(string folder, bool isInbox,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        DocumentAnalyzer.ResetLlmBudget();
        AiStats.Reset();
        if (!Directory.Exists(folder)) return new();

        var cfg = OrganizerConfig.Current;
        DateTime cutoff = cfg.TrashOldFiles
            ? new DateTime(Math.Clamp(cfg.TrashUpToYear, 1980, 9998) + 1, 1, 1)
            : DateTime.MinValue;

        var files = Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
            .Where(f => !IsJunk(f)).ToList();
        int total = files.Count, done = 0;
        var bag = new ConcurrentBag<Proposal>();
        var opts = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
        };

        using var cache = AnalysisCache.Open();
        Parallel.ForEach(files, opts, file =>
        {
            long size = 0; DateTime mod = DateTime.MinValue;
            try { var fi = new FileInfo(file); size = fi.Length; mod = fi.LastWriteTime; } catch { }

            Proposal p;
            if (isInbox && cfg.TrashOldFiles && mod != DateTime.MinValue && mod < cutoff)
            {
                p = new Proposal
                {
                    SourcePath = file,
                    Category = OrganizerConfig.TrashCategory,
                    Confidence = "Alta",
                    Reason = "Fecha anterior al límite de la papelera",
                    SizeBytes = size,
                    Modified = mod
                };
            }
            else
            {
                var r = DocumentAnalyzer.Analyze(file, null, cache);
                p = new Proposal
                {
                    SourcePath = file,
                    Category = r.Category,
                    OriginalCategory = r.Category,
                    Signature = r.Signature,
                    IsTemplate = r.IsEmptyTemplate,
                    Confidence = r.Confidence,
                    Reason = r.Reason,
                    SizeBytes = size,
                    Modified = mod
                };
            }
            bag.Add(p);
            int d = Interlocked.Increment(ref done);
            if (d % 5 == 0 || d == total) progress?.Report((d, total));
        });

        var list = bag
            .OrderBy(p => LooksLikeCopy(p.SourcePath) ? 1 : 0)
            .ThenBy(p => p.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (isInbox) MarkDuplicates(list, ct);
        return list;
    }

    private static void MarkDuplicates(List<Proposal> list, CancellationToken ct)
    {
        foreach (var group in list.Where(p => p.SizeBytes > 0 && !p.IsTrash)
                                  .GroupBy(p => p.SizeBytes).Where(g => g.Count() > 1))
        {
            var seen = new Dictionary<string, string>();
            foreach (var p in group)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    string h = Hash(p.SourcePath);
                    if (seen.TryGetValue(h, out var first)) { p.DuplicateOf = first; p.Approved = false; }
                    else seen[h] = p.FileName;
                }
                catch { }
            }
        }
    }

    public string DestinationFolder(Proposal p)
    {
        if (p.IsTrash) return _trashRoot;
        var cfg = OrganizerConfig.Current;
        string dir = Path.Combine(_output, SafeName(p.Category));
        if (p.IsTemplate && cfg.TemplatesInSubfolder)
            return Path.Combine(dir, SafeName(cfg.TemplatesFolderName));
        if (cfg.GroupByYear && p.Modified.Year > 1990)
            dir = Path.Combine(dir, p.Modified.Year.ToString());
        return dir;
    }

    // ---------- Aplicar ----------
    public ApplySummary Apply(IEnumerable<Proposal> plan, IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default, bool reorganize = false)
    {
        var cfg = OrganizerConfig.Current;
        var items = plan.ToList();
        string batch = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        int dup = 0, same = 0, moved = 0, trashed = 0, n = 0;
        var failures = new List<FailedItem>();
        var skip = new HashSet<Proposal>();
        using var cache = AnalysisCache.Open();

        if (cfg.LearnFromCorrections)
        {
            try { Learned.RecordCorrections(items); }
            catch (Exception ex) { AppLog.Write("No se pudieron guardar las correcciones", ex); }
        }

        var candidates = items.Where(p => p.DuplicateOf == null && p.Approved).ToList();
        if (cfg.BackupBeforeOrganize && candidates.Count > 0)
            BackupFirst(candidates, batch, cfg, progress, ct, failures, skip);

        string active = Path.Combine(_undoDir, batch + ".jsonl.activo");
        var fs = new FileStream(active, FileMode.Create, FileAccess.Write, FileShare.Read);
        var jw = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
        try
        {
            foreach (var p in items)
            {
                ct.ThrowIfCancellationRequested();
                n++;
                if (n % 5 == 0 || n == items.Count) progress?.Report((n, items.Count));

                if (p.DuplicateOf != null) { dup++; continue; }
                if (!p.Approved || skip.Contains(p)) continue;

                try
                {
                    string dest;
                    bool isTrash = p.IsTrash;
                    if (isTrash)
                    {
                        string rel = Path.GetRelativePath(_root, p.SourcePath);
                        if (rel.StartsWith("..")) rel = p.FileName;
                        string destDir = Path.GetDirectoryName(Path.Combine(_trashRoot, batch, rel))!;
                        Directory.CreateDirectory(destDir);
                        dest = UniquePath(destDir, p.FileName);
                    }
                    else
                    {
                        string destDir = DestinationFolder(p);
                        if (SameDir(Path.GetDirectoryName(p.SourcePath)!, destDir)) { same++; continue; }
                        Directory.CreateDirectory(destDir);
                        dest = UniquePath(destDir, p.FileName);
                    }

                    // Se anota la intención ANTES de mover; si algo se corta, se puede recuperar.
                    jw.WriteLine(JsonSerializer.Serialize(new MoveEntry(p.SourcePath, dest)));
                    fs.Flush(true);
                    File.Move(p.SourcePath, dest);
                    try { cache?.Move(p.SourcePath, dest); } catch { }
                    if (isTrash) trashed++; else moved++;
                    if (cfg.DebugDelayMs > 0) Thread.Sleep(cfg.DebugDelayMs);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add(new FailedItem(p.FileName, ReasonFor(ex)));
                    AppLog.Write("No se pudo mover " + p.FileName, ex);
                }
            }
        }
        finally
        {
            try { jw.Dispose(); } catch { }
            FinalizeJournal(active);
            if (reorganize) CleanEmptyFolders(_output, true);
            WriteFailureLog(batch, failures);
        }
        return new ApplySummary(moved, dup, same, failures.Count, batch, trashed, failures);
    }

    private void BackupFirst(List<Proposal> items, string batch, OrganizerConfig cfg,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct,
        List<FailedItem> failures, HashSet<Proposal> skip)
    {
        string baseDir = string.IsNullOrWhiteSpace(cfg.BackupFolder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ArchivoEscolarIA", "Copias")
            : cfg.BackupFolder;
        string dir = Path.Combine(baseDir, batch);
        Directory.CreateDirectory(dir);

        long need = items.Sum(p => p.SizeBytes);
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!);
            if (drive.AvailableFreeSpace < need + 200L * 1024 * 1024)
                throw new UserFacingException(
                    $"No hay espacio suficiente para la copia de seguridad (se necesitan unos {need / 1024.0 / 1024 / 1024:0.0} GB libres en {drive.Name}). " +
                    "Libera espacio, desactiva la copia en Configuración o cambia BackupFolder en el archivo de reglas.");
        }
        catch (UserFacingException) { throw; }
        catch { }

        int n = 0;
        foreach (var p in items)
        {
            ct.ThrowIfCancellationRequested();
            n++;
            if (n % 5 == 0 || n == items.Count) progress?.Report((n, items.Count));
            try
            {
                string rel = Path.GetRelativePath(_root, p.SourcePath);
                string target = Path.Combine(dir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(p.SourcePath, target, false);
                if (new FileInfo(target).Length != new FileInfo(p.SourcePath).Length)
                    throw new IOException("La copia no coincide con el original");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                skip.Add(p);
                failures.Add(new FailedItem(p.FileName, "No se movió porque falló su copia de seguridad: " + ReasonFor(ex)));
            }
        }
    }

    // ---------- Deshacer y recuperación ----------
    public int UndoLast()
    {
        var last = Directory.GetFiles(_undoDir)
            .Where(f => f.EndsWith(".jsonl") || f.EndsWith(".json"))
            .OrderBy(f => Path.GetFileName(f)).LastOrDefault();
        return last == null ? 0 : UndoFile(last);
    }

    public int UndoFile(string journalPath)
    {
        var entries = ReadJournal(journalPath);
        using var cache = AnalysisCache.Open();
        int restored = 0;
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var e = entries[i];
            try
            {
                if (!File.Exists(e.To)) continue;
                string targetDir = Path.GetDirectoryName(e.From)!;
                Directory.CreateDirectory(targetDir);
                string target = File.Exists(e.From) ? UniquePath(targetDir, Path.GetFileName(e.From)) : e.From;
                File.Move(e.To, target);
                try { cache?.Move(e.To, target); } catch { }
                restored++;
            }
            catch { }
        }
        try { File.Move(journalPath, journalPath + ".deshecho", true); } catch { }
        return restored;
    }

    public InterruptedBatch? FindInterrupted()
    {
        foreach (var f in Directory.GetFiles(_undoDir, "*.jsonl.activo").OrderBy(x => x))
        {
            int movedFiles = ReadJournal(f).Count(e => File.Exists(e.To) && !File.Exists(e.From));
            if (movedFiles > 0) return new InterruptedBatch(f, movedFiles);
            try { File.Delete(f); } catch { }
        }
        return null;
    }

    public void KeepInterrupted(string journalPath) => FinalizeJournal(journalPath);

    private static List<MoveEntry> ReadJournal(string path)
    {
        var list = new List<MoveEntry>();
        try
        {
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return JsonSerializer.Deserialize<List<MoveEntry>>(File.ReadAllText(path)) ?? list;

            foreach (var line in File.ReadAllLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try { var e = JsonSerializer.Deserialize<MoveEntry>(line); if (e != null) list.Add(e); }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static void FinalizeJournal(string active)
    {
        try
        {
            if (!File.Exists(active)) return;
            if (new FileInfo(active).Length == 0) { File.Delete(active); return; }
            File.Move(active, active.Substring(0, active.Length - ".activo".Length), true);
        }
        catch { }
    }

    private void WriteFailureLog(string batch, List<FailedItem> failures)
    {
        if (failures.Count == 0) return;
        try
        {
            File.WriteAllLines(Path.Combine(_logDir, $"errores_{batch}.txt"),
                failures.Select(f => $"{f.FileName} — {f.Reason}"), new UTF8Encoding(true));
        }
        catch { }
    }

    public static string ReasonFor(Exception ex) => ex switch
    {
        PathTooLongException => "La ruta es demasiado larga",
        UnauthorizedAccessException => "No hay permiso para moverlo",
        FileNotFoundException or DirectoryNotFoundException => "El archivo ya no existe",
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => "Está abierto en otro programa",
        IOException => "Error de lectura o escritura: " + ex.Message,
        _ => ex.Message
    };

    // ---------- Papelera ----------
    public (int Files, long Bytes) TrashInfo()
    {
        if (!Directory.Exists(_trashRoot)) return (0, 0);
        int count = 0; long bytes = 0;
        foreach (var f in Directory.EnumerateFiles(_trashRoot, "*.*", SearchOption.AllDirectories))
        {
            count++;
            try { bytes += new FileInfo(f).Length; } catch { }
        }
        return (count, bytes);
    }

    public int PurgeExpiredTrash()
    {
        if (!Directory.Exists(_trashRoot)) return 0;
        int days = Math.Max(1, OrganizerConfig.Current.TrashRetentionDays);
        int removed = 0;
        foreach (var dir in Directory.GetDirectories(_trashRoot))
        {
            if (!DateTime.TryParseExact(Path.GetFileName(dir), "yyyyMMdd_HHmmss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var when)) continue;
            if ((DateTime.Now - when).TotalDays < days) continue;
            try { Directory.Delete(dir, true); removed++; } catch { }
        }
        return removed;
    }

    public int EmptyTrash()
    {
        if (!Directory.Exists(_trashRoot)) return 0;
        int n = Directory.EnumerateFiles(_trashRoot, "*.*", SearchOption.AllDirectories).Count();
        foreach (var d in Directory.GetDirectories(_trashRoot))
        {
            try { Directory.Delete(d, true); } catch { }
        }
        return n;
    }

    // ---------- Exportar ----------
    public string Export(IEnumerable<Proposal> plan)
    {
        var list = plan.ToList();
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "ArchivoEscolarIA", "Exportaciones", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        sb.AppendLine("Archivo,Extension,TamanoKB,FechaModificacion,CarpetaActual,CategoriaPropuesta,CarpetaDestino,EsPlantilla,Confianza,Motivo,DuplicadoDe");
        foreach (var p in list)
        {
            string cur = Path.GetRelativePath(_root, Path.GetDirectoryName(p.SourcePath) ?? "");
            string dest = Path.GetRelativePath(_root, DestinationFolder(p));
            sb.AppendLine(string.Join(",",
                Csv(p.FileName),
                Csv(Path.GetExtension(p.FileName).ToLowerInvariant()),
                (p.SizeBytes / 1024).ToString(),
                p.Modified.ToString("yyyy-MM-dd"),
                Csv(cur), Csv(p.Category), Csv(dest),
                p.IsTemplate ? "Si" : "No",
                p.Confidence, Csv(p.Reason), Csv(p.DuplicateOf ?? "")));
        }
        File.WriteAllText(Path.Combine(dir, "organizacion.csv"), sb.ToString(), new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(dir, "configuracion.json"), OrganizerConfig.Current.ToJson(), new UTF8Encoding(false));

        var r = new StringBuilder();
        r.AppendLine($"Resumen de organización - {DateTime.Now:yyyy-MM-dd HH:mm}");
        r.AppendLine($"Documentos: {list.Count}");
        r.AppendLine($"Duplicados: {list.Count(p => p.DuplicateOf != null)}");
        r.AppendLine($"Plantillas vacías: {list.Count(p => p.IsTemplate)}");
        r.AppendLine($"Confianza baja: {list.Count(p => p.Confidence == "Baja")}");
        r.AppendLine($"Sugeridos por IA: {list.Count(p => p.Reason.Contains("IA local"))}");
        r.AppendLine($"Enviados a la papelera: {list.Count(p => p.IsTrash)}");
        string aiSummary = AiStats.Summary();
        if (aiSummary.Length > 0) r.AppendLine(aiSummary + ".");
        r.AppendLine($"Correcciones aprendidas: {Learned.Count}");
        r.AppendLine();
        r.AppendLine("Por categoría (total / plantillas / confianza baja):");
        foreach (var g in list.GroupBy(p => p.Category).OrderBy(g => g.Key))
            r.AppendLine($"  {g.Key}: {g.Count()} / {g.Count(p => p.IsTemplate)} / {g.Count(p => p.Confidence == "Baja")}");
        r.AppendLine();
        r.AppendLine("Por extensión:");
        foreach (var g in list.GroupBy(p => Path.GetExtension(p.FileName).ToLowerInvariant()).OrderByDescending(g => g.Count()).Take(15))
            r.AppendLine($"  {(g.Key == "" ? "(sin extensión)" : g.Key)}: {g.Count()}");
        File.WriteAllText(Path.Combine(dir, "resumen.txt"), r.ToString(), new UTF8Encoding(true));
        return dir;
    }

    // ---------- Utilidades ----------
    public static bool IsJunk(string path)
    {
        string n = Path.GetFileName(path).ToLowerInvariant();
        return n.StartsWith("~$") || n == "thumbs.db" || n == "desktop.ini"
            || n.EndsWith(".tmp") || n == ".ds_store";
    }

    private static string Csv(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

    private static string SafeName(string s)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Trim();
    }

    private static bool SameDir(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);

    private static void CleanEmptyFolders(string dir, bool isRoot)
    {
        try
        {
            foreach (var sub in Directory.GetDirectories(dir)) CleanEmptyFolders(sub, false);
            if (!isRoot && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch { }
    }

    private static bool LooksLikeCopy(string path)
    {
        string n = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        return n.Contains("copia") || n.Contains("copy") || Regex.IsMatch(n, @"\(\d+\)$");
    }

    private static string UniquePath(string dir, string name)
    {
        string path = Path.Combine(dir, name);
        if (!File.Exists(path)) return path;
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        int i = 2;
        while (File.Exists(path = Path.Combine(dir, $"{stem} ({i}){ext}"))) i++;
        return path;
    }

    private static string Hash(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(s));
    }
}
