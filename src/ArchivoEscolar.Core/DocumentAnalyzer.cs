using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;

namespace ArchivoEscolar.Core;

public record AnalysisResult(
    string FileName,
    string Category,
    int Score,
    bool IsEmptyTemplate,
    string Confidence,
    string Reason,
    string Signature = "");

public record ExtractedDoc(string Text, int DataRows, string ReadNote, bool UsedOcr);

public static class AiStats
{
    private static int _llmCalls, _llmCached, _ocrCalls;
    private static long _llmMs, _ocrMs;

    public static void Reset()
    {
        _llmCalls = 0; _llmCached = 0; _ocrCalls = 0;
        _llmMs = 0; _ocrMs = 0;
    }

    public static void AddLlm(long ms) { Interlocked.Increment(ref _llmCalls); Interlocked.Add(ref _llmMs, ms); }
    public static void AddLlmCached() => Interlocked.Increment(ref _llmCached);
    public static void AddOcr(long ms) { Interlocked.Increment(ref _ocrCalls); Interlocked.Add(ref _ocrMs, ms); }

    public static string Summary()
    {
        var parts = new List<string>();
        if (_llmCalls > 0) parts.Add($"IA local: {_llmCalls} consultas, {_llmMs / 1000.0 / _llmCalls:0.0} s en promedio");
        if (_llmCached > 0) parts.Add($"{_llmCached} respuestas de la IA ya recordadas");
        if (_ocrCalls > 0) parts.Add($"OCR: {_ocrCalls} documentos, {_ocrMs / 1000.0 / _ocrCalls:0.0} s en promedio");
        return string.Join(". ", parts);
    }
}

public static class DocumentAnalyzer
{
    private const int MaxChars = 20000;

    public static Func<string, int, string?>? OcrProvider { get; set; }

    private static readonly HashSet<string> ImageExts = new() { ".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp" };

    public static Func<string, string, IReadOnlyList<string>, IReadOnlyList<string>, int?>? LlmProvider { get; set; }

    private static readonly object OcrLock = new();
    private static readonly object LlmLock = new();

    private static string? CallOcr(string path, int pages)
    {
        var provider = OcrProvider;
        if (provider == null) return null;
        lock (OcrLock)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { return provider(path, pages); }
            catch (Exception ex) { AppLog.Write("OCR falló: " + path, ex); return null; }
            finally { AiStats.AddOcr(sw.ElapsedMilliseconds); }
        }
    }

    private static int? CallLlm(string fileName, string text, IReadOnlyList<string> names, IReadOnlyList<string> hints)
    {
        var provider = LlmProvider;
        if (provider == null) return null;
        lock (LlmLock)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { return provider(fileName, text, names, hints); }
            catch (Exception ex) { AppLog.Write("La IA falló con: " + fileName, ex); return null; }
            finally { AiStats.AddLlm(sw.ElapsedMilliseconds); }
        }
    }

    private static int _llmUsed;
    public static void ResetLlmBudget() => Interlocked.Exchange(ref _llmUsed, 0);

    private static AnalysisResult TryLlm(string path, ExtractedDoc doc, OrganizerConfig cfg,
        AnalysisResult basic, AnalysisCache? cache, long size, long mtime)
    {
        try
        {
            var options = cfg.Categories.Where(c => c.Keywords.Count > 0).ToList();
            if (options.Count == 0 || LlmProvider == null) return basic;

            string sig = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                            Encoding.UTF8.GetBytes(string.Join("|", options.Select(c => c.Name + ":" + c.Description)) + "|prompt2")))[..16];

            int? idx = cache?.GetLlm(path, size, mtime, sig);
            if (idx != null) AiStats.AddLlmCached();
            if (idx == null)
            {
                if (Interlocked.Increment(ref _llmUsed) > cfg.LlmMaxDocs) return basic;
                var names = options.Select(c => c.Name).ToList();
                var hints = options.Select(c => !string.IsNullOrWhiteSpace(c.Description)
                                            ? c.Description
                                            : "palabras típicas: " + string.Join(", ", c.Keywords.OrderByDescending(k => k.Value).Take(6).Select(k => k.Key))).ToList();
                idx = CallLlm(Path.GetFileName(path), doc.Text, names, hints);
                if (idx == null) return basic;
                cache?.PutLlm(path, size, mtime, sig, idx.Value);
            }
            if (idx.Value < 0 || idx.Value >= options.Count) return basic;
            return new AnalysisResult(basic.FileName, options[idx.Value].Name, basic.Score,
                basic.IsEmptyTemplate, "Media", "Sugerido por IA local (NPU)");
        }
        catch { return basic; }
    }

    public static AnalysisResult Analyze(string path, OrganizerConfig? config = null, AnalysisCache? cache = null)
    {
        var cfg = config ?? OrganizerConfig.Current;
        bool ocr = cfg.UseOcr && OcrProvider != null;
        ExtractedDoc? doc = null;
        long size = 0, mtime = 0;

        if (cache != null)
        {
            try
            {
                var fi = new FileInfo(path);
                size = fi.Length;
                mtime = fi.LastWriteTimeUtc.Ticks;
                doc = cache.Get(path, size, mtime, ocr);
            }
            catch { }
        }

        if (doc == null)
        {
            doc = Extract(path, cfg);
            if (cache != null && doc.ReadNote.Length == 0 && (doc.Text.Trim().Length > 0 || !ocr))
            {
                try { cache.Put(path, size, mtime, ocr, doc); } catch { }
            }
        }

        string ext = Path.GetExtension(path).ToLowerInvariant();
        string sig = Learned.MakeSignature(path, doc.Text);
        var result = Classify(path, doc, cfg) with { Signature = sig };

        if (cfg.LearnFromCorrections)
        {
            var hit = Learned.Find(sig, ext);
            if (hit != null && cfg.Categories.Any(c => c.Name == hit.Value.Category))
                return result with { Category = hit.Value.Category, Confidence = "Alta", Reason = "Aprendido de tus correcciones" };
        }

        if (result.Category == cfg.PendingCategory && cfg.UseLlm && LlmProvider != null
            && doc.Text.Trim().Length >= 30)
            result = TryLlm(path, doc, cfg, result, cache, size, mtime) with { Signature = sig };

        return result;
    }

    public static ExtractedDoc Extract(string path, OrganizerConfig cfg)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string text = "";
        int dataRows = -1;
        string readNote = "";
        bool usedOcr = false;

        try
        {
            switch (ext)
            {
                case ".pdf":
                    text = ReadPdf(path);
                    if (cfg.UseOcr && OcrProvider != null && text.Trim().Length < 40)
                    {
                        string? o = CallOcr(path, Math.Max(1, cfg.OcrMaxPages));
                        if (!string.IsNullOrWhiteSpace(o)) { text = o; usedOcr = true; }
                    }
                    break;
                case ".docx": text = ReadWord(path); break;
                case ".xlsx": (text, dataRows) = ReadExcel(path); break;
                case ".xls": (text, dataRows) = ReadLegacyExcel(path); break;
                case ".pptx": text = ReadPowerPoint(path); break;
                case ".txt":
                case ".csv":
                case ".md": text = ReadPlain(path); break;
                default:
                    if (ImageExts.Contains(ext) && cfg.UseOcr && OcrProvider != null)
                    {
                        string? o = CallOcr(path, 1);
                        if (!string.IsNullOrWhiteSpace(o)) { text = o; usedOcr = true; }
                        else readNote = "No se pudo leer el texto de la imagen; se usó el nombre del archivo";
                    }
                    else readNote = "Solo se pudo usar el nombre del archivo";
                    break;
            }
        }
        catch (Exception)
        {
            text = ""; dataRows = -1; usedOcr = false;
            readNote = "No se pudo leer el contenido; se usó el nombre del archivo";
        }
        return new ExtractedDoc(text, dataRows, readNote, usedOcr);
    }

    public static AnalysisResult Classify(string path, ExtractedDoc doc, OrganizerConfig cfg)
    {
        string pending = cfg.PendingCategory;
        string name = Path.GetFileName(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string text = doc.Text;
        string readNote = doc.ReadNote;
        bool usedOcr = doc.UsedOcr;

        string haystack = Normalize(Path.GetFileNameWithoutExtension(path) + " " + text);
        string best = pending;
        int bestScore = 0, second = 0;
        string reason = "Sin coincidencias claras";

        foreach (var cat in cfg.Categories)
        {
            int score = 0;
            var hits = new List<string>();
            foreach (var kv in cat.Keywords)
                if (kv.Key.Length > 0 && haystack.Contains(kv.Key)) { score += kv.Value; hits.Add(kv.Key); }

            if (score > bestScore)
            {
                second = bestScore; bestScore = score; best = cat.Name;
                reason = "Coincide con: " + string.Join(", ", hits);
            }
            else if (score > second) second = score;
        }

        if (usedOcr) reason += " (texto leído con OCR)";
        bool nameOnly = readNote.Length > 0;
        bool empty = !nameOnly && DetectEmptyTemplate(haystack, text, ext, doc.DataRows);

        if (bestScore < cfg.MinScore || bestScore == second)
            return new(name, pending, bestScore, empty, "Baja", nameOnly ? readNote : reason);

        string confidence = nameOnly ? "Baja" : usedOcr ? "Media" : (bestScore - second >= 3 ? "Alta" : "Media");
        return new(name, best, bestScore, empty, confidence, nameOnly ? readNote + ". " + reason : reason);
    }

    private static bool DetectEmptyTemplate(string norm, string raw, string ext, int dataRows)
    {
        if (ext == ".xls" || ext == ".xlsx") return dataRows == 0;
        bool blanks = raw.Contains("____");
        bool marked = norm.Contains(" formato") || norm.StartsWith("formato");
        return blanks || (marked && raw.Contains("FORMATO"));
    }

    private static string ReadPdf(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var pdf = PdfDocument.Open(stream);
        var sb = new StringBuilder();
        foreach (var page in pdf.GetPages())
        {
            sb.AppendLine(page.Text);
            if (sb.Length >= MaxChars) break;
        }
        return sb.ToString();
    }

    private static string ReadWord(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var doc = WordprocessingDocument.Open(stream, false);
        string text = doc.MainDocumentPart?.Document?.Body?.InnerText ?? "";
        return text.Length > MaxChars ? text[..MaxChars] : text;
    }

    private static (string Text, int DataRows) ReadExcel(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var wb = new XLWorkbook(stream);
        var sb = new StringBuilder();
        int dataRows = 0;
        foreach (var ws in wb.Worksheets)
        {
            sb.AppendLine(ws.Name);
            var used = ws.RangeUsed();
            if (used == null) continue;
            int headerRows = 0;
            foreach (var row in used.Rows())
            {
                string line = string.Join(" ", row.CellsUsed().Select(c => c.GetString()));
                if (string.IsNullOrWhiteSpace(line)) continue;
                sb.AppendLine(line);
                if (sb.Length >= MaxChars) break;
                headerRows++;
            }
            dataRows += Math.Max(0, headerRows - 2);
        }
        return (sb.ToString(), dataRows);
    }

    private static (string Text, int DataRows) ReadLegacyExcel(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var wb = new NPOI.HSSF.UserModel.HSSFWorkbook(stream);
        var sb = new StringBuilder();
        int dataRows = 0;

        for (int s = 0; s < wb.NumberOfSheets; s++)
        {
            var sheet = wb.GetSheetAt(s);
            sb.AppendLine(sheet.SheetName);
            int nonEmpty = 0;

            for (int r = sheet.FirstRowNum; r <= sheet.LastRowNum; r++)
            {
                var row = sheet.GetRow(r);
                if (row == null) continue;

                var cells = new List<string>();
                foreach (var cell in row.Cells)
                {
                    string v = cell.CellType == NPOI.SS.UserModel.CellType.String
                        ? cell.StringCellValue
                        : cell.ToString() ?? "";
                    if (!string.IsNullOrWhiteSpace(v)) cells.Add(v);
                }
                if (cells.Count == 0) continue;

                sb.AppendLine(string.Join(" ", cells));
                nonEmpty++;
                if (sb.Length >= MaxChars) break;
            }
            dataRows += Math.Max(0, nonEmpty - 2);
            if (sb.Length >= MaxChars) break;
        }
        return (sb.ToString(), dataRows);
    }

    private static string ReadPowerPoint(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var doc = PresentationDocument.Open(stream, false);
        var sb = new StringBuilder();
        var ids = doc.PresentationPart?.Presentation?.SlideIdList?
            .ChildElements.OfType<DocumentFormat.OpenXml.Presentation.SlideId>();
        if (ids != null)
        {
            foreach (var id in ids)
            {
                var part = (SlidePart)doc.PresentationPart!.GetPartById(id.RelationshipId!.Value!);
                sb.AppendLine(part.Slide.InnerText);
                if (sb.Length >= MaxChars) break;
            }
        }
        return sb.Length > MaxChars ? sb.ToString(0, MaxChars) : sb.ToString();
    }

    private static string ReadPlain(string path)
    {
        using var sr = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        var buf = new char[MaxChars];
        int n = sr.Read(buf, 0, buf.Length);
        return new string(buf, 0, n);
    }

    public static string Normalize(string s)
    {
        string d = s.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (char c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c == '_' || c == '-' ? ' ' : c);
        return sb.ToString();
    }
}
