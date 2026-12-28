using System.Text;

namespace ArchivoEscolar.Core;

public static class AppLog
{
    private static readonly object Lock = new();
    private static string Dir => Path.Combine(OrganizerConfig.AppDataDir, "logs");
    public static string FilePath => Path.Combine(Dir, "app.log");

    public static void Write(string message, Exception? ex = null)
    {
        try
        {
            lock (Lock)
            {
                Directory.CreateDirectory(Dir);
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                    File.Move(FilePath, Path.Combine(Dir, "app_anterior.log"), true);
                File.AppendAllText(FilePath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}" + (ex != null ? "\n" + ex : "") + "\n\n",
                    new UTF8Encoding(false));
            }
        }
        catch { }
    }
}
