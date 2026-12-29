using System.Text.Encodings.Web;
using System.Text.Json;

namespace ArchivoEscolar.Core;

public class CategoryRule
{
    public string Name { get; set; } = "";
    public Dictionary<string, int> Keywords { get; set; } = new();

    public string Description { get; set; } = "";
}

public class OrganizerConfig
{
    public string Notes { get; set; } =
        "Palabras clave en minúsculas y sin acentos. Cada coincidencia suma su peso a la categoría. " +
        "Si ninguna categoría llega a MinScore, o dos empatan, el documento va a PendingCategory.";
    public int MinScore { get; set; } = 3;
    public string PendingCategory { get; set; } = "10 Pendientes de revisión";
    public bool TemplatesInSubfolder { get; set; } = true;
    public string TemplatesFolderName { get; set; } = "Plantillas";
    public bool GroupByYear { get; set; } = false;
    public bool UseOcr { get; set; } = true;
    public bool UseCache { get; set; } = true;
    public bool UseLlm { get; set; } = true;
    public const string TrashCategory = "Papelera";
    public bool BackupBeforeOrganize { get; set; } = false;
    public string BackupFolder { get; set; } = "";
    public bool TrashOldFiles { get; set; } = false;
    public int TrashUpToYear { get; set; } = 2005;
    public int TrashRetentionDays { get; set; } = 30;
    public int LlmMaxDocs { get; set; } = 500;
    public int OcrMaxPages { get; set; } = 1;
    public bool LearnFromCorrections { get; set; } = true;
    public int DebugDelayMs { get; set; } = 0;
    public bool AutoOrganize { get; set; } = false;
    public int AutoOrganizeQuietSeconds { get; set; } = 30;
    public List<CategoryRule> Categories { get; set; } = new();

    private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    public static string AppDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ArchivoEscolarIA");
    public static string ConfigPath => Path.Combine(AppDataDir, "configuracion.json");
    public static string? LastLoadError { get; private set; }

    private static OrganizerConfig? _current;
    private static readonly object Lock = new();

    public static OrganizerConfig Current
    {
        get { lock (Lock) { return _current ??= LoadAtStartup(); } }
    }

    public List<string> AllCategoryNames()
    {
        var l = Categories.Select(c => c.Name).ToList();
        if (!l.Contains(PendingCategory)) l.Add(PendingCategory);
        if (!l.Contains(TrashCategory)) l.Add(TrashCategory);
        return l;
    }

    public string ToJson() => JsonSerializer.Serialize(this, Opts);

    public void Save()
    {
        Directory.CreateDirectory(AppDataDir);
        File.WriteAllText(ConfigPath, ToJson());
    }

    private static OrganizerConfig LoadAtStartup()
    {
        if (File.Exists(ConfigPath))
        {
            try { return Read(ConfigPath); }
            catch (Exception ex)
            {
                LastLoadError = ex.Message;
                AppLog.Write("El archivo de reglas no se pudo leer", ex);
                return Default();
            }
        }
        var d = Default();
        d.Save();
        return d;
    }

    public static OrganizerConfig Read(string path)
    {
        var c = JsonSerializer.Deserialize<OrganizerConfig>(File.ReadAllText(path), Opts);
        if (c == null || c.Categories.Count == 0)
            throw new InvalidDataException("El archivo no contiene categorías.");
        foreach (var cat in c.Categories)
        {
            var fixedKw = new Dictionary<string, int>();
            foreach (var kv in cat.Keywords)
                fixedKw[DocumentAnalyzer.Normalize(kv.Key).Trim()] = kv.Value;
            cat.Keywords = fixedKw;
        }
        if (c.MinScore < 1) c.MinScore = 1;
        if (string.IsNullOrWhiteSpace(c.PendingCategory)) c.PendingCategory = "10 Pendientes de revisión";
        FillDescriptions(c);
        return c;
    }

    public static void Reload()
    {
        var c = Read(ConfigPath);
        lock (Lock) { _current = c; }
        LastLoadError = null;
    }

    public static void Import(string path)
    {
        var c = Read(path);
        c.Save();
        lock (Lock) { _current = c; }
        LastLoadError = null;
    }

    public OrganizerConfig Clone() =>
        JsonSerializer.Deserialize<OrganizerConfig>(ToJson(), Opts)!;

    public static void SetCurrent(OrganizerConfig c)
    {
        foreach (var cat in c.Categories)
        {
            var fixedKw = new Dictionary<string, int>();
            foreach (var kv in cat.Keywords)
            {
                string key = DocumentAnalyzer.Normalize(kv.Key).Trim();
                if (key.Length > 0) fixedKw[key] = kv.Value;
            }
            cat.Keywords = fixedKw;
        }
        if (c.MinScore < 1) c.MinScore = 1;
        c.Save();
        lock (Lock) { _current = c; }
        LastLoadError = null;
    }

    public static void ResetToDefault()
    {
        var d = Default();
        d.Save();
        lock (Lock) { _current = d; }
        LastLoadError = null;
    }

    private static CategoryRule C(string name, params (string, int)[] kw) =>
        new() { Name = name, Keywords = kw.ToDictionary(k => k.Item1, k => k.Item2) };

    private static OrganizerConfig DefaultRaw() => new()
    {
        Categories = new List<CategoryRule>
        {
            C("01 Planeación educativa", ("planeacion", 3), ("aprendizaje esperado", 3), ("campo formativo", 2), ("programa analitico", 3), ("proyecto", 1)),
            C("02 Gestión administrativa", ("oficio", 5), ("circular", 5), ("asunto", 1), ("atentamente", 1), ("solicitud", 2), ("padres de familia", 1)),
            C("03 Personal docente", ("personal docente", 2), ("seguimiento docente", 3), ("plantilla docente", 3)),
            C("04 Alumnado", ("lista de asistencia", 4), ("concentrado de evaluacion", 4), ("evaluacion", 2), ("alumno", 1), ("boleta", 2), ("calificacion", 2)),
            C("05 Consejo Técnico Escolar", ("consejo tecnico", 4), ("cte", 3), ("orden del dia", 2), ("acta", 1)),
            C("06 Supervisión escolar", ("visita al aula", 4), ("supervision", 2), ("zona", 1), ("requerimiento", 2)),
            C("07 Calendarios y actividades", ("calendario", 4), ("vacaciones", 1), ("evento", 2), ("actividades del mes", 2)),
            C("08 Informes y estadísticas", ("informe estadistico", 4), ("estadistic", 2), ("concentrado", 2), ("indicador", 1), ("matricula", 1)),
            C("09 Plantillas y formatos")
        }
    };

    public static OrganizerConfig Default()
    {
        var c = DefaultRaw();
        FillDescriptions(c);
        return c;
    }

    private static readonly Dictionary<string, string> DefaultDescriptions = new()
    {
        ["01"] = "Planeaciones didácticas, secuencias didácticas, programas analíticos y proyectos de los docentes",
        ["02"] = "Oficios, circulares, solicitudes, avisos a padres de familia y trámites administrativos de la escuela",
        ["03"] = "Asuntos del personal docente: guardias, comisiones, horarios, plantilla y seguimiento a los maestros",
        ["04"] = "Información de los alumnos: listas, asistencia, calificaciones, evaluaciones, boletas y resultados de pruebas",
        ["05"] = "Consejo Técnico Escolar: reuniones de maestros, minutas, actas, acuerdos, ruta de mejora y orden del día",
        ["06"] = "Supervisión escolar: visitas y observaciones de clase, requerimientos y comunicados de la supervisión",
        ["07"] = "Calendarios, ceremonias, efemérides, festivales y programas de actividades del ciclo escolar",
        ["08"] = "Informes, estadísticas, matrícula, indicadores y concentrados de datos de la escuela"
    };

    public static void FillDescriptions(OrganizerConfig c)
    {
        foreach (var cat in c.Categories)
            if (string.IsNullOrWhiteSpace(cat.Description) && cat.Name.Length >= 2
                && DefaultDescriptions.TryGetValue(cat.Name.Substring(0, 2), out var d))
                cat.Description = d;
    }
}
