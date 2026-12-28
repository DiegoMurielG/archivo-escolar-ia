namespace ArchivoEscolar.Core;

public record AutoResult(int Moved, int Left, int Failed, string BatchId);

public static class AutoOrganizer
{
    public static bool IsReady(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch { return false; }
    }

    public static List<Proposal> SelectSafe(IEnumerable<Proposal> plan, OrganizerConfig cfg) =>
        plan.Where(p => p.DuplicateOf == null
                     && p.Approved
                     && !p.IsTrash
                     && p.Category != cfg.PendingCategory
                     && p.Confidence != "Baja"
                     && IsReady(p.SourcePath)).ToList();

    public static AutoResult Run(Organizer organizer, CancellationToken ct)
    {
        var cfg = OrganizerConfig.Current;
        var plan = organizer.BuildPlan(null, ct);
        int candidates = plan.Count(p => p.DuplicateOf == null);
        var safe = SelectSafe(plan, cfg);
        if (safe.Count == 0) return new AutoResult(0, candidates, 0, "");

        var summary = organizer.Apply(safe, null, ct, false);
        AppLog.Write($"Organización automática: {summary.Moved} movidos, {summary.Errors} con error, {candidates - summary.Moved} esperan revisión.");
        return new AutoResult(summary.Moved, candidates - summary.Moved, summary.Errors, summary.BatchId);
    }
}
