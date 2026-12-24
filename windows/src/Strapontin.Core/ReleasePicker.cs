using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Strapontin.Core;

/// Intervalle fermé d'entiers (les `ClosedRange<Int>` de la version Mac).
public readonly record struct IntRange(int Lo, int Hi)
{
    public bool Contains(int x) => x >= Lo && x <= Hi;
    public IEnumerable<int> Values => Enumerable.Range(Lo, Hi - Lo + 1);
}

/// Ce qu'on lit dans un nom de release (« The.Bear.S03E02.MULTi.1080p.WEB.H264-XXX »).
public sealed record ReleaseInfo
{
    public string Title { get; init; } = "";
    public int? Year { get; init; }
    public int? Season { get; init; }
    public int? Episode { get; init; }
    /// Dernier épisode si la release en contient plusieurs (« S01E01E02 »).
    public int? EpisodeEnd { get; init; }
    /// Saison complète (S03, « Saison 3 », « Intégrale » ne compte pas : trop ambigu).
    public bool IsSeasonPack { get; init; }
    public int? Resolution { get; init; }       // 2160, 1080, 720, 480
    public ReleaseLanguage? Language { get; init; }
    public string? Quality { get; init; }       // libellé du FilenameParser, pour l'affichage

    public static ReleaseInfo Parse(string releaseName)
    {
        // FilenameParser attend un chemin : sans extension, « .H265-GRP » serait pris pour l'extension
        var p = FilenameParser.Parse("/" + releaseName.Replace("/", " ").Replace("\\", " ") + ".mkv");
        var l = releaseName.ToLowerInvariant();
        bool Has(string re) => Regex.IsMatch(l, re);

        int? res = null;
        if (Has(@"2160p|\b4k\b|\buhd\b")) res = 2160;
        else if (Has("1080[pi]")) res = 1080;
        else if (Has("720p")) res = 720;
        else if (Has(@"480p|\bsd\b|\bdvdrip\b|\bxvid\b")) res = 480;

        var info = new ReleaseInfo
        {
            Title = p.Title, Year = p.Year, Season = p.Season, Episode = p.Episode, IsSeasonPack = false,
            Resolution = res, Language = ReleaseLanguageExt.Detect(l), Quality = p.Quality,
        };

        if (!p.IsEpisode)
        {
            var r = Regex.Match(releaseName, @"\bs(\d{1,2})(?!\s?e\d)\b", RegexOptions.IgnoreCase);
            if (r.Success)
            {
                var s = int.Parse(r.Groups[1].Value);
                // titre = ce qui précède « S03 »
                var t = FilenameParser.Parse("/" + releaseName[..r.Index].Replace("/", " ").Replace("\\", " ") + ".mkv");
                info = info with { Title = t.Title, Year = t.Year, Season = s, Episode = null, IsSeasonPack = true };
            }
        }
        // noms à la française des sites publics : « Série - Saison 3 FRENCH », « Série Saison 2 Episode 4 »
        if (info.Season == null &&
            FilenameParser.FirstMatch(@"(?i)(?:^|[\s._\-\[(])(?:saison|season)[\s._]?(\d{1,2})(?:[\s._\-]+(?:episode|épisode|ep|e)[\s._]?(\d{1,3}))?(?![\d])", releaseName) is { } fm)
        {
            var before = releaseName[..fm.Index].Trim(' ', '-', '.', '_', '[', '(');
            var t = FilenameParser.Parse("/" + before.Replace("/", " ").Replace("\\", " ") + ".mkv");
            int? ep = fm.Groups[2].Success ? int.Parse(fm.Groups[2].Value) : null;
            info = info with { Title = t.Title, Year = t.Year, Season = int.Parse(fm.Groups[1].Value), Episode = ep, IsSeasonPack = ep == null };
        }
        if (info.Season != null && info.Episode is { } e) info = info with { EpisodeEnd = EpisodeEndIn(releaseName, e) };
        // « Shogun.S01.1980 » : l'année juste après la saison dit de quelle série il s'agit
        if (info.Season != null && info.Year == null &&
            FilenameParser.FirstMatch(@"(?i)\bs\d{1,2}(?:\s?e\d{1,4})?[\s._(]+((?:19|20)\d{2})(?![\dp])", releaseName) is { } m)
            info = info with { Year = int.Parse(m.Groups[1].Value) };
        return info;
    }

    /// Épisodes contenus dans la release : « S01E03 » → 3...3, « S01E01E02 » → 1...2, saison complète → null.
    public IntRange? Episodes => Episode is { } first ? new IntRange(first, Math.Max(first, EpisodeEnd ?? first)) : null;

    /// Release d'épisode(s) contenant cet épisode (une saison complète n'en est pas une).
    public bool IsRelease(int season, int episode) => Season == season && Episodes?.Contains(episode) == true;

    /// Fin d'un groupe d'épisodes : « S01E01E02 », « S01E01-E03 », « S01E01-03 ». Pas « S01E03-1080p ».
    internal static int? EpisodeEndIn(string name, int first)
    {
        const string pattern = @"(?i)\bs\d{1,2}\s?e\d{1,4}((?:[\s._&+-]{0,3}e\d{1,4}(?!\d))+|-\d{1,4}(?![\dp]))";
        if (FilenameParser.FirstMatch(pattern, name) is not { } m) return null;
        var nums = Regex.Split(m.Groups[1].Value, @"\D+").Where(x => x.Length > 0).ToList();
        if (nums.Count == 0 || !int.TryParse(nums[^1], out var last)) return null;
        return last > first && last - first < 100 ? last : null;
    }
}

// mêmes valeurs enregistrées que la version Mac
public enum ReleaseLanguage
{
    [JsonStringEnumMemberName("MULTi")] Multi,
    [JsonStringEnumMemberName("VFF")] Vff,
    [JsonStringEnumMemberName("VFQ")] Vfq,
    [JsonStringEnumMemberName("FRENCH")] French,
    [JsonStringEnumMemberName("VOSTFR")] Vostfr,
    [JsonStringEnumMemberName("VO")] Vo,
}

public static class ReleaseLanguageExt
{
    public static string Label(this ReleaseLanguage l) => l switch
    {
        ReleaseLanguage.Multi => "MULTi", ReleaseLanguage.Vff => "VFF", ReleaseLanguage.Vfq => "VFQ",
        ReleaseLanguage.French => "FRENCH", ReleaseLanguage.Vostfr => "VOSTFR", _ => "VO",
    };

    internal static ReleaseLanguage? Detect(string l)
    {
        bool Has(string re) => Regex.IsMatch(l, re);
        if (Has(@"\bmulti(\b|vf|vof|truefrench)")) return ReleaseLanguage.Multi;   // « MULTiVOF » collé, courant
        if (Has(@"\bvostfr\b|\bvosfr\b|\bsubfrench\b")) return ReleaseLanguage.Vostfr;
        if (Has(@"\bvff\b|\btruefrench\b|\bvf2\b")) return ReleaseLanguage.Vff;   // VF2 = VFF + VFQ
        if (Has(@"\bvfq\b")) return ReleaseLanguage.Vfq;
        // VOF = version originale française (documentaires, films français), courant sur les indexeurs français
        if (Has(@"\bfrench\b|\bvfi?\b|\bvof\b")) return ReleaseLanguage.French;
        return null;
    }
}

/// La qualité voulue, en termes simples (Réglages › Téléchargements, ou par série depuis sa fiche).
public enum QualityChoice
{
    [JsonStringEnumMemberName("720p")] Hd720,
    [JsonStringEnumMemberName("1080p")] FullHD,
    [JsonStringEnumMemberName("4K si disponible")] UhdIfAvailable,
    [JsonStringEnumMemberName("La meilleure")] Best,
}

public static class QualityChoiceExt
{
    public static readonly QualityChoice[] All = [QualityChoice.Hd720, QualityChoice.FullHD, QualityChoice.UhdIfAvailable, QualityChoice.Best];

    public static string Label(this QualityChoice q) => q switch
    {
        QualityChoice.Hd720 => "720p", QualityChoice.FullHD => "1080p", QualityChoice.UhdIfAvailable => "4K si disponible", _ => "La meilleure",
    };

    /// (résolution visée, résolution maximale acceptée)
    internal static (int Target, int Max) Resolutions(this QualityChoice q) => q switch
    {
        QualityChoice.Hd720 => (720, 1080),
        QualityChoice.FullHD => (1080, 1080),
        _ => (2160, 2160),
    };
}

/// Préférences de choix d'une release.
public sealed record GrabPreferences
{
    /// Résolution visée ; on accepte en dessous seulement si rien d'autre.
    public int Resolution { get; set; } = 1080;
    public int MaxResolution { get; set; } = 1080;
    public List<ReleaseLanguage> Languages { get; set; } =
        [ReleaseLanguage.Multi, ReleaseLanguage.Vff, ReleaseLanguage.French, ReleaseLanguage.Vfq, ReleaseLanguage.Vostfr];
    public int MinSeeders { get; set; } = 1;
    public double MaxSizeGB { get; set; }                      // 0 = pas de limite
    public List<string> AvoidWords { get; set; } = ["cam", "hdcam", "telesync", "ts", "screener"];

    QualityChoice? quality;
    /// Qualité choisie dans les réglages ; fixe `Resolution` et `MaxResolution`. Absente d'un ancien fichier
    /// (seulement une résolution visée) : déduite de la résolution, comme sur Mac.
    public QualityChoice Quality
    {
        get => quality ?? (Resolution >= 2160 ? QualityChoice.UhdIfAvailable : Resolution <= 720 ? QualityChoice.Hd720 : QualityChoice.FullHD);
        set { quality = value; (Resolution, MaxResolution) = value.Resolutions(); }
    }

    /// Taille maximale d'un épisode seul, en Go (0 = pas de limite ; les saisons complètes ne sont pas concernées).
    public double MaxEpisodeGB { get; set; }
    /// Une série déjà commencée garde la qualité et la source de ses épisodes (1080p WEB, 4K BluRay…).
    public bool MatchExisting { get; set; } = true;

    /// Avec la qualité propre à une série, si elle en a une.
    public GrabPreferences Overriding(QualityChoice? q) => q is { } v ? (this with { Languages = [.. Languages], AvoidWords = [.. AvoidWords] }).WithQuality(v) : this;

    GrabPreferences WithQuality(QualityChoice q) { Quality = q; return this; }

    /// Les préférences de téléchargement d'un titre : générales, puis ce qu'on a choisi pour lui.
    public GrabPreferences Applying(MyPreferences mine, TitleChoice? choice)
    {
        var p = this with { AvoidWords = [.. AvoidWords] };
        p.Languages = (choice?.Language ?? mine.Language).ReleaseOrder();
        p.Quality = choice?.Quality ?? mine.Quality;
        p.MaxSizeGB = mine.MaxMovieGB;
        p.MaxEpisodeGB = mine.MaxEpisodeGB;
        return p;
    }
}

/// La « signature » des épisodes déjà téléchargés d'une série : résolution et source les plus fréquentes.
public sealed record SeriesStyle(int? Resolution, string? Source)
{
    public static string? SourceOf(string name)
    {
        var l = name.ToLowerInvariant();
        bool Has(string re) => Regex.IsMatch(l, re);
        if (Has(@"\b(remux|blu-?ray|bdrip|brrip|bdmv)\b")) return "bluray";
        if (Has(@"\b(web-?dl|webrip|web|nf|amzn|dsnp|hmax|atvp)\b")) return "web";
        if (Has(@"\bhdtv\b")) return "hdtv";
        return null;
    }

    /// D'après les noms des fichiers déjà là (null s'il n'y en a pas).
    public static SeriesStyle? From(IReadOnlyCollection<string> names)
    {
        if (names.Count == 0) return null;
        static T? MostCommon<T>(IEnumerable<T> values) where T : struct =>
            values.GroupBy(v => v).OrderByDescending(g => g.Count()).Select(g => (T?)g.Key).FirstOrDefault();
        var infos = names.Select(ReleaseInfo.Parse).ToList();
        var src = names.Select(SourceOf).OfType<string>().GroupBy(v => v).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;
        var style = new SeriesStyle(MostCommon(infos.Select(i => i.Resolution).OfType<int>()), src);
        return style.Resolution == null && style.Source == null ? null : style;
    }
}

public static class ReleasePicker
{
    /// Note une release ; null = rejetée. Plus c'est haut, mieux c'est.
    public static double? Score(TorznabItem item, ReleaseInfo info, GrabPreferences prefs, SeriesStyle? style = null)
    {
        if (item.Seeders is { } s && s < prefs.MinSeeders) return null;
        if (prefs.MaxSizeGB > 0 && item.Size > prefs.MaxSizeGB * 1_073_741_824) return null;
        if (prefs.MaxEpisodeGB > 0 && info.Episode != null && !info.IsSeasonPack && item.Size > prefs.MaxEpisodeGB * 1_073_741_824) return null;
        var words = Regex.Split(item.Title.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(w => w.Length > 0).ToHashSet();
        if (prefs.AvoidWords.Any(w => words.Contains(w.ToLowerInvariant()))) return null;
        if (info.Resolution is { } rr && rr > prefs.MaxResolution) return null;
        if (info.Language is not { } lang) return null;
        var li = prefs.Languages.IndexOf(lang);
        if (li < 0) return null;

        var score = 0.0;
        score += (prefs.Languages.Count - li) * 100.0;            // la langue d'abord
        if (info.Resolution is { } r)
        {
            if (r == prefs.Resolution) score += 80;
            else if (r > prefs.Resolution) score += 50;
            else score += 20 + r / 100.0;                         // en dessous : la plus haute
        }
        else score += 10;
        // « La meilleure » : à résolution égale, la meilleure source
        if (prefs.Quality == QualityChoice.Best)
        {
            switch (SeriesStyle.SourceOf(item.Title))
            {
                case "bluray": score += 12; break;
                case "web": score += 6; break;
            }
        }
        // même qualité et même source que les épisodes déjà là
        if (prefs.MatchExisting && style != null)
        {
            if (style.Resolution is { } sr && info.Resolution == sr) score += 60;
            if (style.Source is { } src && SeriesStyle.SourceOf(item.Title) == src) score += 25;
        }
        if (item.IsFreeleech) score += 15;
        score += Math.Min(30, Math.Log2(Math.Max(1, item.Seeders ?? 1)) * 4);   // 1 → 0, 128 → 28
        return score;
    }

    public static (TorznabItem Item, ReleaseInfo Info)? Best(IEnumerable<TorznabItem> items, GrabPreferences prefs, SeriesStyle? style,
                                                             Func<ReleaseInfo, bool> accept)
    {
        (TorznabItem, ReleaseInfo, double)? best = null;
        foreach (var it in items)
        {
            var info = ReleaseInfo.Parse(it.ReleaseName);
            if (!accept(info) || Score(it, info, prefs, style) is not { } s) continue;
            if (best == null || s > best.Value.Item3) best = (it, info, s);
        }
        return best is { } b ? (b.Item1, b.Item2) : null;
    }

    /// Comparaison de titres tolérante (accents, ponctuation, « The », « & »).
    public static bool SameTitle(string a, string b) => Normalize(a) == Normalize(b);

    internal static string Normalize(string s)
    {
        var t = CatalogSearch.Fold(s).Replace("&", " and ");
        var w = Regex.Split(t, @"[^\p{L}\p{N}]+").Where(x => x.Length > 0).ToList();
        return string.Join(' ', w.FirstOrDefault() == "the" ? w.Skip(1) : w);
    }
}
