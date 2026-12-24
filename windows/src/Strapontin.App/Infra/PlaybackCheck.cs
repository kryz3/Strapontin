using System.Diagnostics;
using System.Globalization;
using Strapontin.Mpv;

namespace Strapontin.App;

/// Contrôles sans fenêtre, comme `--selftest` (et comme sur Mac) : ils prouvent que les bibliothèques embarquées savent faire.
///   Strapontin --analyser ep1.mkv ep2.mkv …       intro et générique trouvés à l'oreille
///   Strapontin --vignettes film.mkv [dossier]     latence des vignettes, sans puis avec planche
static class PlaybackCheck
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// Code de sortie si c'était une de ces commandes, sinon null.
    public static int? Run(string[] args)
    {
        var i = Array.IndexOf(args, "--analyser");
        if (i >= 0) { Analyse(args.Skip(i + 1).TakeWhile(a => !a.StartsWith('-')).ToList()); return 0; }
        i = Array.IndexOf(args, "--vignettes");
        if (i >= 0 && i + 1 < args.Length) { Thumbnails(args[i + 1], i + 2 < args.Length ? args[i + 2] : null); return 0; }
        return null;
    }

    static void Say(string line) => SelfTest.Say(line);

    static void Analyse(List<string> files)
    {
        var eps = new List<EpisodeAudio>();
        for (var n = 0; n < files.Count; n++)
        {
            var path = files[n];
            var t0 = Stopwatch.StartNew();
            var r = AudioExtractor.Fingerprints(path, "fre,fra,fr,eng,en");
            if (r == null || AudioFingerprint.FromData(r.Head) is not { } head || AudioFingerprint.FromData(r.Tail) is not { } tail)
            {
                Say($"ANALYSE échec {Path.GetFileName(path)}");
                continue;
            }
            Say(string.Format(Inv, "ANALYSE lu en {0:0.0} s, durée {1:0.0} s : {2}", t0.Elapsed.TotalSeconds, r.Duration, Path.GetFileName(path)));
            var episode = FilenameParser.Parse(path).Episode ?? n + 1;
            eps.Add(new EpisodeAudio(path, episode, r.Duration, head, tail));
        }
        var t = Stopwatch.StartNew();
        var found = SeasonAudioDetector.Detect(eps);
        Say(string.Format(Inv, "ANALYSE comparaison {0:0.00} s", t.Elapsed.TotalSeconds));
        static string Show(MediaSpan? s) => s == null ? "—" : string.Format(Inv, "{0:0.0} → {1:0.0}", s.Start, s.End);
        foreach (var e in eps)
        {
            found.TryGetValue(e.Id, out var m);
            Say($"ANALYSE E{e.Episode} intro {Show(m?.Intro)} · générique {Show(m?.Credits)}");
        }
    }

    static void Thumbnails(string path, string? outDir)
    {
        if (Duration(path) is not { } duration) { Say("VIGNETTE fichier illisible"); return; }
        var dir = Path.Combine(Path.GetTempPath(), $"strapontin-vignettes-{Guid.NewGuid():N}");
        try
        {
            double[] points = [.. new[] { 0.08, 0.61, 0.33, 0.9, 0.47, 0.22, 0.75, 0.15, 0.55, 0.97 }.Select(p => p * duration)];
            static double Median(List<double> v) => v.Count == 0 ? 0 : v.Order().ElementAt(v.Count / 2);
            (double, byte[])? Wait(ThumbnailEngine engine, double t)
            {
                var slot = ThumbnailEngine.Slot(Math.Min(t, duration - 1));
                var t0 = Stopwatch.StartNew();
                engine.Request(slot * ThumbnailEngine.Step);
                while (t0.Elapsed.TotalSeconds < 8)
                {
                    if (engine.Image(slot) is { } d) return (t0.Elapsed.TotalMilliseconds, d);
                    Thread.Sleep(1);
                }
                return null;
            }

            var cold = new ThumbnailEngine(path, null, pregenerate: false);
            var without = new List<double>();
            if (outDir != null) Directory.CreateDirectory(outDir);
            for (var i = 0; i < points.Length; i++)
            {
                if (Wait(cold, points[i]) is not var (ms, data)) { Say($"VIGNETTE échec à {(int)points[i]} s"); continue; }
                if (i == 0) Say(string.Format(Inv, "VIGNETTE première, ouverture comprise : {0:0} ms", ms));
                else without.Add(ms);
                if (outDir != null) File.WriteAllBytes(Path.Combine(outDir, $"vignette-{i}.jpg"), data);
            }
            cold.Stop();
            Say(string.Format(Inv, "VIGNETTE sans planche : médiane {0:0} ms, max {1:0} ms", Median(without), without.DefaultIfEmpty(0).Max()));

            var t1 = Stopwatch.StartNew();
            var builder = new ThumbnailEngine(path, dir);
            var total = ThumbnailEngine.Slot(Math.Max(0, duration - 1)) + 1;
            var limit = Math.Min(total, 120);
            while (builder.Count < limit && t1.Elapsed.TotalSeconds < 150) Thread.Sleep(100);
            Say(string.Format(Inv, "VIGNETTE planche : {0} images sur {1} en {2:0} s", builder.Count, total, t1.Elapsed.TotalSeconds));
            var with = new List<double>();
            for (var i = 0; i < 10; i++)
            {
                var slot = i * Math.Max(1, builder.Count - 1) / 10;
                var t = Stopwatch.StartNew();
                // lecture depuis la planche (en-tête JPEG vérifié) ; le décodage par l'interface n'est pas mesuré ici
                if (builder.Image(slot) is { Length: > 4 } d && d[0] == 0xFF && d[1] == 0xD8) with.Add(t.Elapsed.TotalMilliseconds);
            }
            builder.Stop();
            Say(string.Format(Inv, "VIGNETTE avec planche : médiane {0:0.00} ms, max {1:0.00} ms (lecture, sans décodage)", Median(with), with.DefaultIfEmpty(0).Max()));
            Thread.Sleep(400);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    static double? Duration(string path)
    {
        using var mpv = HeadlessMpv.Create([("vo", "null"), ("ao", "null"), ("pause", "yes")]);
        if (mpv == null) return null;
        mpv.Command("loadfile", path, "replace");
        if (mpv.Wait(new HashSet<HeadlessMpv.Event> { HeadlessMpv.Event.Loaded }, TimeSpan.FromSeconds(20)) != HeadlessMpv.Event.Loaded) return null;
        return double.TryParse(mpv.Get("duration"), Inv, out var d) ? d : null;
    }
}
