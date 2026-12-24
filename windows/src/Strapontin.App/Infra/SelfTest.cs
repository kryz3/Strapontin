using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Strapontin.App.Player;
using Strapontin.Mpv;

namespace Strapontin.App;

/// Contrôles lancés par la CI, comme `--selftest` sur Mac. Résultat sur la sortie standard et dans Logs\selftest.log.
static class SelfTest
{
    static readonly string LogFile = Path.Combine(AppPaths.Logs, "selftest.log");

    public static void Say(string line)
    {
        Console.WriteLine(line);
        try { File.AppendAllText(LogFile, line + Environment.NewLine); } catch (IOException) { }
    }

    /// « Strapontin --selftest fichier.mkv » : libmpv embarqué ouvre bien une vidéo (sans fenêtre : vo=null).
    public static int Headless(string path)
    {
        try { File.Delete(LogFile); } catch (IOException) { }
        if (!HeadlessMpv.Available) { Say("SELFTEST ÉCHEC : libmpv-2.dll introuvable"); return 1; }
        using var done = new ManualResetEventSlim();
        string? result = null;
        var p = new MpvPlayer(AppSettings.Shared.PlayerOptions with { HighQuality = false }, vo: "null");
        p.Duration += d =>
        {
            if (d <= 0) return;
            p.Get("video-codec", codec => p.Get("video-params/pixelformat", format =>
            {
                result = $"SELFTEST OK durée={d.ToString(CultureInfo.InvariantCulture)}s codec={codec ?? "?"} format={format ?? "?"}";
                done.Set();
            }));
        };
        p.Load(path, 0);
        var ok = done.Wait(TimeSpan.FromSeconds(30));
        Say(ok ? result! : "SELFTEST ÉCHEC : délai dépassé");
        p.Destroy();
        return ok ? 0 : 1;
    }

    /// « Strapontin --selftest-window fichier.mkv » : la vraie fenêtre de lecture (mpv gpu-next dans la fenêtre vidéo,
    /// contrôles WinUI par-dessus). Lit quelques secondes, vérifie que le temps avance, reste ouverte pour une capture
    /// d'écran, puis quitte. Code de sortie dans `Exit`.
    public static void Window(string path, double hold)
    {
        try { File.Delete(LogFile); } catch (IOException) { }
        var s = new PlayerSurface("Strapontin · autotest");
        var time = new TextBlock { Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), FontSize = 28, Margin = new Thickness(32) };
        var panel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(24), Padding = new Thickness(16), CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xB0, 0x10, 0x10, 0x14)),
            Children =
            {
                new TextBlock { Text = "Contrôles WinUI par-dessus la vidéo", Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), FontSize = 20 },
                time,
                new Slider { Minimum = 0, Maximum = 100, Value = 30, Width = 420, HorizontalAlignment = HorizontalAlignment.Left },
            },
        };
        s.Overlay.Root.Children.Add(panel);
        double last = 0;
        var started = DateTime.UtcNow;
        string vo = "?";
        s.Mpv.Time += t =>
        {
            last = t;
            time.Text = $"{t:0.0} s";
        };
        s.Mpv.VideoReconfig += () => s.Mpv.Get("current-vo", v => vo = v ?? "?");
        s.Mpv.Load(path, 0);
        var timer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.Tick += (_, _) =>
        {
            var elapsed = (DateTime.UtcNow - started).TotalSeconds;
            if (elapsed < hold && !(elapsed > 30)) return;
            timer.Stop();
            s.Mpv.TechInfo().ContinueWith(info =>
            {
                var ok = last > 2;
                Say(ok ? $"SELFTEST FENÊTRE OK t={last:0.0}s rendu={vo} · {info.Result}" : $"SELFTEST FENÊTRE ÉCHEC : t={last:0.0}s rendu={vo}");
                Exit = ok ? 0 : 1;
                s.Overlay.DispatcherQueue.TryEnqueue(() => s.Close());
            });
        };
        s.Closed += () => Application.Current.Exit();
        timer.Start();
    }

    public static int Exit { get; private set; } = 1;

    /// Une ligne par fait vérifiable, sans jamais écrire une clé.
    public static void BuildInfo()
    {
        var (url, path, key) = Secrets.Indexer;
        Say($"version={typeof(SelfTest).Assembly.GetName().Version}");
        Say($"tmdb={(Secrets.TMDbKey.Length > 0 ? "fournie" : "absente")}");
        Say($"opensubtitles={(Secrets.OpenSubtitlesKey.Length > 0 ? "fournie" : "absente")}");
        Say($"indexeur={(url != null || path != null || key != null ? "PRÉSENT" : "absent")}");
        Say($"mises-a-jour={(Secrets.FeedRepository != null && Secrets.UpdatePublicKey != null ? Secrets.FeedRepository : "éteintes")}");
    }
}
