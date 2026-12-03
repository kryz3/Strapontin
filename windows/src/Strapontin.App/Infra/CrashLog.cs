namespace Strapontin.App;

/// Les exceptions que rien n'a rattrapées : Logs\crash.log (les 200 derniers Ko), et le journal de la copie d'essai.
static class CrashLog
{
    static readonly string FilePath = Path.Combine(AppPaths.Logs, "crash.log");
    static readonly Lock Gate = new();

    public static void Write(string kind, Exception? e)
    {
        var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{kind}] {e}{Environment.NewLine}";
        Essai.Say($"exception non rattrapée ({kind}) : {e}");
        lock (Gate)
        {
            try
            {
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 200_000)
                    File.WriteAllText(FilePath, File.ReadAllText(FilePath)[^100_000..]);
                File.AppendAllText(FilePath, text);
            }
            catch (Exception) { }
        }
    }
}
