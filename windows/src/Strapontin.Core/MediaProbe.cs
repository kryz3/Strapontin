using System.Text;
using System.Text.RegularExpressions;

namespace Strapontin.Core;

/// Les pistes réelles d'un fichier vidéo (son, sous-titres), lues dans son en-tête : pas de supposition d'après le nom.
/// Même logique que sur Mac.
public sealed record MediaTracks(List<MediaTracks.Track> Audio, List<MediaTracks.Track> Subtitles, string? File = null)
{
    /// `Language` : code tel que le fichier le donne (« fre », « eng », « fr-FR »…), null si non précisé.
    public sealed record Track(string? Language, string? Name = null, bool Forced = false);

    /// « Son : anglais · Sous-titres : aucun ».
    public string Summary
    {
        get
        {
            static string List(List<Track> t)
            {
                if (t.Count == 0) return "aucun";
                var seen = new List<string>();
                foreach (var x in t)
                {
                    var n = LanguageName(x.Language, x.Name);
                    if (x.Forced) n += " (forcés)";
                    if (!seen.Contains(n)) seen.Add(n);
                }
                return string.Join(", ", seen);
            }
            return $"Son : {List(Audio)} · Sous-titres : {List(Subtitles)}";
        }
    }

    /// Le fichier a-t-il le son, ou des sous-titres complets, dans cette langue (« fr ») ?
    public (bool Audio, bool Subtitles) Has(string lang) =>
        (Audio.Any(t => Same(lang, t.Language, t.Name)), Subtitles.Any(t => !t.Forced && Same(lang, t.Language, t.Name)));

    static readonly Dictionary<string, string> Names = new()
    {
        ["fr"] = "français", ["fre"] = "français", ["fra"] = "français", ["en"] = "anglais", ["eng"] = "anglais",
        ["es"] = "espagnol", ["spa"] = "espagnol", ["de"] = "allemand", ["ger"] = "allemand", ["deu"] = "allemand",
        ["it"] = "italien", ["ita"] = "italien", ["pt"] = "portugais", ["por"] = "portugais", ["nl"] = "néerlandais", ["dut"] = "néerlandais",
        ["nld"] = "néerlandais", ["ja"] = "japonais", ["jpn"] = "japonais", ["ko"] = "coréen", ["kor"] = "coréen", ["zh"] = "chinois",
        ["chi"] = "chinois", ["zho"] = "chinois", ["ar"] = "arabe", ["ara"] = "arabe", ["ru"] = "russe", ["rus"] = "russe",
        ["pl"] = "polonais", ["pol"] = "polonais", ["tr"] = "turc", ["tur"] = "turc", ["sv"] = "suédois", ["swe"] = "suédois",
        ["da"] = "danois", ["dan"] = "danois", ["no"] = "norvégien", ["nor"] = "norvégien", ["fi"] = "finnois", ["fin"] = "finnois",
        ["hi"] = "hindi", ["hin"] = "hindi", ["he"] = "hébreu", ["heb"] = "hébreu", ["el"] = "grec", ["gre"] = "grec", ["ell"] = "grec",
    };

    /// La langue en clair. Sans code, le nom de la piste (« French », « VFF », « English SDH ») dit souvent la langue.
    public static string LanguageName(string? code, string? title = null)
    {
        if (code?.ToLowerInvariant() is { Length: > 0 } c && c != "und")
        {
            var b = c.Split('-')[0];
            return Names.GetValueOrDefault(b) ?? c;
        }
        if (title?.ToLowerInvariant() is { } t)
        {
            if (Regex.IsMatch(t, @"\bfr|vff|vfq|vfi|truefrench")) return "français";
            if (Regex.IsMatch(t, @"\beng|english")) return "anglais";
        }
        return "langue non précisée";
    }

    static bool Same(string lang, string? code, string? title) => LanguageName(code, title) == LanguageName(lang);
}

public static class MediaProbe
{
    public abstract record Outcome
    {
        public sealed record Tracks(MediaTracks Value) : Outcome;
        /// L'en-tête n'est pas entier dans ce qui a été lu.
        public sealed record NeedMore : Outcome;
        /// Format non lu (ou fichier abîmé).
        public sealed record Unsupported : Outcome;
    }

    public static readonly HashSet<string> VideoExtensions = ["mkv", "mp4", "m4v", "mov", "webm"];

    static bool IsFtyp(byte[] b) => b.Length >= 8 && b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p';

    /// Lit les pistes au début d'un fichier (Matroska : les pistes sont toujours avant les images ; MP4 : si l'index est au début).
    public static Outcome Read(byte[] b)
    {
        if (b.Length >= 4 && b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3) return Matroska.Read(b);
        if (IsFtyp(b)) return MP4.Read(b);
        if (b.Length < 8 || b.Take(8).All(x => x == 0)) return new Outcome.NeedMore();
        return new Outcome.Unsupported();
    }

    /// Fichier entier sur le disque : MP4 dont l'index est à la fin compris.
    public static Outcome ReadFile(string path)
    {
        try
        {
            using var f = System.IO.File.OpenRead(path);
            var head = new byte[(int)Math.Min(f.Length, 8 << 20)];
            f.ReadExactly(head);
            var r = Read(head);
            if (r is Outcome.NeedMore && IsFtyp(head)) return MP4.ReadFile(f);
            return r;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new Outcome.Unsupported(); }
    }

    // Matroska (EBML)

    static class Matroska
    {
        const uint Segment = 0x18538067, TracksId = 0x1654AE6B, TrackEntry = 0xAE, Cluster = 0x1F43B675;
        const uint TrackType = 0x83, Language = 0x22B59C, LanguageBcp47 = 0x22B59D, Name = 0x536E, Forced = 0x55AA;

        static int Lead(byte x) => System.Numerics.BitOperations.LeadingZeroCount((uint)x) - 24;

        /// Identifiant EBML (marqueur de longueur gardé) ; null si les octets manquent.
        static uint? Id(byte[] b, ref int p)
        {
            if (p >= b.Length || b[p] == 0) return null;
            var len = Lead(b[p]) + 1;
            if (len > 4 || p + len > b.Length) return null;
            uint v = 0;
            for (var i = 0; i < len; i++) v = v << 8 | b[p + i];
            p += len;
            return v;
        }

        /// Taille EBML ; -1 = inconnue (segment diffusé en direct).
        static long? Size(byte[] b, ref int p)
        {
            if (p >= b.Length || b[p] == 0) return null;
            var len = Lead(b[p]) + 1;
            if (len > 8 || p + len > b.Length) return null;
            ulong v = (ulong)(b[p] & (0xFF >> len));
            var allOnes = v == (ulong)(0xFF >> len);
            for (var i = 1; i < len; i++) { v = v << 8 | b[p + i]; allOnes = allOnes && b[p + i] == 0xFF; }
            p += len;
            return allOnes ? -1 : (long)v;
        }

        public static Outcome Read(byte[] b)
        {
            var p = 0;
            // en-tête EBML puis segment
            while (p < b.Length)
            {
                if (Id(b, ref p) is not { } i || Size(b, ref p) is not { } s) return new Outcome.NeedMore();
                if (i == Segment) return ReadSegment(b, p, s < 0 ? long.MaxValue : p + s);
                if (s < 0) return new Outcome.Unsupported();
                p += (int)Math.Min(s, int.MaxValue - p);
            }
            return new Outcome.NeedMore();
        }

        static Outcome ReadSegment(byte[] b, int start, long end)
        {
            var p = start;
            while (p < Math.Min(end, b.Length))
            {
                if (Id(b, ref p) is not { } i || Size(b, ref p) is not { } s) return new Outcome.NeedMore();
                if (i == Cluster) return new Outcome.Unsupported();   // des images avant les pistes : fichier anormal
                if (s < 0) return new Outcome.Unsupported();
                if (i == TracksId)
                {
                    if (p + s > b.Length) return new Outcome.NeedMore();
                    return new Outcome.Tracks(ReadTracks(b, p, p + (int)s));
                }
                if (p + s > int.MaxValue) return new Outcome.NeedMore();
                p += (int)s;
            }
            return p >= end ? new Outcome.Unsupported() : new Outcome.NeedMore();
        }

        static MediaTracks ReadTracks(byte[] b, int start, int end)
        {
            var audio = new List<MediaTracks.Track>();
            var subs = new List<MediaTracks.Track>();
            var p = start;
            while (p < end)
            {
                if (Id(b, ref p) is not { } i || Size(b, ref p) is not { } s || s < 0) break;
                var e = (int)Math.Min(p + s, end);
                if (i == TrackEntry)
                {
                    int type = 0;
                    string? lang = null, bcp = null, title = null;
                    var isForced = false;
                    var q = p;
                    while (q < e)
                    {
                        if (Id(b, ref q) is not { } ci || Size(b, ref q) is not { } cs || cs < 0 || q + cs > e) break;
                        var v = b.AsSpan(q, (int)cs);
                        switch (ci)
                        {
                            case TrackType: type = Int(v); break;
                            case Language: lang = Text(v); break;
                            case LanguageBcp47: bcp = Text(v); break;
                            case Name: title = Text(v); break;
                            case Forced: isForced = Int(v) != 0; break;
                        }
                        q += (int)cs;
                    }
                    // sans élément Language, Matroska dit « eng » par défaut
                    var named = title != null && Regex.IsMatch(title.ToLowerInvariant(), "forc|forced");
                    var t = new MediaTracks.Track(bcp ?? lang ?? "eng", title, isForced || named);
                    if (type == 2) audio.Add(t); else if (type == 17) subs.Add(t);
                }
                p = e;
            }
            return new MediaTracks(audio, subs);
        }

        static int Int(ReadOnlySpan<byte> v)
        {
            var n = 0;
            foreach (var x in v) n = n << 8 | x;
            return n;
        }

        static string? Text(ReadOnlySpan<byte> v)
        {
            var z = v.IndexOf((byte)0);
            var s = Encoding.UTF8.GetString(z >= 0 ? v[..z] : v).Trim();
            return s.Length == 0 ? null : s;
        }
    }

    // MP4 / MOV

    static class MP4
    {
        static uint Be32(byte[] b, int p) => (uint)(b[p] << 24 | b[p + 1] << 16 | b[p + 2] << 8 | b[p + 3]);
        static ulong Be64(byte[] b, int p) => (ulong)Be32(b, p) << 32 | Be32(b, p + 4);
        static string Type(byte[] b, int p) => Encoding.ASCII.GetString(b, p, 4);

        /// Le début du fichier.
        public static Outcome Read(byte[] b)
        {
            long p = 0;
            while (p + 8 <= b.Length)
            {
                long size = Be32(b, (int)p);
                var type = Type(b, (int)p + 4);
                var header = 8;
                if (size == 1)
                {
                    if (p + 16 > b.Length) return new Outcome.NeedMore();
                    size = (long)Be64(b, (int)p + 8);
                    header = 16;
                }
                if (size == 0) return new Outcome.NeedMore();
                if (size < header) return new Outcome.Unsupported();
                if (type == "moov")
                {
                    if (p + size > b.Length) return new Outcome.NeedMore();
                    return new Outcome.Tracks(Moov(b, (int)p + header, (int)(p + size)));
                }
                if (type == "mdat") return new Outcome.NeedMore();   // index à la fin : il faudra le fichier entier
                p += size;
            }
            return new Outcome.NeedMore();
        }

        /// Fichier entier : va chercher l'index (« moov ») où qu'il soit.
        public static Outcome ReadFile(Stream f)
        {
            var fileSize = f.Length;
            long off = 0;
            var h = new byte[16];
            while (off + 8 <= fileSize)
            {
                f.Position = off;
                var n = f.ReadAtLeast(h, 8, throwOnEndOfStream: false);
                if (n < 8) return new Outcome.Unsupported();
                long size = Be32(h, 0);
                var type = Type(h, 4);
                long header = 8;
                if (size == 1 && n >= 16) { size = (long)Be64(h, 8); header = 16; }
                if (size == 0) size = fileSize - off;
                if (size < header) return new Outcome.Unsupported();
                if (type == "moov")
                {
                    if (size >= 64 << 20) return new Outcome.Unsupported();
                    f.Position = off + header;
                    var body = new byte[size - header];
                    var got = f.ReadAtLeast(body, body.Length, throwOnEndOfStream: false);
                    return new Outcome.Tracks(Moov(body, 0, got));
                }
                off += size;
            }
            return new Outcome.Unsupported();
        }

        static List<(string Type, int Start, int End)> Children(byte[] b, int start, int end)
        {
            var output = new List<(string, int, int)>();
            var p = start;
            while (p + 8 <= end)
            {
                var size = (long)Be32(b, p);
                var type = Type(b, p + 4);
                if (size < 8 || p + size > end) break;
                output.Add((type, p + 8, (int)(p + size)));
                p += (int)size;
            }
            return output;
        }

        static MediaTracks Moov(byte[] b, int start, int end)
        {
            var audio = new List<MediaTracks.Track>();
            var subs = new List<MediaTracks.Track>();
            foreach (var trak in Children(b, start, end).Where(c => c.Type == "trak"))
            {
                var mdia = Children(b, trak.Start, trak.End).FirstOrDefault(c => c.Type == "mdia");
                if (mdia.Type == null) continue;
                var kids = Children(b, mdia.Start, mdia.End);
                var handler = "";
                string? lang = null;
                var h = kids.FirstOrDefault(c => c.Type == "hdlr");
                if (h.Type != null && h.Start + 12 <= h.End) handler = Type(b, h.Start + 8);
                var m = kids.FirstOrDefault(c => c.Type == "mdhd");
                if (m.Type != null && m.Start < m.End)
                {
                    var lp = m.Start + (b[m.Start] == 1 ? 32 : 20);
                    if (lp + 2 <= m.End)
                    {
                        var v = (ushort)(b[lp] << 8 | b[lp + 1]);
                        var code = new string([(char)(((v >> 10) & 31) + 0x60), (char)(((v >> 5) & 31) + 0x60), (char)((v & 31) + 0x60)]);
                        lang = code == "und" || v == 0 ? null : code;
                    }
                }
                var t = new MediaTracks.Track(lang);
                if (handler == "soun") audio.Add(t);
                else if (handler is "sbtl" or "text" or "subt" or "clcp") subs.Add(t);
            }
            return new MediaTracks(audio, subs);
        }
    }
}

/// Fichiers d'un torrent en cours, et les morceaux reçus (bit à 1, octet de poids fort d'abord).
public sealed record TorrentContent(List<TorrentContent.File> Files, byte[] Pieces, long PieceSize, string DownloadDir, bool Sequential, double Progress)
{
    public sealed record File(string Name, long Length, long Done);

    /// La première vidéo dans l'ordre des noms (premier épisode d'une saison), sans les extraits ni les bonus.
    public int? FirstVideo
    {
        get
        {
            var videos = Enumerable.Range(0, Files.Count).Where(i =>
            {
                var n = Files[i].Name.ToLowerInvariant();
                return MediaProbe.VideoExtensions.Contains(Path.GetExtension(n).TrimStart('.')) && !n.Contains("sample");
            }).ToList();
            if (videos.Count == 0) return null;
            return videos.OrderBy(i => Files[i].Name, NaturalComparer.Instance).First();
        }
    }

    /// Position du fichier dans le torrent (les fichiers sont mis bout à bout dans les morceaux).
    public long Offset(int index) => Files.Take(index).Sum(f => f.Length);

    /// Les `bytes` premiers octets du fichier sont-ils tous reçus ?
    public bool HasStart(int index, long bytes)
    {
        if (index >= Files.Count || PieceSize <= 0) return false;
        var f = Files[index];
        if (f.Done >= f.Length) return true;
        var start = Offset(index);
        var end = start + Math.Min(bytes, f.Length);
        if (end <= start) return false;
        for (var piece = start / PieceSize; piece <= (end - 1) / PieceSize; piece++)
        {
            var b = (int)(piece / 8);
            if (b >= Pieces.Length || (Pieces[b] & (0x80 >> (int)(piece % 8))) == 0) return false;
        }
        return true;
    }
}

/// Tri « naturel » des noms (« E2 » avant « E10 »), comme le Finder.
public sealed class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? a, string? b)
    {
        if (a == null || b == null) return string.Compare(a, b, StringComparison.Ordinal);
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[j]))
            {
                var si = i; while (i < a.Length && char.IsAsciiDigit(a[i])) i++;
                var sj = j; while (j < b.Length && char.IsAsciiDigit(b[j])) j++;
                var na = a[si..i].TrimStart('0');
                var nb = b[sj..j].TrimStart('0');
                if (na.Length != nb.Length) return na.Length.CompareTo(nb.Length);
                var c = string.CompareOrdinal(na, nb);
                if (c != 0) return c;
            }
            else
            {
                var c = string.Compare(a[i].ToString(), b[j].ToString(), StringComparison.CurrentCultureIgnoreCase);
                if (c != 0) return c;
                i++; j++;
            }
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }
}
