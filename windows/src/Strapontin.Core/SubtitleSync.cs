using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace Strapontin.Core;

// Portage de SubtitleSync.swift (Mac) : empreinte OpenSubtitles, ressemblance de releases, SRT, vitesse et calage.

/// L'empreinte « moviehash » d'OpenSubtitles : taille du fichier + somme (sur 64 bits, débordement ignoré) des mots
/// de 64 bits petit-boutistes des 64 premiers et des 64 derniers Kio.
public static class OpenSubtitlesHash
{
    public const int Chunk = 65_536;

    public static string Hash(ulong size, ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail)
    {
        var h = size;
        foreach (var part in new[] { head.ToArray(), tail.ToArray() })
            for (var i = 0; i + 8 <= part.Length; i += 8)
                unchecked { h += BitConverter.ToUInt64(part, i); }
        return h.ToString("x16");
    }

    /// Fichier local ; null s'il est trop petit ou illisible.
    public static string? HashFile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            if (fs.Length < Chunk) return null;
            var head = new byte[Chunk];
            var tail = new byte[Chunk];
            fs.ReadExactly(head);
            fs.Seek(-Chunk, SeekOrigin.End);
            fs.ReadExactly(tail);
            return Hash((ulong)fs.Length, head, tail);
        }
        catch (Exception) { return null; }
    }

    /// Flux HTTP : deux requêtes partielles. null si le serveur ne les accepte pas.
    public static async Task<string?> HashRemote(string url, HttpClient http, IReadOnlyDictionary<string, string>? headers = null)
    {
        async Task<(byte[] Data, long? Total)?> Range(string r)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (headers != null) foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
                req.Headers.TryAddWithoutValidation("Range", "bytes=" + r);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var resp = await http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if ((int)resp.StatusCode != 206) return null;
                return (await resp.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false), resp.Content.Headers.ContentRange?.Length);
            }
            catch (Exception) { return null; }
        }
        if (await Range($"0-{Chunk - 1}") is not { } head || head.Data.Length != Chunk || head.Total is not { } total || total < Chunk) return null;
        if (await Range($"{total - Chunk}-{total - 1}") is not { } tail || tail.Data.Length != Chunk) return null;
        return Hash((ulong)total, head.Data, tail.Data);
    }
}

/// À quel point le nom de release d'un sous-titre ressemble à celui de la vidéo.
public static class ReleaseSimilarity
{
    static readonly string[] Editions = ["extended", "unrated", "uncut", "directors", "theatrical", "remastered", "imax", "criterion"];
    static readonly string[] Services = ["amzn", "nf", "dsnp", "hmax", "atvp", "pcok", "hulu", "max", "cr", "pmtp", "sky", "mycanal"];

    internal static List<string> Tokens(string s)
    {
        var name = Regex.Replace(s, @"\.(mkv|mp4|avi|m4v|ts|srt|sub|ass|ssa|vtt)$", "", RegexOptions.IgnoreCase);
        return Regex.Split(name.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(t => t.Length > 0).ToList();
    }

    internal static string? Group(string s)
    {
        var name = Regex.Replace(s, @"\.[A-Za-z0-9]{2,4}$", "");
        var dash = name.LastIndexOf('-');
        if (dash < 0) return null;
        var g = new string(name[(dash + 1)..].ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        return g.Length is >= 2 and <= 20 ? g : null;
    }

    static string? Source(HashSet<string> t, string raw)
    {
        var l = raw.ToLowerInvariant();
        if (t.Contains("remux")) return "remux";
        if (t.Contains("bluray") || t.Contains("bdrip") || t.Contains("brrip") || t.Contains("bdremux") || l.Contains("blu-ray")) return "bluray";
        if (t.Contains("webrip")) return "webrip";
        if (t.Contains("webdl") || l.Contains("web-dl") || t.Contains("web")) return "webdl";
        if (t.Contains("hdtv")) return "hdtv";
        if (t.Contains("dvdrip") || t.Contains("dvd")) return "dvd";
        return null;
    }

    static string? Resolution(HashSet<string> t) => new[] { "2160p", "1080p", "720p", "576p", "480p" }.FirstOrDefault(t.Contains);

    public static double Score(string subtitle, string video)
    {
        var a = Tokens(subtitle);
        var b = Tokens(video);
        if (a.Count == 0 || b.Count == 0) return 0;
        var sa = a.ToHashSet();
        var sb = b.ToHashSet();
        var s = 0.0;
        if (Group(subtitle) is { } ga && Group(video) is { } gb && ga == gb) s += 5;
        if (Source(sa, subtitle) is { } x && Source(sb, video) is { } y) s += x == y ? 2 : (x.StartsWith("web") && y.StartsWith("web") ? 1 : -1);
        if (Resolution(sa) is { } rx && Resolution(sb) is { } ry && rx == ry) s += 0.5;
        foreach (var e in Editions) if (sa.Contains(e) != sb.Contains(e)) s -= 5;
        foreach (var e in Editions) if (sa.Contains(e) && sb.Contains(e)) s += 2;
        foreach (var v in Services) if (sa.Contains(v) && sb.Contains(v)) s += 1;
        double inter = sa.Intersect(sb).Count(), union = sa.Union(sb).Count();
        return s + 2 * inter / Math.Max(1, union);
    }

    public static double Score(string subtitle, IEnumerable<string> videos) => videos.Select(v => Score(subtitle, v)).DefaultIfEmpty(0).Max();
}

public sealed record SubtitleCue(double Start, double End, string Text);

public static class SRT
{
    static readonly Encoding Cp1252;

    static SRT()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Cp1252 = Encoding.GetEncoding(1252);
    }

    /// Texte d'un fichier de sous-titres : UTF-8 (avec ou sans BOM), UTF-16 avec BOM, sinon Windows-1252.
    public static string? Decode(byte[] data)
    {
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE) return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        try
        {
            var s = new UTF8Encoding(false, true).GetString(data);
            return s.StartsWith('﻿') ? s[1..] : s;
        }
        catch (DecoderFallbackException) { return Cp1252.GetString(data); }
    }

    static readonly Regex Timing = new(@"(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})", RegexOptions.Compiled);

    public static List<SubtitleCue> Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var cues = new List<SubtitleCue>();
        var i = 0;
        while (i < lines.Length)
        {
            var m = Timing.Match(lines[i]);
            if (!m.Success) { i++; continue; }
            double N(int k) => double.Parse(m.Groups[k].Value, CultureInfo.InvariantCulture);
            double Ms(int k) => N(k) / Math.Pow(10, m.Groups[k].Value.Length);
            var start = N(1) * 3600 + N(2) * 60 + N(3) + Ms(4);
            var end = N(5) * 3600 + N(6) * 60 + N(7) + Ms(8);
            var body = new List<string>();
            i++;
            while (i < lines.Length && lines[i].Trim().Length > 0)
            {
                // un numéro suivi d'un horaire sans ligne vide entre deux : nouvelle réplique
                if (i + 1 < lines.Length && int.TryParse(lines[i].Trim(), out _) && Timing.IsMatch(lines[i + 1])) break;
                body.Add(lines[i]);
                i++;
            }
            if (end > start) cues.Add(new SubtitleCue(start, end, string.Join("\n", body)));
        }
        return cues;
    }

    internal static string Stamp(double t)
    {
        var ms = (long)Math.Round(Math.Max(0, t) * 1000);
        return $"{ms / 3_600_000:00}:{ms / 60_000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}";
    }

    public static string Write(IEnumerable<SubtitleCue> cues) =>
        string.Join("\n", cues.Select((c, i) => $"{i + 1}\n{Stamp(c.Start)} --> {Stamp(c.End)}\n{c.Text}\n"));

    /// t → t × ratio + décalage ; les répliques passées avant 0 disparaissent.
    public static List<SubtitleCue> Retime(IEnumerable<SubtitleCue> cues, double offset, double ratio) =>
        cues.Select(c => (c, s: c.Start * ratio + offset, e: c.End * ratio + offset))
            .Where(x => x.e > 0).Select(x => new SubtitleCue(Math.Max(0, x.s), x.e, x.c.Text)).ToList();
}

/// Cale un sous-titre sur la bande son (à la manière de ffsubsync) et décide de sa vitesse.
public static class SubtitleAligner
{
    public const double Rate = 100.0;
    const double Ntsc = 24000.0 / 1001;

    public static readonly (double Ratio, string Label)[] Ratios =
    [
        (1, "Normale"),
        (25 / Ntsc, "25 → 23,976 i/s"), (Ntsc / 25, "23,976 → 25 i/s"),
        (25.0 / 24, "25 → 24 i/s"), (24.0 / 25, "24 → 25 i/s"),
        (24 / Ntsc, "24 → 23,976 i/s"), (Ntsc / 24, "23,976 → 24 i/s"),
    ];

    public static double? StandardFps(double f)
    {
        if (f <= 1) return null;
        var b = f > 40 ? f / 2 : f;
        var best = new[] { Ntsc, 24, 25, 30000.0 / 1001, 30 }.MinBy(k => Math.Abs(k - b));
        return Math.Abs(best - b) < 0.03 ? best : null;
    }

    public static double? Ratio(double subtitleFps, double videoFps)
    {
        if (StandardFps(subtitleFps) is not { } s || StandardFps(videoFps) is not { } v) return null;
        if (Math.Abs(s - v) < 1e-6) return 1;
        foreach (var (r, _) in Ratios) if (Math.Abs(r - s / v) < 1e-6) return r;
        return s / v;
    }

    public static List<double> Candidates(double? subtitleFps, double? videoFps)
    {
        if (videoFps is not { } vf || StandardFps(vf) is not { } v) return Ratios.Select(r => r.Ratio).ToList();
        if (subtitleFps is { } s && Ratio(s, v) is { } r1) return [r1];
        var outp = new List<double>();
        foreach (var s2 in new[] { Ntsc, 24, 25 })
            if (Ratio(s2, v) is { } r && !outp.Contains(r)) outp.Add(r);
        return outp;
    }

    static readonly Regex Credit = new(@"(?i)sync|subtitle|sous-titr|addic7ed|opensubtitles|www\.|https?://|\.(com|org|net)\b", RegexOptions.Compiled);

    /// Garde les vitesses compatibles avec la durée : la dernière réplique ne peut pas tomber après la fin de la vidéo.
    public static List<double> Plausible(IReadOnlyList<double> ratios, IReadOnlyList<SubtitleCue> cues, double videoDuration)
    {
        var dialogue = cues.Where(c => !Credit.IsMatch(c.Text)).ToList();
        var src = dialogue.Count == 0 ? cues : dialogue;
        if (videoDuration <= 60 || src.Count == 0) return ratios.ToList();
        var last = src.Max(c => c.End);
        var ok = ratios.Where(r => last * r <= videoDuration + 2).ToList();
        return ok.Count == 0 ? ratios.ToList() : ok;
    }

    public enum Pace { Accelerated, Original }

    /// Durée de la vidéo contre celle annoncée par TMDb (≥ 40 min seulement) : version accélérée, d'origine, ou null.
    public static Pace? PaceOf(double videoDuration, int? runtimeMinutes)
    {
        if (runtimeMinutes is not { } m || m < 40 || videoDuration <= 300) return null;
        var expected = m * 60.0;
        var tol = Math.Max(60, expected * 0.025);
        var speedup = Ntsc / 25;
        var original = Math.Abs(videoDuration - expected) <= tol;
        var accelerated = Math.Abs(videoDuration - expected * speedup) <= tol * speedup;
        if (original == accelerated) return null;
        return accelerated ? Pace.Accelerated : Pace.Original;
    }

    /// La vitesse à donner tout seul à un sous-titre qui vient d'être chargé, ou null (voir la version Mac pour l'ordre).
    public static double? AutoRatio(IReadOnlyList<SubtitleCue> cues, double? subtitleFps, double? videoFps, double videoDuration,
                                    int? runtimeMinutes, bool stream)
    {
        var v = videoFps is { } vf ? StandardFps(vf) : null;
        static bool Meaningful(double r) => Math.Abs(r - 1) > 0.002;
        var byFps = Candidates(subtitleFps, videoFps);
        // cadence annoncée, mais le sous-titre déborde quand même : l'annonce est fausse
        if (subtitleFps != null && Plausible([.. byFps, 0], cues, videoDuration) is [0]) byFps = Candidates(null, videoFps);
        var kept = Plausible(byFps, cues, videoDuration);
        if (byFps.Contains(1) && !kept.Contains(1) && kept.FirstOrDefault(Meaningful) is var r1 && r1 != 0) return r1;
        if (v == 25)
        {
            switch (PaceOf(videoDuration, runtimeMinutes))
            {
                case Pace.Original: return null;
                case Pace.Accelerated:
                    if (kept.FirstOrDefault(r => r < 1 && Meaningful(r)) is var ra && ra != 0) return ra;
                    break;
            }
        }
        if (!kept.Contains(1) && kept.Count > 0 && Meaningful(kept[0])) return kept[0];
        if (stream && subtitleFps == null && v == 25 && kept.FirstOrDefault(r => r < 1 && Meaningful(r)) is var rs && rs != 0) return rs;
        return null;
    }

    /// Décalage maximal cherché : 5 % de la durée, entre 30 s et 2 min.
    public static double MaxOffset(double videoDuration) => Math.Min(120, Math.Max(30, videoDuration * 0.05));

    public static string Label(double ratio)
    {
        foreach (var (r, l) in Ratios) if (Math.Abs(r - ratio) < 1e-6) return l;
        return "× " + ratio.ToString("0.0000", CultureInfo.InvariantCulture);
    }

    public sealed record Result(double Offset, double Ratio, double Score, double UnchangedScore);

    /// Voix à partir de l'énergie du son (tranches de 10 ms), ramenée entre 0 et 1.
    public static float[] Speech(IReadOnlyList<(double Start, float[] Energies)> segments)
    {
        var all = segments.SelectMany(s => s.Energies).ToList();
        if (all.Count <= 100 || segments.Count == 0) return [];
        var end = segments.Max(s => (int)(s.Start * Rate) + s.Energies.Length);
        static float Db(float x) => 10 * MathF.Log10(Math.Max(x, 1e-10f));
        var sorted = all.Select(Db).Order().ToList();
        var low = sorted[(int)((sorted.Count - 1) * 0.3)];
        var high = sorted[(int)((sorted.Count - 1) * 0.9)];
        var outp = new float[end];
        if (high - low <= 1) return outp;
        foreach (var seg in segments)
        {
            var first = (int)(seg.Start * Rate);
            for (var i = 0; i < seg.Energies.Length; i++) outp[first + i] = Math.Min(1, Math.Max(0, (Db(seg.Energies[i]) - low) / (high - low)));
        }
        return outp;
    }

    internal static double[] Mask(IReadOnlyList<SubtitleCue> cues, double ratio)
    {
        if (cues.Count == 0) return [];
        var last = cues.Max(c => c.End);
        var m = new double[(int)(last * ratio * Rate) + 1];
        Array.Fill(m, -1);
        foreach (var c in cues)
        {
            int a = Math.Max(0, (int)(c.Start * ratio * Rate)), b = Math.Min(m.Length, (int)(c.End * ratio * Rate));
            for (var i = a; i < b; i++) m[i] = 1;
        }
        return m;
    }

    /// Meilleur calage dans ±maxOffset secondes ; null si l'un des deux est vide.
    public static Result? Align(float[] speech, IReadOnlyList<SubtitleCue> cues, double maxOffset = 900, IReadOnlyList<double>? ratios = null)
    {
        ratios ??= Ratios.Select(r => r.Ratio).ToList();
        if (speech.Length == 0 || cues.Count == 0) return null;
        var maxSubLength = Mask(cues, ratios.Max()).Length;
        var n = 1;
        while (n < speech.Length + maxSubLength) n <<= 1;
        var refRe = new double[n];
        var refIm = new double[n];
        for (var i = 0; i < speech.Length; i++) refRe[i] = speech[i];
        Fft.Transform(refRe, refIm, false);

        Result? best = null;
        var unchanged = 0.0;
        var maxShift = (int)(maxOffset * Rate);
        foreach (var ratio in ratios)
        {
            var m = Mask(cues, ratio);
            double positives = m.Count(x => x > 0);
            if (positives == 0) continue;
            var re = new double[n];
            var im = new double[n];
            Array.Copy(m, re, m.Length);
            Fft.Transform(re, im, false);
            for (var k = 0; k < n; k++)
            {
                double a = refRe[k], b = refIm[k], c = re[k], d = im[k];
                re[k] = a * c + b * d;
                im[k] = b * c - a * d;
            }
            Fft.Transform(re, im, true);
            int bestShift = 0;
            var bestValue = double.NegativeInfinity;
            for (var shift = -maxShift; shift <= maxShift; shift++)
            {
                var v = re[((shift % n) + n) % n];
                if (v > bestValue) { bestValue = v; bestShift = shift; }
            }
            if (Math.Abs(bestShift) >= maxShift) continue;
            var score = bestValue / positives;
            if (ratio == 1) unchanged = re[0] / positives;
            var candidate = new Result(bestShift / Rate, ratio, score, 0);
            if (best is { } bb)
            {
                var margin = (ratio == 1 || bb.Ratio != 1) ? 0 : 0.02;
                if (score > bb.Score + margin) best = candidate;
            }
            else best = candidate;
        }
        return best == null ? null : best with { UnchangedScore = unchanged };
    }
}

/// FFT radix 2 en place (taille : une puissance de 2). L'inverse est normalisée.
static class Fft
{
    public static void Transform(double[] re, double[] im, bool inverse)
    {
        var n = re.Length;
        if (n <= 1) return;
        var j = 0;
        for (var i = 1; i < n; i++)
        {
            var bit = n >> 1;
            while ((j & bit) != 0) { j ^= bit; bit >>= 1; }
            j |= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (var len = 2; len <= n; len <<= 1)
        {
            var angle = (inverse ? 2 : -2) * Math.PI / len;
            double wr = Math.Cos(angle), wi = Math.Sin(angle);
            for (var i = 0; i < n; i += len)
            {
                double cr = 1, ci = 0;
                for (var k = 0; k < len / 2; k++)
                {
                    int a = i + k, b = a + len / 2;
                    double tr = re[b] * cr - im[b] * ci, ti = re[b] * ci + im[b] * cr;
                    re[b] = re[a] - tr; im[b] = im[a] - ti;
                    re[a] += tr; im[a] += ti;
                    var ncr = cr * wr - ci * wi;
                    ci = cr * wi + ci * wr; cr = ncr;
                }
            }
        }
        if (inverse) { var s = 1.0 / n; for (var i = 0; i < n; i++) { re[i] *= s; im[i] *= s; } }
    }
}
