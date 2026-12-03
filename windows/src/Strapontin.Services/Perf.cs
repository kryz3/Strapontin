using System.Diagnostics;

namespace Strapontin.Services;

/// Chronométrage des chargements : écrit « PERF <étape> <ms> » sur la sortie standard si STRAPONTIN_PERF est défini.
public static class Perf
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("STRAPONTIN_PERF") != null;
    static readonly long Launch = Stopwatch.GetTimestamp();
    static readonly HashSet<string> Done = [];

    public static long Now => Stopwatch.GetTimestamp();

    public static void Log(string label, long since)
    {
        if (!Enabled) return;
        Console.WriteLine($"PERF {label} {(long)Stopwatch.GetElapsedTime(since).TotalMilliseconds}");
    }

    /// Une seule fois par étape (ex. premier affichage de l'accueil).
    public static void Once(string label)
    {
        if (!Enabled) return;
        lock (Done) if (!Done.Add(label)) return;
        Log(label, Launch);
    }
}
