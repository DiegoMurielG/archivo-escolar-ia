using System.Text.Json;
using System.Text.RegularExpressions;

namespace ArchivoEscolar.Core;

public class LearnedExample
{
    public string Tokens { get; set; } = "";
    public string Category { get; set; } = "";
    public string Ext { get; set; } = "";
    public int Count { get; set; } = 1;
}

public static class Learned
{
    private static readonly object Lock = new();
    private static List<LearnedExample>? _items;
    private static Dictionary<LearnedExample, HashSet<string>> _sets = new();
    private const double Threshold = 0.75;
    private const int MaxItems = 5000;

    private static string FilePath => Path.Combine(OrganizerConfig.AppDataDir, "aprendizaje.json");

    public static int Count { get { lock (Lock) { return Items().Count; } } }

    private static List<LearnedExample> Items()
    {
        if (_items != null) return _items;
        try
        {
            List<LearnedExample>? loaded = null;
            if (File.Exists(FilePath))
                loaded = JsonSerializer.Deserialize<List<LearnedExample>>(File.ReadAllText(FilePath));
            _items = loaded ?? new List<LearnedExample>();
        }
        catch (Exception ex)
        {
            AppLog.Write("No se pudo leer el aprendizaje", ex);
            _items = new List<LearnedExample>();
        }
        _sets = _items.ToDictionary(e => e, e => ToSet(e.Tokens));
        return _items;
    }

    public static string MakeSignature(string path, string text)
    {
        var tokens = new SortedSet<string>(StringComparer.Ordinal);
        string name = DocumentAnalyzer.Normalize(Path.GetFileNameWithoutExtension(path));
        foreach (var t in Regex.Split(name, @"[^a-z]+"))
            if (t.Length >= 2) tokens.Add("n:" + t);

        string head = DocumentAnalyzer.Normalize(text.Length > 400 ? text.Substring(0, 400) : text);
        int added = 0;
        foreach (var t in Regex.Split(head, @"[^a-z]+"))
        {
            if (t.Length < 4 || tokens.Contains("t:" + t)) continue;
            tokens.Add("t:" + t);
            if (++added >= 30) break;
        }
        return string.Join(" ", tokens);
    }

    public static (string Category, double Sim)? Find(string signature, string ext)
    {
        if (signature.Length == 0) return null;
        lock (Lock)
        {
            var items = Items();
            if (items.Count == 0) return null;
            var set = ToSet(signature);
            double best = 0;
            LearnedExample? bestEx = null;
            foreach (var e in items)
            {
                if (!string.Equals(e.Ext, ext, StringComparison.OrdinalIgnoreCase)) continue;
                double sim = Jaccard(set, _sets[e]);
                if (sim > best || (sim == best && bestEx != null && e.Count > bestEx.Count))
                { best = sim; bestEx = e; }
            }
            return bestEx != null && best >= Threshold ? (bestEx.Category, best) : null;
        }
    }

    public static int RecordCorrections(IEnumerable<Proposal> plan)
    {
        int n = 0;
        lock (Lock)
        {
            var items = Items();
            foreach (var p in plan)
            {
                if (p.DuplicateOf != null || p.IsTrash || p.Signature.Length == 0) continue;
                if (p.Category == p.OriginalCategory) continue;

                string ext = Path.GetExtension(p.FileName).ToLowerInvariant();
                var set = ToSet(p.Signature);
                var existing = items.FirstOrDefault(e => e.Ext == ext && Jaccard(set, _sets[e]) >= 0.95);
                if (existing != null) { existing.Category = p.Category; existing.Count++; }
                else
                {
                    var ex = new LearnedExample { Tokens = p.Signature, Category = p.Category, Ext = ext };
                    items.Add(ex);
                    _sets[ex] = set;
                }
                n++;
            }
            while (items.Count > MaxItems) { _sets.Remove(items[0]); items.RemoveAt(0); }
            if (n > 0) Save(items);
        }
        return n;
    }

    public static void Clear()
    {
        lock (Lock)
        {
            _items = new List<LearnedExample>();
            _sets = new Dictionary<LearnedExample, HashSet<string>>();
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
        }
    }

    private static void Save(List<LearnedExample> items)
    {
        try
        {
            Directory.CreateDirectory(OrganizerConfig.AppDataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) { AppLog.Write("No se pudo guardar el aprendizaje", ex); }
    }

    private static HashSet<string> ToSet(string tokens) =>
        new(tokens.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    private static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        int inter = a.Count(x => b.Contains(x));
        return (double)inter / (a.Count + b.Count - inter);
    }
}
