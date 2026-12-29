using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ArchivoEscolar.Core;

public record DiagnosticResult(string Folder, int Files, TimeSpan Elapsed);

public static class DiagnosticRunner
{
    private sealed class Rec
    {
        public string FullPath = "";
        public string Rel = "";
        public string Top = "";
        public string Ext = "";
        public long Size;
        public DateTime Modified;
        public string Category = "";
        public string Confidence = "";
        public int Score;
        public bool Template;
        public string Reason = "";
        public string Via = "reglas";
        public string ReadNote = "";
        public bool Ocr;
        public int TextLen;
        public string Top3 = "";
        public string Snippet = "";
        public string DuplicateOf = "";
    }

    private sealed class Agg
    {
        public int Docs;
        public Dictionary<string, int> Words = new();
        public Dictionary<string, int> Pairs = new();
    }

    private const int MaxPairKeys = 300_000;

    private static readonly HashSet<string> Stop = new((
        "de la que el en y a los del se las por un para con no una su al lo como mas pero sus le ya o este si " +
        "porque esta entre cuando muy sin sobre tambien me hasta hay donde quien desde todo nos durante todos " +
        "uno les ni contra otros ese eso ante ellos esto mi antes algunos unos yo otro otras otra tanto esa " +
        "estos mucho nada muchos cual poco ella estar estas algunas algo nosotros mis tu te ti tus ellas " +
        "nuestro nuestra nuestros nuestras esos esas estoy estamos estan sea son fue ser han sido tiene " +
        "tienen cada pagina").Split(' '));

    public static DiagnosticResult Run(string folder, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var cfg = OrganizerConfig.Current;
        DocumentAnalyzer.ResetLlmBudget();
        AiStats.Reset();

        var files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions
            { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Where(f => !Organizer.IsJunk(f)).ToList();
        int total = files.Count, done = 0;

        var recs = new ConcurrentBag<Rec>();
        var groups = new Dictionary<string, Agg>();
        var gate = new object();
        using var cache = AnalysisCache.Open();
        bool ocr = cfg.UseOcr && DocumentAnalyzer.OcrProvider != null;
        var opts = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
        };

        Parallel.ForEach(files, opts, file =>
        {
            var rec = new Rec { FullPath = file, Rel = Path.GetRelativePath(folder, file) };
            int sep = rec.Rel.IndexOfAny(new[] { '\\', '/' });
            rec.Top = sep > 0 ? rec.Rel.Substring(0, sep) : "(raíz)";
            try
            {
                var fi = new FileInfo(file);
                rec.Size = fi.Length;
                rec.Modified = fi.LastWriteTime;
                rec.Ext = fi.Extension.ToLowerInvariant();

                var r = DocumentAnalyzer.Analyze(file, cfg, cache);
                ExtractedDoc? doc = null;
                try { doc = cache?.Get(file, rec.Size, fi.LastWriteTimeUtc.Ticks, ocr); } catch { }
                doc ??= DocumentAnalyzer.Extract(file, cfg);

                rec.Category = r.Category;
                rec.Confidence = r.Confidence;
                rec.Score = r.Score;
                rec.Template = r.IsEmptyTemplate;
                rec.Reason = r.Reason;
                rec.ReadNote = doc.ReadNote;
                rec.Ocr = doc.UsedOcr;
                rec.TextLen = doc.Text.Length;
                rec.Via = r.Reason.Contains("Aprendido") ? "aprendizaje" : r.Reason.Contains("IA local") ? "IA" : "reglas";
                rec.Top3 = TopScores(file, doc.Text, cfg);
                rec.Snippet = Snip(doc.Text);

                var tokens = Tokens(doc.Text.Length > 3000 ? doc.Text.Substring(0, 3000) : doc.Text);
                bool weak = rec.Category == cfg.PendingCategory || rec.Confidence == "Baja";
                lock (gate)
                {
                    AddTo(groups, "CAT|" + rec.Category, tokens);
                    if (weak) AddTo(groups, "DEBIL", tokens);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                rec.Category = "(error de lectura)";
                rec.Confidence = "Baja";
                rec.Reason = ex.Message;
                AppLog.Write("Diagnóstico: error con " + file, ex);
            }
            recs.Add(rec);
            int d = Interlocked.Increment(ref done);
            if (d % 5 == 0 || d == total) progress?.Report((d, total));
        });

        var list = recs.OrderBy(r => r.Rel, StringComparer.OrdinalIgnoreCase).ToList();
        MarkDuplicates(list, ct);

        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "ArchivoEscolarIA", "Diagnosticos", DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        Directory.CreateDirectory(dir);

        WriteCsv(dir, list);
        WriteSummary(dir, folder, list, groups, cfg, sw.Elapsed);
        WriteSamples(dir, list, cfg);
        File.WriteAllText(Path.Combine(dir, "configuracion.json"), cfg.ToJson(), new UTF8Encoding(false));

        AppLog.Write($"Diagnóstico: {list.Count} documentos en {(int)sw.Elapsed.TotalMinutes} min. Informe en {dir}");
        return new DiagnosticResult(dir, list.Count, sw.Elapsed);
    }

    private static void MarkDuplicates(List<Rec> list, CancellationToken ct)
    {
        foreach (var g in list.Where(r => r.Size > 0).GroupBy(r => r.Size).Where(g => g.Count() > 1))
        {
            var seen = new Dictionary<string, string>();
            foreach (var r in g)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var s = new FileStream(r.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    string h = Convert.ToHexString(SHA256.HashData(s));
                    if (seen.TryGetValue(h, out var first)) r.DuplicateOf = first;
                    else seen[h] = r.Rel;
                }
                catch { }
            }
        }
    }

    private static string TopScores(string path, string text, OrganizerConfig cfg)
    {
        string hay = DocumentAnalyzer.Normalize(Path.GetFileNameWithoutExtension(path) + " " + text);
        var scores = new List<(string Name, int Score)>();
        foreach (var cat in cfg.Categories)
        {
            int s = 0;
            foreach (var kv in cat.Keywords)
                if (kv.Key.Length > 0 && hay.Contains(kv.Key)) s += kv.Value;
            if (s > 0) scores.Add((cat.Name, s));
        }
        return string.Join(" | ", scores.OrderByDescending(x => x.Score).Take(3).Select(x => $"{x.Name}={x.Score}"));
    }

    private static string Snip(string text)
    {
        var s = Regex.Replace(text, @"\s+", " ").Trim();
        return s.Length > 400 ? s.Substring(0, 400) : s;
    }

    private static List<string> Tokens(string text)
    {
        var list = new List<string>();
        foreach (var t in Regex.Split(DocumentAnalyzer.Normalize(text), @"[^a-z]+"))
            if (t.Length >= 3 && !Stop.Contains(t)) list.Add(t);
        return list;
    }

    private static void AddTo(Dictionary<string, Agg> groups, string key, List<string> tokens)
    {
        if (!groups.TryGetValue(key, out var a)) groups[key] = a = new Agg();
        a.Docs++;
        var seenW = new HashSet<string>();
        var seenP = new HashSet<string>();
        for (int i = 0; i < tokens.Count; i++)
        {
            string w = tokens[i];
            if (w.Length >= 4 && seenW.Add(w))
            {
                a.Words.TryGetValue(w, out int cw);
                a.Words[w] = cw + 1;
            }
            if (i + 1 < tokens.Count)
            {
                string p = w + " " + tokens[i + 1];
                if (seenP.Add(p))
                {
                    if (a.Pairs.TryGetValue(p, out int cp)) a.Pairs[p] = cp + 1;
                    else if (a.Pairs.Count < MaxPairKeys) a.Pairs[p] = 1;
                }
            }
        }
    }

    private static string TopList(Dictionary<string, int> d, int n) =>
        string.Join(", ", d.Where(kv => kv.Value >= 2).OrderByDescending(kv => kv.Value).Take(n)
            .Select(kv => $"{kv.Key} ({kv.Value})"));

    private static string Csv(string? s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

    private static void WriteCsv(string dir, List<Rec> list)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Ruta,Carpeta1,Ext,TamanoKB,Modificado,Categoria,Confianza,Puntos,Via,Plantilla,OCR,CaracteresTexto,TopCategorias,Motivo,NotaLectura,DuplicadoDe");
        foreach (var r in list)
            sb.AppendLine(string.Join(",",
                Csv(r.Rel), Csv(r.Top), r.Ext, (r.Size / 1024).ToString(), r.Modified.ToString("yyyy-MM-dd"),
                Csv(r.Category), r.Confidence, r.Score.ToString(), r.Via,
                r.Template ? "Si" : "No", r.Ocr ? "Si" : "No", r.TextLen.ToString(),
                Csv(r.Top3), Csv(r.Reason), Csv(r.ReadNote), Csv(r.DuplicateOf)));
        File.WriteAllText(Path.Combine(dir, "documentos.csv"), sb.ToString(), new UTF8Encoding(true));
    }

    private static void WriteSummary(string dir, string folder, List<Rec> list,
        Dictionary<string, Agg> groups, OrganizerConfig cfg, TimeSpan elapsed)
    {
        var sb = new StringBuilder();
        long bytes = list.Sum(r => r.Size);
        sb.AppendLine("# Diagnóstico de documentos");
        sb.AppendLine();
        sb.AppendLine($"- Fecha: {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"- Carpeta analizada: {folder}");
        sb.AppendLine($"- Documentos: {list.Count} ({bytes / 1024.0 / 1024 / 1024:0.00} GB)");
        sb.AppendLine($"- Duración: {(int)elapsed.TotalMinutes} min {elapsed.Seconds} s");
        string ai = AiStats.Summary();
        if (ai.Length > 0) sb.AppendLine("- " + ai);
        sb.AppendLine($"- Configuración: MinScore={cfg.MinScore}, OCR={(cfg.UseOcr ? "sí" : "no")}, IA local={(cfg.UseLlm ? "sí" : "no")} (máx. {cfg.LlmMaxDocs} consultas nuevas por pasada), aprendizaje={(cfg.LearnFromCorrections ? "sí" : "no")} ({Learned.Count} correcciones aprendidas)");
        sb.AppendLine();

        sb.AppendLine("## Por categoría");
        sb.AppendLine("| Categoría | Docs | Plantillas | Alta | Media | Baja | Reglas | Aprendizaje | IA |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|---|");
        foreach (var g in list.GroupBy(r => r.Category).OrderBy(g => g.Key))
            sb.AppendLine($"| {g.Key} | {g.Count()} | {g.Count(r => r.Template)} | {g.Count(r => r.Confidence == "Alta")} | {g.Count(r => r.Confidence == "Media")} | {g.Count(r => r.Confidence == "Baja")} | {g.Count(r => r.Via == "reglas")} | {g.Count(r => r.Via == "aprendizaje")} | {g.Count(r => r.Via == "IA")} |");
        sb.AppendLine();
        sb.AppendLine($"Total: confianza Alta {list.Count(r => r.Confidence == "Alta")}, Media {list.Count(r => r.Confidence == "Media")}, Baja {list.Count(r => r.Confidence == "Baja")}; plantillas vacías {list.Count(r => r.Template)}; leídos con OCR {list.Count(r => r.Ocr)}.");
        sb.AppendLine();

        sb.AppendLine("## Por extensión");
        sb.AppendLine("| Extensión | Docs | GB | Sin texto | No legibles |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var g in list.GroupBy(r => r.Ext).OrderByDescending(g => g.Count()).Take(25))
            sb.AppendLine($"| {(g.Key.Length == 0 ? "(ninguna)" : g.Key)} | {g.Count()} | {g.Sum(r => r.Size) / 1024.0 / 1024 / 1024:0.00} | {g.Count(r => r.TextLen < 30 && r.ReadNote.Length == 0)} | {g.Count(r => r.ReadNote.Length > 0)} |");
        sb.AppendLine();

        var unread = list.Where(r => r.ReadNote.Length > 0).ToList();
        if (unread.Count > 0)
        {
            sb.AppendLine("## Documentos que no se pudieron leer (se usó solo el nombre)");
            foreach (var g in unread.GroupBy(r => r.Ext + " — " + r.ReadNote).OrderByDescending(g => g.Count()).Take(20))
                sb.AppendLine($"- {g.Key}: {g.Count()}");
            sb.AppendLine();
        }

        var dups = list.Where(r => r.DuplicateOf.Length > 0).ToList();
        sb.AppendLine("## Duplicados exactos");
        sb.AppendLine($"{dups.Count} documentos repetidos ({dups.Sum(r => r.Size) / 1024.0 / 1024:0.0} MB que se podrían liberar).");
        sb.AppendLine();

        sb.AppendLine("## Por año de modificación");
        sb.AppendLine(string.Join(", ", list.GroupBy(r => r.Modified.Year).OrderBy(g => g.Key).Select(g => $"{g.Key}: {g.Count()}")));
        sb.AppendLine();

        sb.AppendLine("## Carpetas de primer nivel (cómo estaban organizados originalmente)");
        sb.AppendLine("| Carpeta | Docs | Categorías principales |");
        sb.AppendLine("|---|---|---|");
        foreach (var g in list.GroupBy(r => r.Top).OrderByDescending(g => g.Count()).Take(40))
            sb.AppendLine($"| {g.Key} | {g.Count()} | {string.Join("; ", g.GroupBy(r => r.Category).OrderByDescending(x => x.Count()).Take(3).Select(x => $"{x.Key} ({x.Count()})"))} |");
        sb.AppendLine();

        sb.AppendLine("## Palabras y frases frecuentes");
        sb.AppendLine("Número de documentos del grupo en los que aparece cada término (primeros 3000 caracteres de cada documento).");
        sb.AppendLine();
        foreach (var key in groups.Keys.OrderBy(k => k == "DEBIL" ? "" : k))
        {
            var a = groups[key];
            string title = key == "DEBIL" ? "Pendientes o confianza baja" : key.Substring(4);
            sb.AppendLine($"### {title} ({a.Docs} documentos)");
            sb.AppendLine("Palabras: " + TopList(a.Words, 40));
            sb.AppendLine();
            sb.AppendLine("Frases de dos palabras: " + TopList(a.Pairs, 30));
            sb.AppendLine();
        }

        File.WriteAllText(Path.Combine(dir, "diagnostico.md"), sb.ToString(), new UTF8Encoding(true));
    }

    private static void WriteSamples(string dir, List<Rec> list, OrganizerConfig cfg)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Muestras de documentos");
        sb.AppendLine();

        var weak = list.Where(r => r.Category == cfg.PendingCategory || r.Confidence == "Baja" || r.Via == "IA").ToList();
        var weakSet = new HashSet<Rec>(weak);
        int step = Math.Max(1, (int)Math.Ceiling(weak.Count / 500.0));
        sb.AppendLine($"## Dudosos, en Pendientes o clasificados por la IA ({weak.Count} en total; se muestran {(weak.Count + step - 1) / step})");
        sb.AppendLine();
        for (int i = 0; i < weak.Count; i += step) Entry(sb, weak[i]);

        sb.AppendLine("## Muestra de documentos clasificados con confianza (hasta 8 por categoría)");
        sb.AppendLine();
        foreach (var g in list.Where(r => !weakSet.Contains(r)).GroupBy(r => r.Category).OrderBy(g => g.Key))
        {
            var arr = g.ToList();
            int st = Math.Max(1, arr.Count / 8);
            int shown = 0;
            for (int i = 0; i < arr.Count && shown < 8; i += st, shown++) Entry(sb, arr[i]);
        }

        File.WriteAllText(Path.Combine(dir, "muestras.md"), sb.ToString(), new UTF8Encoding(true));
    }

    private static void Entry(StringBuilder sb, Rec r)
    {
        sb.AppendLine($"### {r.Rel}");
        sb.AppendLine($"- Categoría: {r.Category} | Confianza: {r.Confidence} | Puntos: {r.Score} | Vía: {r.Via}");
        if (r.Top3.Length > 0) sb.AppendLine($"- Puntajes: {r.Top3}");
        sb.AppendLine($"- Motivo: {r.Reason}");
        if (r.ReadNote.Length > 0) sb.AppendLine($"- Lectura: {r.ReadNote}");
        sb.AppendLine($"- Texto inicial: {(r.Snippet.Length > 0 ? r.Snippet : "(sin texto)")}");
        sb.AppendLine();
    }
}
