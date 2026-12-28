using ArchivoEscolar.Core;

string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "TrabajoEscolar");
var org = new Organizer(root);
string cmd = args.Length > 0 ? args[0] : "plan";

if (cmd == "undo")
{
    Console.WriteLine($"Archivos restaurados: {org.UndoLast()}");
    return;
}

var plan = org.BuildPlan();
foreach (var p in plan)
{
    string dest = p.DuplicateOf != null
        ? $"DUPLICADO de {p.DuplicateOf} (no se mueve)"
        : Path.GetRelativePath(root, org.DestinationFolder(p));
    Console.WriteLine($"{p.FileName,-40} -> {dest}");
}

if (cmd == "apply")
{
    var s = org.Apply(plan);
    Console.WriteLine($"\nMovidos: {s.Moved} | Duplicados sin mover: {s.SkippedDuplicates} | Errores: {s.Errors}");
}
else Console.WriteLine("\n(Vista previa. Usa 'apply' para mover o 'undo' para deshacer.)");