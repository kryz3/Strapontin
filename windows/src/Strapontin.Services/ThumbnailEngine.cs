using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Strapontin.Mpv;

namespace Strapontin.Services;

/// Vignettes de la barre de temps : un second libmpv, sans son ni fenêtre, qui saute d'image clé en image clé.
/// La vignette survolée passe devant ; sinon il prépare une planche toutes les 10 s, gardée sur le disque.
///
/// HDR10, HLG et Dolby Vision 8 : filtre `gpu` de mpv (tone-mapping). Dolby Vision 5 : seul gpu-next sait en rendre
/// les couleurs et il lui faut une fenêtre, donc la vignette est en noir et blanc plutôt que verte et violette.
public sealed class ThumbnailEngine
{
    public const int Step = 10;
    public const int Width = 240;

    public static int Slot(double t) => Math.Max(0, (int)t) / Step;

    /// Appelé sur le fil de l'interface.
    public event Action<int, byte[]>? Thumbnail;

    readonly string path;
    readonly string? cachePath;
    readonly bool pregenerate;
    readonly Lock gate = new();
    int? wanted;
    int playhead;
    bool stopped;
    readonly Dictionary<int, byte[]> images = [];
    readonly AutoResetEvent wake = new(false);

    public ThumbnailEngine(string path, string? cacheDirectory, bool pregenerate = true)
    {
        this.path = path;
        this.pregenerate = pregenerate;
        if (cacheDirectory != null && File.Exists(path))
        {
            var info = new FileInfo(path);
            var date = (long)(info.LastWriteTimeUtc - DateTime.UnixEpoch).TotalSeconds;
            var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{path}|{info.Length}|{date}|v1")))[..32];
            cachePath = Path.Combine(cacheDirectory, id + ".vignettes");
        }
        new Thread(Work) { IsBackground = true, Name = "lecteur.vignettes", Priority = ThreadPriority.BelowNormal }.Start();
    }

    /// La vignette survolée : seule la dernière demande est gardée.
    public void Request(double t)
    {
        lock (gate) wanted = Slot(t);
        wake.Set();
    }

    public void Follow(double t) { lock (gate) playhead = Slot(t); }

    public byte[]? Image(int slot) { lock (gate) return images.GetValueOrDefault(slot); }

    public int Count { get { lock (gate) return images.Count; } }

    public void Stop()
    {
        lock (gate) stopped = true;
        wake.Set();
    }

    bool IsStopped { get { lock (gate) return stopped; } }

    // MARK: fil de travail

    void Work()
    {
        if (cachePath != null && Load(cachePath) is { } saved)
        {
            lock (gate) foreach (var (k, v) in saved) images[k] = v;
            foreach (var (k, v) in saved) Deliver(k, v);
        }
        (string, string)[] options =
        [
            ("vo", "null"), ("ao", "null"), ("aid", "no"), ("hwdec", OperatingSystem.IsWindows() ? "d3d11va-copy" : "auto-copy"),
            ("hr-seek", "no"), ("pause", "yes"), ("keep-open", "yes"), ("cache", "no"), ("demuxer-readahead-secs", "0"),
            ("demuxer-max-bytes", "8MiB"), ("demuxer-max-back-bytes", "0"), ("vd-lavc-threads", "2"),
        ];
        using var mpv = HeadlessMpv.Create(options);
        if (mpv == null) return;
        Func<bool> stop = () => IsStopped;
        mpv.Command("loadfile", path, "replace");
        if (mpv.Wait(new HashSet<HeadlessMpv.Event> { HeadlessMpv.Event.Restarted }, TimeSpan.FromSeconds(20), stop) != HeadlessMpv.Event.Restarted
            || !double.TryParse(mpv.Get("duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) || duration <= 1) return;
        var fallback = Configure(mpv);

        var last = Slot(Math.Max(0, duration - 1));
        var failed = new HashSet<int>();
        var added = 0;

        while (true)
        {
            int? slot = null;
            var hovered = false;
            while (!IsStopped)
            {
                lock (gate)
                {
                    if (wanted is { } w)
                    {
                        wanted = null;
                        var s = Math.Min(w, last);
                        if (!images.ContainsKey(s) && !failed.Contains(s)) { slot = s; hovered = true; break; }
                        continue;
                    }
                    if (pregenerate)
                    {
                        // à partir de la tête de lecture, puis le début
                        var from = Math.Min(playhead, last);
                        int? next = null;
                        for (var i = from; i <= last && next == null; i++) if (!images.ContainsKey(i) && !failed.Contains(i)) next = i;
                        for (var i = 0; i <= from && next == null; i++) if (!images.ContainsKey(i) && !failed.Contains(i)) next = i;
                        if (next != null) { slot = next; break; }
                    }
                }
                if (pregenerate && added > 0)
                {
                    added = 0;
                    Save();
                    continue;
                }
                wake.WaitOne();
            }
            if (IsStopped) break;
            if (slot is not { } sl) continue;

            var data = Make(mpv, Math.Min(sl * (double)Step, duration - 1), stop);
            if (data == null && fallback != null)
            {
                // le filtre HDR n'a pas pris sur cette machine : réduction simple, couleurs approchées
                mpv.Set("vf", fallback);
                fallback = null;
                data = Make(mpv, Math.Min(sl * (double)Step, duration - 1), stop);
            }
            if (data != null)
            {
                lock (gate) images[sl] = data;
                added++;
                Deliver(sl, data);
            }
            else failed.Add(sl);
            // la planche laisse souffler la lecture ; une demande de survol la réveille aussitôt
            if (!hovered) wake.WaitOne(100);
        }
        if (added > 0) Save();
    }

    /// Le filtre de réduction ; rend le filtre de repli si celui choisi peut ne pas marcher (HDR).
    static string? Configure(HeadlessMpv mpv)
    {
        static double D(string? s, double d) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : d;
        var w = D(mpv.Get("video-params/dw"), 16);
        var h = D(mpv.Get("video-params/dh"), 9);
        if (w <= 0 || h <= 0) return null;
        var height = Math.Max(2, Math.Min(Width * 2, (int)Math.Round(Width * h / w / 2) * 2));
        var gamma = mpv.Get("video-params/gamma") ?? "";
        var scale = $"scale={Width}:{height}";
        if (mpv.Get("current-tracks/video/dolby-vision-profile") == "5") { mpv.Set("vf", scale + ",format=gray"); return null; }
        if (gamma is "pq" or "hlg") { mpv.Set("vf", $"gpu=w={Width}:h={height}"); return scale; }
        mpv.Set("vf", scale);
        return null;
    }

    static byte[]? Make(HeadlessMpv mpv, double t, Func<bool> cancelled)
    {
        mpv.Wait(new HashSet<HeadlessMpv.Event>(), TimeSpan.Zero);
        if (!mpv.Command("seek", t.ToString(CultureInfo.InvariantCulture), "absolute+keyframes")
            || mpv.Wait(new HashSet<HeadlessMpv.Event> { HeadlessMpv.Event.Restarted }, TimeSpan.FromSeconds(5), cancelled) != HeadlessMpv.Event.Restarted)
            return null;
        return mpv.GrabJpeg();
    }

    void Deliver(int slot, byte[] data) => UiThread.Post(() => Thumbnail?.Invoke(slot, data));

    // planche sur le disque : nombre d'images, puis (numéro, taille, octets) pour chacune
    static Dictionary<int, byte[]>? Load(string file)
    {
        try
        {
            using var r = new BinaryReader(File.OpenRead(file));
            var n = r.ReadInt32();
            var outp = new Dictionary<int, byte[]>(n);
            for (var i = 0; i < n; i++) { var k = r.ReadInt32(); outp[k] = r.ReadBytes(r.ReadInt32()); }
            return outp;
        }
        catch (Exception) { return null; }
    }

    void Save()
    {
        if (cachePath is not { } file) return;
        Dictionary<int, byte[]> copy;
        lock (gate) copy = new(images);
        try
        {
            var dir = Path.GetDirectoryName(file)!;
            Directory.CreateDirectory(dir);
            using (var w = new BinaryWriter(File.Create(file + ".tmp")))
            {
                w.Write(copy.Count);
                foreach (var (k, v) in copy) { w.Write(k); w.Write(v.Length); w.Write(v); }
            }
            File.Move(file + ".tmp", file, overwrite: true);
            // les 60 dernières planches suffisent (quelques Mo chacune au plus)
            foreach (var old in new DirectoryInfo(dir).GetFiles("*.vignettes").OrderByDescending(f => f.LastWriteTimeUtc).Skip(60))
                old.Delete();
        }
        catch (IOException) { }
    }
}
