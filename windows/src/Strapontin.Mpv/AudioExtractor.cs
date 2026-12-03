using System.Globalization;
using Strapontin.Core;

namespace Strapontin.Mpv;

/// Le son du début et de la fin d'un épisode, en mono 8 kHz, décodé par le libmpv embarqué (sortie « pcm » :
/// bien plus vite que le temps réel, rien ne sort des haut-parleurs). Aucune dépendance de plus.
public static class AudioExtractor
{
    /// Version du calcul : la changer refait les empreintes.
    public const int Version = 1;

    public sealed record Result(double Duration, byte[] Head, byte[] Tail);

    public static Result? Fingerprints(string path, string audioLanguages, Func<bool>? cancelled = null)
    {
        // durée inconnue tant que le fichier n'est pas ouvert : on décode 10 min puis on recoupe
        if (Pcm(path, 0, 600, audioLanguages, cancelled) is not { } first || first.Duration < 60) return null;
        var duration = first.Duration;
        var headCount = Math.Min(first.Samples.Length, (int)SeasonAudioDetector.HeadLength(duration) * AudioFingerprint.SampleRate);
        var from = Math.Max(0, duration - SeasonAudioDetector.TailLength(duration));
        if (Pcm(path, from, null, audioLanguages, cancelled) is not { } last) return null;
        return new Result(duration,
                          AudioFingerprint.FromSamples(first.Samples.AsSpan(0, headCount)).Data,
                          AudioFingerprint.FromSamples(last.Samples).Data);
    }

    static (float[] Samples, double Duration)? Pcm(string path, double start, double? length, string languages, Func<bool>? cancelled)
    {
        var outFile = Path.Combine(Path.GetTempPath(), $"strapontin-son-{Guid.NewGuid():N}.raw");
        try
        {
            static string F(double v) => v.ToString("0.000", CultureInfo.InvariantCulture);
            var options = new List<(string, string)>
            {
                ("vid", "no"), ("ao", "pcm"), ("ao-pcm-waveheader", "no"), ("ao-pcm-file", outFile),
                ("audio-format", "s16"), ("audio-samplerate", AudioFingerprint.SampleRate.ToString(CultureInfo.InvariantCulture)),
                ("audio-channels", "mono"), ("alang", languages), ("volume", "100"), ("hr-seek", "yes"), ("start", F(start)),
            };
            if (length is { } l) options.Add(("length", F(l)));

            double duration;
            using (var mpv = HeadlessMpv.Create(options))
            {
                if (mpv == null) return null;
                mpv.Command("loadfile", path, "replace");
                if (mpv.Wait(new HashSet<HeadlessMpv.Event> { HeadlessMpv.Event.Loaded }, TimeSpan.FromSeconds(30), cancelled) != HeadlessMpv.Event.Loaded) return null;
                duration = double.TryParse(mpv.Get("duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
                if (mpv.Wait(new HashSet<HeadlessMpv.Event> { HeadlessMpv.Event.Ended }, TimeSpan.FromSeconds(180), cancelled) != HeadlessMpv.Event.Ended) return null;
            }   // mpv détruit ici : le fichier est complet

            if (duration <= 0 || !File.Exists(outFile)) return null;
            var data = File.ReadAllBytes(outFile);
            if (data.Length < 2) return null;
            var samples = new float[data.Length / 2];
            for (var i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(data, i * 2) / 32768f;
            return (samples, duration);
        }
        finally
        {
            try { File.Delete(outFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
