using System.Globalization;
using Strapontin.Core;

namespace Strapontin.Services;

/// Textes affichés : tailles, durées, dates, en français.
public static class Format
{
    public static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    /// « 345 Ko », « 12,3 Mo », « 1,23 Go » (unités décimales, comme le Finder).
    public static string Size(long n)
    {
        if (n < 1000) return n == 1 ? "1 octet" : $"{n} octets";
        string[] units = ["Ko", "Mo", "Go", "To", "Po"];
        double v = n;
        var u = -1;
        while (v >= 1000 && u < units.Length - 1) { v /= 1000; u++; }
        var digits = u switch { 0 => 0, 1 => 1, _ => 2 };
        return v.ToString("N" + digits, Fr).Replace(' ', ' ').Replace(' ', ' ') + " " + units[u];
    }

    /// Temps restant lisible (« 1 h 05 », « 12 min »), vide si inconnu.
    public static string Eta(long s)
    {
        if (s <= 0 || s >= 8_640_000) return "";
        return s >= 3600 ? $"{s / 3600} h {s % 3600 / 60:00}" : $"{Math.Max(1, s / 60)} min";
    }

    /// « 1:02:03 », « 4:05 ».
    public static string Clock(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var t = (long)seconds;
        return t >= 3600 ? $"{t / 3600}:{t % 3600 / 60:00}:{t % 60:00}" : $"{t / 60}:{t % 60:00}";
    }

    /// « 2 h 05 », « 45 min ».
    public static string? Minutes(int? n) => n is { } m ? (m >= 60 ? $"{m / 60} h {m % 60:00}" : $"{m} min") : null;

    /// « 12 mars 2024 » depuis « 2024-03-12 ».
    public static string? Date(string? iso) =>
        iso != null && DateTime.TryParseExact(iso, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("d MMM yyyy", Fr) : null;

    /// « 1× », « 1,25× », « 0,75× ».
    public static string Speed(double v) => v.ToString("0.##", Fr) + "×";

    /// « 42 % · 3,2 Mo/s · 5 min », ou l'état (« En pause · 42 % », « En attente de sources »…).
    public static string StatusLine(this DownloadEntry e)
    {
        var pct = $"{(int)Math.Floor(e.Progress * 100)} %";
        return e.Phase switch
        {
            DownloadPhase.Done => "Terminé",
            DownloadPhase.Downloading when e.Dlspeed > 0 =>
                string.Join(" · ", new[] { pct, $"{Size(e.Dlspeed)}/s", Eta(e.Eta) }.Where(x => x.Length > 0)),
            DownloadPhase.Metadata => e.Phase.Label(),
            _ => $"{e.Phase.Label()} · {pct}",
        };
    }
}

/// Textes d'un épisode.
public static class EpisodeText
{
    public static string Meta(EpisodeInfo? info) =>
        string.Join(" · ", new[] { Format.Date(info?.AirDate), Format.Minutes(info?.Runtime) }.OfType<string>());

    public static string Title(EpisodeInfo? info, MediaFile? file, int episode)
    {
        foreach (var t in new[] { info?.Name, file?.EpisodeTitle })
            if (!string.IsNullOrEmpty(t)) return t;
        return $"Épisode {episode}";
    }
}
