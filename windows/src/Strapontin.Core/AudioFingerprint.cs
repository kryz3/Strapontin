using System.Numerics;

namespace Strapontin.Core;

// Repérer ce que les épisodes d'une saison ont en commun (intro, générique de fin) à l'oreille, comme Intro Skipper
// de Jellyfin. Empreinte maison (signes des différences d'énergie entre bandes, Haitsma & Kalker) avec une FFT écrite
// ici : pas de dépendance, et le même calcul que la version Mac (Accelerate) à un facteur d'échelle près, sans effet
// sur les signes des différences.

public sealed class AudioFingerprint
{
    public const int SampleRate = 8000;
    internal const int Size = 4096;          // 0,512 s
    internal const int Hop = 800;            // 0,1 s
    internal const int Lag = 4;              // différence prise 0,4 s plus tôt : tolère un calage imparfait
    public const double SecondsPerFrame = (double)Hop / SampleRate;

    /// Un mot de 32 bits toutes les 0,1 s ; 0 = silence.
    public uint[] Words { get; }

    public AudioFingerprint(uint[] words) { Words = words; }

    /// - samples : mono, 8 kHz, -1…1.
    public static AudioFingerprint FromSamples(ReadOnlySpan<float> samples)
    {
        const int n = Size;
        if (samples.Length < n) return new AudioFingerprint([]);

        var window = new float[n];
        for (var i = 0; i < n; i++) window[i] = (float)(0.5 * (1 - Math.Cos(2 * Math.PI * i / n)));
        var binWidth = (double)SampleRate / n;
        var edges = Enumerable.Range(0, 34).Select(i => (int)(300 * Math.Pow(2000.0 / 300, i / 33.0) / binWidth)).ToArray();

        var count = (samples.Length - n) / Hop + 1;
        var diffs = new float[count * 32];
        var loud = new bool[count];
        var re = new double[n];
        var im = new double[n];
        var power = new double[n / 2];
        var bands = new double[33];

        for (var i = 0; i < count; i++)
        {
            var frame = samples.Slice(i * Hop, n);
            double sq = 0;
            for (var k = 0; k < n; k++) sq += frame[k] * frame[k];
            loud[i] = Math.Sqrt(sq / n) > 0.001;       // -60 dB
            if (!loud[i]) continue;
            for (var k = 0; k < n; k++) { re[k] = frame[k] * window[k]; im[k] = 0; }
            Fft(re, im);
            for (var k = 0; k < n / 2; k++) power[k] = re[k] * re[k] + im[k] * im[k];
            for (var b = 0; b < 33; b++)
            {
                double sum = 0;
                for (var k = edges[b]; k < Math.Max(edges[b] + 1, edges[b + 1]); k++) sum += power[k];
                bands[b] = Math.Log(sum + 1e-9);
            }
            for (var b = 0; b < 32; b++) diffs[i * 32 + b] = (float)(bands[b] - bands[b + 1]);
        }

        var outp = new uint[count];
        for (var i = Lag; i < count; i++)
        {
            if (!loud[i] || !loud[i - Lag]) continue;
            uint w = 0;
            for (var b = 0; b < 32; b++)
                if (diffs[i * 32 + b] > diffs[(i - Lag) * 32 + b]) w |= 1u << b;
            outp[i] = w == 0 ? 1 : w;
        }
        return new AudioFingerprint(outp);
    }

    /// FFT radix 2 en place (n puissance de 2).
    static void Fft(double[] re, double[] im)
    {
        var n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (var len = 2; len <= n; len <<= 1)
        {
            var ang = -2 * Math.PI / len;
            double wr = Math.Cos(ang), wi = Math.Sin(ang);
            for (var i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (var j = 0; j < len / 2; j++)
                {
                    int a = i + j, b = i + j + len / 2;
                    var tr = re[b] * cr - im[b] * ci;
                    var ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr; im[b] = im[a] - ti;
                    re[a] += tr; im[a] += ti;
                    var ncr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr;
                    cr = ncr;
                }
            }
        }
    }

    /// Milieu de ce que décrit le mot i.
    internal static double Time(int i) => Math.Max(0, i * SecondsPerFrame + ((double)Size / 2 - (double)Lag * Hop / 2) / SampleRate);

    public byte[] Data
    {
        get
        {
            var b = new byte[Words.Length * 4];
            Buffer.BlockCopy(Words, 0, b, 0, b.Length);
            return b;
        }
    }

    public static AudioFingerprint? FromData(byte[] data)
    {
        if (data.Length % 4 != 0) return null;
        var w = new uint[data.Length / 4];
        Buffer.BlockCopy(data, 0, w, 0, data.Length);
        return new AudioFingerprint(w);
    }

    /// Le plus franc passage commun aux deux empreintes, quel que soit le décalage.
    public static (MediaSpan A, MediaSpan B)? CommonSpan(AudioFingerprint a, AudioFingerprint b, (double Lo, double Hi) length)
    {
        const int window = 20;                 // 2 s
        const int limit = 205;                 // 32 % de bits différents sur la fenêtre (le hasard : 50 %)
        const int maxGap = 25;                 // un trou de 2,5 s (effet sonore, blanc) ne coupe pas
        var minFrames = (int)(length.Lo / SecondsPerFrame);
        var x = a.Words;
        var y = b.Words;
        int n = x.Length, m = y.Length;
        if (n < minFrames || m < minFrames || minFrames <= window) return null;

        var err = new int[Math.Min(n, m)];
        (int Score, int From, int To, int Shift)? best = null;

        for (var shift = -(n - minFrames); shift <= m - minFrames; shift++)
        {
            int lo = Math.Max(0, -shift), hi = Math.Min(n, m - shift);
            var len = hi - lo;
            for (var i = 0; i < len; i++)
            {
                uint p = x[lo + i], q = y[lo + i + shift];
                err[i] = p == 0 || q == 0 ? 16 : BitOperations.PopCount(p ^ q);
            }
            int sum = 0, from = -1, lastGood = -1, score = 0;
            void Close()
            {
                if (from >= 0 && lastGood - from >= minFrames - window && score > (best?.Score ?? 0))
                {
                    double t0 = Time(lo + from), t1 = Time(lo + lastGood);
                    if (t1 - t0 >= length.Lo - 1) best = (score, lo + from, lo + lastGood, shift);
                }
                from = -1; score = 0;
            }
            for (var i = 0; i < len; i++)
            {
                sum += err[i];
                if (i >= window) sum -= err[i - window];
                if (i < window - 1) continue;
                var center = i - window / 2;
                if (sum < limit)
                {
                    if (from < 0) from = center;
                    lastGood = center;
                    score += limit - sum;
                }
                else if (from >= 0 && center - lastGood > maxGap) Close();
            }
            Close();
        }
        if (best is not { } bb) return null;
        static MediaSpan Span(int f, int t)
        {
            var s = Time(f);
            // collé au début : la première seconde n'a pas encore d'empreinte complète
            return new MediaSpan(s < 2 ? 0 : s, Time(t));
        }
        var sa = Span(bb.From, bb.To);
        var sb = Span(bb.From + bb.Shift, bb.To + bb.Shift);
        if (sa.Length < length.Lo || sa.Length > length.Hi) return null;
        return (sa, sb);
    }
}

/// Un épisode prêt à comparer.
public sealed record EpisodeAudio(string Id, int Episode, double Duration, AudioFingerprint Head, AudioFingerprint Tail);

public static class SeasonAudioDetector
{
    public static readonly (double, double) IntroLength = (15, 150);
    public static readonly (double, double) CreditsLength = (15, 330);

    /// Début analysé : 10 min au plus, et environ le premier quart (sinon un épisode court retrouve son générique de fin).
    public static double HeadLength(double d) => Math.Min(600, Math.Max(d / 4, Math.Min(90, d / 2)));
    /// Fin analysée : 6 min au plus.
    public static double TailLength(double d) => Math.Min(360, Math.Max(d * 0.15, Math.Min(90, d * 0.4)));

    public static Dictionary<string, DetectedMarkers> Detect(IEnumerable<EpisodeAudio> input, Func<bool>? isCancelled = null)
    {
        var eps = input.OrderBy(e => e.Episode).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        var intros = new Dictionary<string, List<MediaSpan>>();
        var credits = new Dictionary<string, List<MediaSpan>>();
        var numbers = eps.Select(e => e.Episode).Distinct().Order().ToList();
        var order = numbers.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);
        void Add(Dictionary<string, List<MediaSpan>> d, string k, MediaSpan s)
        {
            if (!d.TryGetValue(k, out var l)) d[k] = l = [];
            l.Add(s);
        }

        for (var i = 0; i < eps.Count; i++)
        {
            for (var j = i + 1; j < eps.Count; j++)
            {
                if (isCancelled?.Invoke() == true) return [];
                var a = eps[i];
                var b = eps[j];
                // jamais deux fichiers du même épisode ; quatre voisins suffisent
                if (a.Episode == b.Episode || order[b.Episode] - order[a.Episode] > 4) continue;
                if (AudioFingerprint.CommonSpan(a.Head, b.Head, IntroLength) is { } mi)
                {
                    Add(intros, a.Id, mi.A);
                    Add(intros, b.Id, mi.B);
                }
                if (AudioFingerprint.CommonSpan(a.Tail, b.Tail, CreditsLength) is { } mc)
                {
                    static MediaSpan InFile(MediaSpan s, EpisodeAudio e)
                    {
                        var offset = Math.Max(0, e.Duration - TailLength(e.Duration));
                        var end = Math.Min(e.Duration, offset + s.End);
                        if (e.Duration - end < 2) end = e.Duration;
                        return new MediaSpan(offset + s.Start, end);
                    }
                    Add(credits, a.Id, InFile(mc.A, a));
                    Add(credits, b.Id, InFile(mc.B, b));
                }
            }
        }
        var outp = new Dictionary<string, DetectedMarkers>();
        foreach (var e in eps)
            outp[e.Id] = new DetectedMarkers(Consensus(intros.GetValueOrDefault(e.Id) ?? []),
                                             Consensus((credits.GetValueOrDefault(e.Id) ?? []).Where(c => e.Duration - c.End <= 120).ToList()));
        return outp;
    }

    /// Le passage sur lequel le plus de voisins s'accordent, le plus long à égalité.
    internal static MediaSpan? Consensus(IReadOnlyList<MediaSpan> spans)
    {
        var groups = spans.Select(s => spans.Where(o => Math.Abs(o.Start - s.Start) < 5 && Math.Abs(o.End - s.End) < 5).ToList()).ToList();
        if (groups.Count == 0) return null;
        var best = groups.OrderByDescending(g => g.Count).ThenByDescending(g => g[0].Length).First();
        static double Median(IEnumerable<double> v) { var l = v.Order().ToList(); return l[l.Count / 2]; }
        return new MediaSpan(Median(best.Select(s => s.Start)), Median(best.Select(s => s.End)));
    }
}
