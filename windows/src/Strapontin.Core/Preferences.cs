using System.Text.Json.Serialization;
namespace Strapontin.Core;

/// La langue voulue, en un mot : elle décide des versions téléchargées, de l'ordre des versions en streaming, et des
/// pistes audio et sous-titres du lecteur.
public enum LanguagePref
{
    [JsonStringEnumMemberName("VF")] VF,
    [JsonStringEnumMemberName("VOSTFR")] VOSTFR,
    [JsonStringEnumMemberName("VO")] VO,
}

public static class LanguagePrefExt
{
    public static readonly LanguagePref[] All = [LanguagePref.VF, LanguagePref.VOSTFR, LanguagePref.VO];

    public static string Short(this LanguagePref l) => l.ToString();

    public static string Label(this LanguagePref l) => l switch
    {
        LanguagePref.VF => "Français (VF)",
        LanguagePref.VOSTFR => "Version originale sous-titrée (VOSTFR)",
        _ => "Version originale sans sous-titres",
    };

    /// Ordre de préférence des versions à télécharger.
    public static List<ReleaseLanguage> ReleaseOrder(this LanguagePref l) => l switch
    {
        LanguagePref.VF => [ReleaseLanguage.Multi, ReleaseLanguage.Vff, ReleaseLanguage.French, ReleaseLanguage.Vfq, ReleaseLanguage.Vostfr],
        LanguagePref.VOSTFR => [ReleaseLanguage.Vostfr, ReleaseLanguage.Multi, ReleaseLanguage.Vff, ReleaseLanguage.French, ReleaseLanguage.Vfq],
        _ => [ReleaseLanguage.Multi, ReleaseLanguage.Vostfr, ReleaseLanguage.Vff, ReleaseLanguage.French, ReleaseLanguage.Vfq],
    };

    /// Langues audio pour mpv (codes ISO), dans l'ordre.
    public static string AudioCodes(this LanguagePref l) => l == LanguagePref.VF
        ? "fre,fra,fr,eng,en"
        // l'original : tout sauf le français, le français en dernier recours
        : "eng,en,jpn,ja,kor,ko,spa,es,ita,it,ger,deu,de,por,pt,fre,fra,fr";

    /// Langues de sous-titres pour mpv.
    public static string SubtitleCodes(this LanguagePref l) => l == LanguagePref.VO ? "" : "fre,fra,fr";

    /// Sous-titres quand l'audio est déjà dans la langue voulue : en VF, seulement les sous-titres « forcés ».
    public static string SubsWithMatchingAudio(this LanguagePref l) => l == LanguagePref.VF ? "forced" : "yes";

    /// D'après l'ancien réglage (langue de recherche des téléchargements).
    public static LanguagePref Migrated(IReadOnlyList<ReleaseLanguage> order) =>
        order.Count > 0 && order[0] == ReleaseLanguage.Vostfr ? LanguagePref.VOSTFR : LanguagePref.VF;
}

/// Les préférences générales : une langue, une qualité, des tailles maximales.
public sealed record MyPreferences
{
    public LanguagePref Language { get; set; } = LanguagePref.VF;
    public QualityChoice Quality { get; set; } = QualityChoice.FullHD;
    /// En Go ; 0 = sans limite.
    public double MaxMovieGB { get; set; } = 4;
    public double MaxEpisodeGB { get; set; } = 2;
}

/// Ce qu'on a choisi pour un film ou une série précise ; passe avant les préférences générales. Pour une série,
/// vaut pour tous ses épisodes (lecture, épisode suivant, téléchargement automatique).
public sealed record TitleChoice
{
    public enum SourceKind { File, Stream }
    public LanguagePref? Language { get; set; }
    public QualityChoice? Quality { get; set; }
    /// Fichier téléchargé (par défaut quand il existe) ou streaming.
    public SourceKind? Source { get; set; }
    /// La version en streaming choisie, par son libellé (« Full HD · VOSTFR »).
    public string? StreamVersion { get; set; }
    public bool IsEmpty => Language == null && Quality == null && Source == null && StreamVersion == null;
}

/// Ordre des versions en streaming d'un titre : celle choisie pour ce titre, puis la langue voulue, puis la qualité
/// la plus proche de celle voulue (au-dessus plutôt qu'en dessous).
public static class StreamRank
{
    public static ReleaseLanguage? LanguageOf(string name)
    {
        var l = " " + new string(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()) + " ";
        if (l.Contains(" vostfr ") || l.Contains(" vost ") || l.Contains(" sub ") || l.Contains(" vosfr ")) return ReleaseLanguage.Vostfr;
        if (l.Contains(" multi ")) return ReleaseLanguage.Multi;
        if (l.Contains(" vff ") || l.Contains(" truefrench ")) return ReleaseLanguage.Vff;
        if (l.Contains(" vfq ")) return ReleaseLanguage.Vfq;
        if (l.Contains(" vf ") || l.Contains(" french ")) return ReleaseLanguage.French;
        return null;
    }

    internal static ChannelQuality Target(QualityChoice q) => q switch
    {
        QualityChoice.Hd720 => ChannelQuality.Hd,
        QualityChoice.FullHD => ChannelQuality.Fhd,
        _ => ChannelQuality.Uhd,
    };

    /// Rang d'une version sans mention de langue mais marquée d'un pays non francophone ; null sinon.
    internal static double? ForeignRank(string name, int count)
    {
        if (IPTVCountry.PrefixCountry(name) is not { } c) return null;
        if (c is "FR" or "BE" or "CH" or "LU" or "MC" or "CA") return null;
        return c is "EN" or "US" or "GB" or "AU" or "IE" or "NZ" ? count : count + 0.5;
    }

    public static List<T> Order<T>(IEnumerable<T> items, Func<T, string> name, Func<T, string> label, LanguagePref language,
                                   QualityChoice quality, string? pinned = null)
    {
        var langs = language.ReleaseOrder();
        var t = Target(quality);
        (int, double, int, int) Key(int i, T x)
        {
            var n = name(x);
            var pin = pinned != null && label(x) == pinned ? 0 : 1;
            // sans mention, une version française du catalogue : comptée comme VF, après les versions étiquetées
            var li = LanguageOf(n) is { } rl && langs.IndexOf(rl) is >= 0 and var idx ? (double?)idx : null;
            // une version d'un autre pays (« IT| », « 🇩🇪 ») : en dernier, l'anglais avant les autres langues
            var lr = li ?? ForeignRank(n, langs.Count) ?? (language == LanguagePref.VF ? 1.5 : langs.Count - 0.5);
            var q = ChannelName.Parse(n).Quality;
            var qs = q == t ? 0 : (q > t ? 1 : 2 + ((int)t - (int)q));
            return (pin, lr, qs, i);
        }
        return items.Select((x, i) => (K: Key(i, x), X: x)).OrderBy(p => p.K).Select(p => p.X).ToList();
    }
}
