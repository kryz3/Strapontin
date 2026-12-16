using System.Text;

namespace Strapontin.Core;

/// Pays d'une chaîne ou d'un titre IPTV, déduit de ce que les fournisseurs écrivent : `tvg-country`, préfixes du groupe ou
/// du nom (`FR|`, `|FR|`, `FR:`, `[FR]`, `FRANCE`, `🇫🇷`), et en dernier recours le suffixe du tvg-id (`tf1.fr`).
///
/// Code renvoyé : ISO 3166 (`FR`, `GB`…) ou une région quand les fournisseurs regroupent ainsi (`ARAB`, `EXYU`, `LATAM`,
/// `AFR`, `MAGHREB`).
public static class IPTVCountry
{
    public static readonly Dictionary<string, (string Label, string Flag)> Regions = new()
    {
        ["ARAB"] = ("Arabe", "🌍"), ["EXYU"] = ("Ex-Yougoslavie", "🌍"), ["LATAM"] = ("Amérique latine", "🌎"),
        ["AFR"] = ("Afrique", "🌍"), ["MAGHREB"] = ("Maghreb", "🌍"), ["KURD"] = ("Kurde", "🌍"),
    };

    /// Mots qui ressemblent à un code pays mais n'en sont pas dans une playlist (TV = Tuvalu, HD…).
    static readonly HashSet<string> NotCountries =
        ["TV", "HD", "SD", "FM", "VIP", "UHD", "FHD", "4K", "EN", "VO", "VF", "OK", "NO SIGNAL", "EU", "AM", "AS", "XX", "XXX", "PPV", "UEFA"];

    static readonly Dictionary<string, string> Aliases = new()
    {
        ["USA"] = "US", ["UK"] = "GB", ["ENGLAND"] = "GB", ["GER"] = "DE", ["DEU"] = "DE", ["ITA"] = "IT", ["ESP"] = "ES",
        ["POR"] = "PT", ["PRT"] = "PT", ["NED"] = "NL", ["HOL"] = "NL", ["HOLLAND"] = "NL", ["BEL"] = "BE", ["SUI"] = "CH", ["SWISS"] = "CH",
        ["AUT"] = "AT", ["POL"] = "PL", ["TUR"] = "TR", ["GRE"] = "GR", ["ALB"] = "AL", ["RUS"] = "RU", ["UKR"] = "UA", ["SWE"] = "SE",
        ["NOR"] = "NO", ["DEN"] = "DK", ["FIN"] = "FI", ["IND"] = "IN", ["PAK"] = "PK", ["CAN"] = "CA", ["MEX"] = "MX", ["BRA"] = "BR",
        ["ARG"] = "AR", ["QC"] = "CA", ["QUEBEC"] = "CA", ["FRA"] = "FR", ["ROU"] = "RO", ["ROM"] = "RO", ["BUL"] = "BG", ["HUN"] = "HU",
        ["CZE"] = "CZ", ["SVK"] = "SK", ["CRO"] = "HR", ["SRB"] = "RS", ["BIH"] = "BA", ["SLO"] = "SI", ["MKD"] = "MK", ["IRL"] = "IE",
        ["ISR"] = "IL", ["IRN"] = "IR", ["KOR"] = "KR", ["JPN"] = "JP", ["CHN"] = "CN", ["AUS"] = "AU", ["NZL"] = "NZ", ["ZAF"] = "ZA",
        ["MAR"] = "MA", ["ALG"] = "DZ", ["DZA"] = "DZ", ["TUN"] = "TN", ["EGY"] = "EG", ["KSA"] = "SA", ["UAE"] = "AE",
        ["VIET"] = "VN", ["PHI"] = "PH", ["THA"] = "TH", ["CARIB"] = "LATAM",
        ["AR"] = "ARAB", ["ARA"] = "ARAB", ["ARB"] = "ARAB", ["ARAB"] = "ARAB", ["ARABIC"] = "ARAB", ["ARABE"] = "ARAB",
        ["EXYU"] = "EXYU", ["EX-YU"] = "EXYU", ["EX YU"] = "EXYU", ["YU"] = "EXYU", ["BALKAN"] = "EXYU",
        ["LATINO"] = "LATAM", ["LATAM"] = "LATAM", ["LAT"] = "LATAM", ["LATIN"] = "LATAM",
        ["ITALIA"] = "IT", ["DEUTSCHLAND"] = "DE", ["ESPANA"] = "ES", ["NEDERLAND"] = "NL", ["BELGIE"] = "BE", ["SCHWEIZ"] = "CH",
        ["OSTERREICH"] = "AT", ["POLSKA"] = "PL", ["TURKIYE"] = "TR", ["ELLADA"] = "GR", ["SVERIGE"] = "SE", ["NORGE"] = "NO",
        ["DANMARK"] = "DK", ["SUOMI"] = "FI", ["HRVATSKA"] = "HR", ["SRBIJA"] = "RS", ["MAGYARORSZAG"] = "HU", ["CESKO"] = "CZ",
        ["BRASIL"] = "BR", ["SHQIPERIA"] = "AL",
        ["AFR"] = "AFR", ["AFRICA"] = "AFR", ["AFRIQUE"] = "AFR", ["MAGHREB"] = "MAGHREB",
        // préfixes relevés dans de vraies listes (« SW| », « IC| », « KU| », « AF| » = Afrique francophone, « DSTV| »)
        ["AF"] = "AFR", ["DSTV"] = "AFR", ["SW"] = "SE", ["IC"] = "IS", ["KU"] = "KURD", ["KURDISH"] = "KURD", ["KURDE"] = "KURD",
        ["CAR"] = "LATAM", ["CARIBBEAN"] = "LATAM", ["CARAIBES"] = "LATAM", ["TURK"] = "TR", ["UKRAINE"] = "UA", ["PERSIAN"] = "IR",
        ["HINDI"] = "IN", ["VIETNAM"] = "VN",
    };

    static readonly HashSet<string> Iso = CountryNames.All.Keys.ToHashSet();

    /// Noms de pays (anglais et français, sans accents, en majuscules) → code.
    static readonly Dictionary<string, string> Names = BuildNames();

    static Dictionary<string, string> BuildNames()
    {
        var outp = new Dictionary<string, string>();
        foreach (var (code, (en, fr)) in CountryNames.All)
        {
            outp[FoldUp(en)] = code;
            outp[FoldUp(fr)] = code;
        }
        return outp;
    }

    internal static string FoldUp(string s) => Uni.Fold(s).ToUpperInvariant().Trim();

    /// Abréviations assez sûres pour valoir même en premier mot d'un titre (« USA Network », « GER Sport »).
    static readonly HashSet<string> SafeFirstWords = ["USA", "GER", "ITA", "ESP", "FRA", "TUR", "KSA", "UAE", "EXYU", "NED", "TURK"];

    /// Un morceau isolé (entre séparateurs) qui désigne un pays ? Sinon (`alone` faux) un premier mot : noms complets
    /// et abréviations sûres seulement.
    static string? Code(string raw, bool alone)
    {
        var t = FoldUp(raw);
        if (t.Length == 0 || NotCountries.Contains(t)) return null;
        if (Aliases.TryGetValue(t, out var a) && (alone || t.Length >= 5 || SafeFirstWords.Contains(t))) return a;
        if (t.Length == 2 && Iso.Contains(t) && alone) return t;
        if (t.Length >= 4 && Names.TryGetValue(t, out var c)) return c;
        // « UEFA-PL », « 24/7-AR », « AR-SP » : un des morceaux
        if (alone && (t.Contains('-') || t.Contains('/')))
            foreach (var part in t.Split('-', '/'))
                if (part.Length >= 2 && Code(part, true) is { } pc) return pc;
        return null;
    }

    /// Le pays en tête d'un nom de version (« IT| Titre », « EN - Titre », drapeau) ; « EN » pour l'anglais.
    public static string? PrefixCountry(string name)
    {
        var t = name.Trim();
        var i = t.IndexOfAny(['|', ':']);
        if (i >= 0 && i <= 5)
        {
            var head = FoldUp(t[..i].Trim(' ', '[', '('));
            if (head is "EN" or "ENG") return "EN";
            // « SW| », « GE| » : les fournisseurs ont leurs propres codes, tous comptent comme un pays
            if (head.Length is >= 2 and <= 3 && head.All(char.IsLetter) && !Noise.Contains(head))
                return Code(head, true) ?? head;
        }
        if (StripPrefix(t).Country is { } c) return c;
        return FlagCode(t);
    }

    static string? FlagCode(string s)
    {
        var runes = s.EnumerateRunes().ToList();
        for (var i = 0; i + 1 < runes.Count; i++)
        {
            int a = runes[i].Value, b = runes[i + 1].Value;
            if (a is >= 0x1F1E6 and <= 0x1F1FF && b is >= 0x1F1E6 and <= 0x1F1FF)
            {
                var code = $"{(char)(a - 0x1F1E6 + 65)}{(char)(b - 0x1F1E6 + 65)}";
                return code == "UK" ? "GB" : code;
            }
        }
        return null;
    }

    static readonly string Strong = "|:[](){}/▎┃│•★✦*#»«";

    /// Mots de rangement que les fournisseurs mettent avant le pays (« VOD FR | Action », « VIP UK: Sport »).
    static readonly HashSet<string> Noise =
    [
        "VOD", "VIP", "4K", "HD", "FHD", "UHD", "SD", "LIVE", "PPV", "TV", "24/7", "MOVIES", "FILMS", "SERIES", "SERIE",
        // continents en tête des groupes (« EU | FRANCE GENERALE », « AM | USA NBC »)
        "EU", "AM", "AS", "XX", "XXX", "TOP",
        // langues après le pays (« IN| TELUGU| Titre »)
        "TELUGU", "TAMIL", "MALAYALAM", "KANNADA", "PUNJABI", "MARATHI", "BENGALI", "GUJARATI",
        "URDU", "MULTI", "MULTI-SUB", "VOSTFR", "VF", "SUB", "DUB",
    ];

    static string DropNoise(string s)
    {
        var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 1 && Noise.Contains(FoldUp(words[0]))) words.RemoveAt(0);
        return string.Join(' ', words);
    }

    internal static string? FromText(string rawText)
    {
        if (FlagCode(rawText) is { } f) return f;
        var text = DropNoise(rawText.Trim());
        // « FR - Sport » : le tiret entouré d'espaces sépare aussi
        var normalized = text.Replace(" - ", "|").Replace(" – ", "|");
        var parts = normalized.Split(Strong.ToCharArray()).Select(p => DropNoise(p.Trim())).ToList();
        var hasSeparator = parts.Count > 1;
        var afterContinent = false;
        foreach (var p in parts.Where(p => p.Length > 0))
        {
            if (Code(p, hasSeparator) is { } c) return c;
            var firstWord = p.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            // « EU | UK GENERAL » : après un continent, le premier mot est le pays, même en deux lettres
            if (afterContinent && firstWord != null && Code(firstWord, true) is { } c2) return c2;
            afterContinent = Noise.Contains(FoldUp(p));
            // « VIP | FRANCE SPORT » : premier mot du morceau
            if (hasSeparator && firstWord is { Length: >= 3 } && Code(firstWord, false) is { } c3) return c3;
        }
        // « FR-Sport », « FRANCE 2 » : premier mot
        var first = normalized.Trim().Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var firstFolded = FoldUp(first);
        if (firstFolded.Length >= 3 && Code(first, false) is { } c4) return c4;
        // « FR-Sport » : deux lettres collées à un tiret ou un point
        if (firstFolded.Length == 2)
        {
            var i = normalized.IndexOfAny(['-', '_', '.']);
            if (i >= 0 && FoldUp(normalized[..i]) == firstFolded && (Iso.Contains(firstFolded) || Aliases.ContainsKey(firstFolded)))
                return Code(first, true);
        }
        return null;
    }

    /// Retire le pays écrit devant un nom de chaîne avec un séparateur (« FR| », « |FR| », « FR: », « [FR] », « FR - »,
    /// « VIP | UK | ») : (pays, reste). Sans séparateur on ne touche à rien : « France 2 » reste « France 2 ».
    public static (string? Country, string Remainder) StripPrefix(string text)
    {
        var rest = text.Trim();
        string? found = null;
        char[] separators = ['|', ':', ']', ')', '▎', '┃', '│', '»', '-', '–'];
        for (var n = 0; n < 3; n++)
        {
            rest = rest.TrimStart(' ', '|', '[', '(', '▎', '┃', '│', '«');
            // jusqu'au premier séparateur, s'il vient tôt ; un tiret ne sépare que s'il est précédé d'une espace
            // (« FR - TF1 », pas « Canal+ Sport-Live » ni « 24/7-AR| »)
            var limit = Math.Min(16, rest.Length);
            var idx = -1;
            for (var j = 0; j < limit; j++)
            {
                var c = rest[j];
                if (!separators.Contains(c)) continue;
                if (c is '-' or '–') { if (j > 0 && rest[j - 1] == ' ') { idx = j; break; } continue; }
                idx = j; break;
            }
            if (idx < 0) break;
            var token = rest[..idx].Trim();
            var t = FoldUp(token);
            if (Code(token, true) is { } cc) found ??= cc;
            else if (!Noise.Contains(t)) break;
            rest = rest[(idx + 1)..];
        }
        var outp = rest.TrimStart(' ', '|', ']', ')', ':', '-', '–', '▎', '┃', '│', '»');
        return (found, outp.Length == 0 ? text : outp);
    }

    /// Nom de groupe sans le pays (« FR | Cinéma », « FRANCE Cinéma », « |FR| Cinéma » → « Cinéma ») : le pays est
    /// déjà dans la barre des pays.
    public static string GroupTitle(string group)
    {
        var (_, rest) = StripPrefix(group);
        var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // « France 2 Régions » : un nombre juste après, c'est le nom d'une chaîne, pas un pays
        if (words.Length > 1 && !char.IsDigit(words[1][0]) && (Code(words[0], false) != null || Noise.Contains(FoldUp(words[0]))))
        {
            rest = string.Join(' ', words.Skip(1));
            (_, rest) = StripPrefix(rest);
        }
        return rest.Length == 0 ? group : rest;
    }

    public static string? Detect(string? tvgCountry, string group, string name, string? tvgId = null)
    {
        if (tvgCountry?.Split([',', ';', '|', ' '], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is { } tc && Code(tc, true) is { } c0)
            return c0;
        // le préfixe du nom (« FR| CANAL+ », « AF| TF1 ») prime : les groupes mêlent parfois plusieurs pays
        if (StripPrefix(name).Country is { } c1) return c1;
        if ((FromText(group) ?? FromText(name)) is { } c2) return c2;
        if (tvgId != null && tvgId.LastIndexOf('.') is var dot and >= 0)
        {
            var suffix = FoldUp(tvgId[(dot + 1)..]);
            if (suffix.Length == 2 && Iso.Contains(suffix) && !NotCountries.Contains(suffix)) return suffix == "UK" ? "GB" : suffix;
            if (suffix == "UK") return "GB";
        }
        return null;
    }

    public static string Label(string code) =>
        Regions.TryGetValue(code, out var r) ? r.Label : CountryNames.All.TryGetValue(code, out var n) ? n.Fr : code;

    public static string Flag(string code)
    {
        if (Regions.TryGetValue(code, out var r)) return r.Flag;
        if (code.Length != 2) return "🏳️";
        var sb = new StringBuilder();
        foreach (var c in code.ToUpperInvariant()) sb.Append(char.ConvertFromUtf32(0x1F1E6 + c - 'A'));
        return sb.ToString();
    }
}
