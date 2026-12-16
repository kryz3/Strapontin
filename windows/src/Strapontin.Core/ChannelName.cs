using System.Globalization;
using System.Text;

namespace Strapontin.Core;

public enum ChannelQuality { Sd = 1, Unknown = 2, Hd = 3, Fhd = 4, Uhd = 5 }

public static class ChannelQualityExt
{
    public static string Label(this ChannelQuality q) => q switch
    {
        ChannelQuality.Uhd => "4K", ChannelQuality.Fhd => "Full HD", ChannelQuality.Hd => "HD", ChannelQuality.Sd => "SD", _ => "Standard",
    };
}

/// Aides Unicode communes (équivalents de CharacterSet.alphanumerics, de l'emoji, du pliage d'accents).
internal static class Uni
{
    public static bool IsAlnum(Rune r)
    {
        var c = Rune.GetUnicodeCategory(r);
        return Rune.IsLetterOrDigit(r) || c is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;
    }

    public static bool IsEmojiLike(Rune r)
    {
        var v = r.Value;
        return v is >= 0x1F000 and <= 0x1FAFF or >= 0x2600 and <= 0x27BF or >= 0x2B00 and <= 0x2BFF or 0x231A or 0x231B
            or >= 0x23E9 and <= 0x23F3 or >= 0x25AA and <= 0x25FE;
    }

    /// Sans accents, minuscules, formes de compatibilité ramenées au texte simple (« ｆｕｌｌ » → « full »).
    public static string Fold(string s)
    {
        var d = s.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }
}

/// Noms de chaînes IPTV : les fournisseurs écrivent la même chaîne de dix façons (« FR| CANAL+ SPORT ᴴᴰ »,
/// « Canal Plus Sport FHD », « FR: C+ Sport (backup) »). On en tire :
/// - un nom propre à afficher (« Canal+ Sport ») ;
/// - une clé de comparaison (« canal plus sport ») qui sert à la recherche et à regrouper les variantes ;
/// - la qualité annoncée (4K, FHD, HD, SD) et si c'est une source de secours.
public static class ChannelName
{
    public sealed record Parsed(string Display, string Key, ChannelQuality Quality, bool Backup, string? Country);

    // mots techniques

    static readonly Dictionary<string, ChannelQuality> QualityWords = new()
    {
        ["UHD"] = ChannelQuality.Uhd, ["4K"] = ChannelQuality.Uhd, ["2160P"] = ChannelQuality.Uhd, ["8K"] = ChannelQuality.Uhd,
        ["FHD"] = ChannelQuality.Fhd, ["1080P"] = ChannelQuality.Fhd, ["1080I"] = ChannelQuality.Fhd, ["FULLHD"] = ChannelQuality.Fhd,
        ["HD"] = ChannelQuality.Hd, ["720P"] = ChannelQuality.Hd, ["HQ"] = ChannelQuality.Hd,
        ["SD"] = ChannelQuality.Sd, ["LQ"] = ChannelQuality.Sd, ["480P"] = ChannelQuality.Sd, ["576P"] = ChannelQuality.Sd,
    };
    static readonly HashSet<string> BackupWords = ["BACKUP", "BKP", "SECOURS", "BACK UP", "ALT", "BK"];
    static readonly HashSet<string> TechnicalWords =
    [
        "HEVC", "H265", "H.265", "H264", "H.264", "X265", "X264", "50FPS", "60FPS", "25FPS", "30FPS", "FPS", "RAW",
        "VIP", "MULTI", "MULTIAUDIO", "PPV", "★", "VO", "VF", "VOSTFR",
        "HDR", "SDR", "DOLBY", "ATMOS", "AAC", "AC3", "MUX", "EVENT", "ONLY", "BK", "LQ",
    ];

    // alias des grandes chaînes (clé → nom affiché)

    /// Clés reconnues → nom propre. Les clés sont déjà normalisées (voir `Key`).
    static readonly Dictionary<string, string> Canonical = new()
    {
        ["canal plus"] = "Canal+", ["canal plus sport"] = "Canal+ Sport", ["canal plus sport 360"] = "Canal+ Sport 360",
        ["canal plus foot"] = "Canal+ Foot", ["canal plus cinema"] = "Canal+ Cinéma", ["canal plus series"] = "Canal+ Séries",
        ["canal plus premier league"] = "Canal+ Premier League", ["canal plus docs"] = "Canal+ Docs",
        ["canal plus kids"] = "Canal+ Kids", ["canal plus grand ecran"] = "Canal+ Grand Écran", ["canal plus decale"] = "Canal+ Décalé",
        ["canal plus box office"] = "Canal+ Box Office", ["canal plus live 1"] = "Canal+ Live 1",
        ["bein sports"] = "beIN Sports", ["bein sports 1"] = "beIN Sports 1", ["bein sports 2"] = "beIN Sports 2",
        ["bein sports 3"] = "beIN Sports 3", ["bein sports max 4"] = "beIN Sports Max 4", ["bein sports max 5"] = "beIN Sports Max 5",
        ["rmc sport"] = "RMC Sport", ["rmc sport 1"] = "RMC Sport 1", ["rmc sport 2"] = "RMC Sport 2", ["rmc story"] = "RMC Story",
        ["rmc decouverte"] = "RMC Découverte", ["rmc life"] = "RMC Life",
        ["eurosport"] = "Eurosport", ["eurosport 1"] = "Eurosport 1", ["eurosport 2"] = "Eurosport 2",
        ["tf1"] = "TF1", ["tf1 series films"] = "TF1 Séries Films", ["tmc"] = "TMC", ["tfx"] = "TFX", ["lci"] = "LCI",
        ["france 2"] = "France 2", ["france 3"] = "France 3", ["france 4"] = "France 4", ["france 5"] = "France 5", ["france o"] = "France Ô",
        ["franceinfo"] = "franceinfo", ["m6"] = "M6", ["w9"] = "W9", ["6ter"] = "6ter", ["gulli"] = "Gulli", ["paris premiere"] = "Paris Première",
        ["bfm tv"] = "BFM TV", ["bfm business"] = "BFM Business", ["bfm paris"] = "BFM Paris", ["cnews"] = "CNews", ["c8"] = "C8",
        ["cstar"] = "CStar", ["nrj 12"] = "NRJ 12", ["cherie 25"] = "Chérie 25", ["l equipe"] = "L'Équipe", ["arte"] = "Arte",
        ["france 24"] = "France 24", ["tv5 monde"] = "TV5Monde", ["public senat"] = "Public Sénat", ["lcp"] = "LCP",
        ["ocs max"] = "OCS Max", ["ocs city"] = "OCS City", ["ocs choc"] = "OCS Choc", ["ocs geants"] = "OCS Géants",
        ["cine plus premier"] = "Ciné+ Premier", ["cine plus frisson"] = "Ciné+ Frisson", ["cine plus emotion"] = "Ciné+ Émotion",
        ["cine plus famiz"] = "Ciné+ Famiz", ["cine plus club"] = "Ciné+ Club", ["cine plus classic"] = "Ciné+ Classic",
        ["dazn 1"] = "DAZN 1", ["dazn 2"] = "DAZN 2", ["infosport plus"] = "Infosport+", ["golf plus"] = "Golf+",
        ["sky sports main event"] = "Sky Sports Main Event", ["sky sports premier league"] = "Sky Sports Premier League",
        ["sky sports f1"] = "Sky Sports F1", ["sky sports football"] = "Sky Sports Football", ["sky sports news"] = "Sky Sports News",
        ["bbc one"] = "BBC One", ["bbc two"] = "BBC Two", ["itv 1"] = "ITV1", ["channel 4"] = "Channel 4", ["channel 5"] = "Channel 5",
        ["cnn"] = "CNN", ["bbc news"] = "BBC News", ["euronews"] = "Euronews", ["national geographic"] = "National Geographic",
        ["discovery channel"] = "Discovery Channel", ["disney channel"] = "Disney Channel", ["cartoon network"] = "Cartoon Network",
        ["mtv"] = "MTV",
    };

    /// Écritures différentes d'un même nom, ramenées à une seule (sur la clé, mot à mot au début).
    static readonly (string From, string To)[] KeyAliases =
    [
        ("c plus", "canal plus"), ("canalplus", "canal plus"), ("canal sport", "canal plus sport"),
        ("canal plus sports", "canal plus sport"),
        ("beinsports", "bein sports"), ("beinsport", "bein sports"), ("bein sport", "bein sports"), ("bein", "bein sports"),
        ("rmc sports", "rmc sport"), ("rmcsport", "rmc sport"),
        ("euro sport", "eurosport"), ("france info", "franceinfo"), ("bfmtv", "bfm tv"), ("bfm", "bfm tv"),
        ("tv5monde", "tv5 monde"), ("tv 5 monde", "tv5 monde"), ("tv5", "tv5 monde"), ("lequipe", "l equipe"),
        ("l equipe 21", "l equipe"), ("lequipe21", "l equipe"), ("c news", "cnews"), ("c star", "cstar"),
        ("nrj12", "nrj 12"), ("cherie25", "cherie 25"), ("6 ter", "6ter"), ("tf1 series et films", "tf1 series films"),
        ("cineplus", "cine plus"), ("cine plus premiere", "cine plus premier"), ("ocsmax", "ocs max"),
        ("natgeo", "national geographic"), ("nat geo", "national geographic"),
        ("bbc 1", "bbc one"), ("bbc 2", "bbc two"), ("itv", "itv 1"), ("itv1", "itv 1"), ("e4", "e4"),
        ("france2", "france 2"), ("france3", "france 3"), ("france4", "france 4"), ("france5", "france 5"),
        ("canal plus sport360", "canal plus sport 360"), ("arte fr", "arte"),
    ];

    static readonly Dictionary<string, string> NumberWords = new()
    {
        ["one"] = "1", ["two"] = "2", ["three"] = "3", ["four"] = "4", ["five"] = "5", ["six"] = "6", ["seven"] = "7", ["eight"] = "8",
        ["nine"] = "9", ["ten"] = "10", ["un"] = "1", ["deux"] = "2", ["trois"] = "3", ["quatre"] = "4", ["cinq"] = "5", ["sept"] = "7",
        ["huit"] = "8", ["neuf"] = "9", ["dix"] = "10",
        ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9",
    };

    // lignes de séparation

    static bool Decoration(Rune sc)
    {
        var cat = Rune.GetUnicodeCategory(sc);
        return (sc.Value > 0x7F && cat is UnicodeCategory.OtherSymbol or UnicodeCategory.MathSymbol or UnicodeCategory.OtherPunctuation
                    or UnicodeCategory.DashPunctuation)
               || "#=*~_".Contains((char)Math.Min(sc.Value, 0xFFFF));
    }

    /// Les fournisseurs glissent des intertitres dans la liste des chaînes (« ✦●✦| CANAL+ FRANCE |✦●✦ »,
    /// « ##### SPORT ##### ») : ce ne sont pas des chaînes.
    public static bool IsDecorative(string raw)
    {
        var t = raw.Trim();
        var runes = t.EnumerateRunes().ToList();
        if (runes.Count == 0) return true;
        var first = runes[0];
        if (Decoration(first) && first.Value > 0x7F) return true;
        // trois signes ASCII répétés en tête et en queue : « ##### SPORT ##### », « ===== CINÉMA ===== »
        var lead = runes.TakeWhile(Decoration).Count();
        var trail = Enumerable.Reverse(runes).TakeWhile(Decoration).Count();
        return lead >= 3 && trail >= 3;
    }

    /// Groupe « Account Information » (date d'expiration…) : des lignes d'information, pas des chaînes.
    public static bool IsAccountInfo(string group)
    {
        var g = group.ToUpperInvariant();
        return (g.Contains("ACCOUNT") || g.Contains("ACCOUT")) && g.Contains("INFO");
    }

    // analyse

    public static Parsed Parse(string raw)
    {
        var text = Decorate(raw);
        // préfixe pays et séparateurs : « FR| », « |FR| », « FR: », « [FR] », « FR - »
        var (country, rest) = IPTVCountry.StripPrefix(text);
        text = rest;
        ChannelQuality? found = null;
        var backup = false;
        var kept = new List<string>();
        // crochets et parenthèses : ôtés s'ils ne contiennent que des mentions techniques (« (backup) », « [HD] »),
        // gardés sinon (« Chaîne de test (secours) »)
        var cleaned = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if ("([{".Contains(ch))
            {
                var close = text.IndexOfAny([')', ']', '}'], i);
                if (close >= 0)
                {
                    var inner = text[(i + 1)..close];
                    var words = inner.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries).Select(w => w.ToUpperInvariant()).ToList();
                    if (words.Count > 0 && words.All(w => QualityWords.ContainsKey(w) || BackupWords.Contains(w) || TechnicalWords.Contains(w)))
                        cleaned.Append(' ').Append(inner).Append(' ');   // les mots passent par le tri ci-dessous (qualité, secours)
                    else
                        cleaned.Append(text, i, close - i + 1);
                    i = close + 1;
                    continue;
                }
            }
            cleaned.Append(ch == '|' ? ' ' : ch);
            i++;
        }
        foreach (var w0 in cleaned.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var w = w0.Trim('-', '_', '.', ':', ',', ';');
            if (w.Length == 0) continue;
            var u = w.ToUpperInvariant();
            if (QualityWords.TryGetValue(u, out var q)) { found = found is { } f && f > q ? f : q; continue; }
            if (BackupWords.Contains(u)) { backup = true; continue; }
            if (TechnicalWords.Contains(u) || u.All(c => !char.IsLetterOrDigit(c) && c != '+' && c != '&')) continue;
            // qualité collée : « TF1HD », « M6FHD »
            if (GluedQuality(w) is { } g) { found = found is { } f2 && f2 > g.Q ? f2 : g.Q; kept.Add(g.Base); continue; }
            kept.Add(w);
        }
        // un nom fait seulement de mots techniques : on garde le brut
        if (kept.Count == 0) kept = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var k = Key(string.Join(' ', kept));
        var display = Canonical.GetValueOrDefault(k) ?? PrettyCase(string.Join(' ', kept));
        return new Parsed(display, k, found ?? ChannelQuality.Unknown, backup, country);
    }

    /// Clé de comparaison d'un nom (ou d'une recherche) : minuscules, sans accents, « + » = « plus », « & » = « et »,
    /// tirets et points en espaces, nombres écrits en chiffres, écritures connues ramenées à une seule.
    public static string Key(string s)
    {
        var t = Uni.Fold(Decorate(s));
        t = t.Replace("+", " plus ").Replace("&", " et ");
        var sb = new StringBuilder(t.Length);
        foreach (var r in t.EnumerateRunes())
        {
            if (Uni.IsAlnum(r)) sb.Append(r.ToString()); else sb.Append(' ');
        }
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // chiffres et nombres écrits : « bein sports one » = « bein sports 1 » (pas en premier mot : « un »…)
        for (var i = 1; i < words.Length; i++) if (NumberWords.TryGetValue(words[i], out var n)) words[i] = n;
        // « tf 1 », « m 6 » → « tf1 », « m6 » (un ou deux lettres suivies d'un nombre)
        var joined = new List<string>();
        foreach (var w in words)
        {
            if (joined.Count > 0 && joined[^1].Length <= 2 && joined[^1].All(char.IsLetter) && w.All(char.IsDigit))
                joined[^1] += w;
            else joined.Add(w);
        }
        var k = string.Join(' ', joined);
        foreach (var (from, to) in KeyAliases)
        {
            if ((k == from || k.StartsWith(from + " ")) && k != to && !k.StartsWith(to + " "))
            {
                k = to + k[from.Length..];
                break;
            }
        }
        return k;
    }

    /// Nom à chercher : la même clé, pour que « canal + sport » trouve « CANAL+SPORT ».
    public static string SearchKey(string query) => Key(query);

    // détails

    /// Formes de compatibilité (exposants, petites capitales, pleine chasse) ramenées au texte simple, séparées du mot
    /// d'avant (« TF1ᴴᴰ » → « TF1 HD ») ; émojis et symboles décoratifs retirés.
    public static string Decorate(string s)
    {
        var o = new StringBuilder(s.Length + 8);
        var inSpecial = false;
        foreach (var sc in s.EnumerateRunes())
        {
            var str = sc.ToString();
            var mapped = str.Normalize(NormalizationForm.FormKC);
            var cat = Rune.GetUnicodeCategory(sc);
            var special = (mapped != str && !Rune.IsLetter(sc)) || cat == UnicodeCategory.ModifierLetter;
            if (Uni.IsEmojiLike(sc) && !special) { o.Append(' '); inSpecial = false; continue; }
            if (sc.Value > 0x7F && cat is UnicodeCategory.OtherSymbol or UnicodeCategory.MathSymbol) { o.Append(' '); inSpecial = false; continue; }
            if (special)
            {
                if (!inSpecial) o.Append(mapped == "+" ? "" : " ");
                o.Append(mapped);
                inSpecial = true;
            }
            else
            {
                if (inSpecial && Uni.IsAlnum(sc)) o.Append(' ');
                inSpecial = false;
                o.Append(str);
            }
        }
        return o.ToString().Replace("️", "");
    }

    static (string Base, ChannelQuality Q)? GluedQuality(string w)
    {
        var u = w.ToUpperInvariant();
        foreach (var (suffix, q) in new[] { ("UHD", ChannelQuality.Uhd), ("FHD", ChannelQuality.Fhd), ("4K", ChannelQuality.Uhd), ("HD", ChannelQuality.Hd) })
        {
            if (!u.EndsWith(suffix)) continue;
            var b = w[..^suffix.Length];
            // seulement après un chiffre ou un + (« TF1HD », « CANAL+HD ») : « BBCHD » serait ambigu, « RHD » aussi
            if (b.Length > 0 && (char.IsDigit(b[^1]) || b[^1] == '+')) return (b, q);
        }
        return null;
    }

    static readonly HashSet<string> Acronyms =
    [
        "LCI", "LCP", "RAI", "ABC", "AMC", "ORF", "SRF", "RTE", "TVE", "TVI", "SIC", "RTP", "EWTN", "OCS", "AB1", "RTBF", "RTL", "RTS",
        "TV", "USA", "UK", "BBC", "ITV", "CNN", "HBO", "ESPN", "NBA", "NFL", "NHL", "UFC", "WWE", "DAZN", "AXN", "TNT", "TCM", "MCM",
    ];

    /// « CANAL+ SPORT » → « Canal+ Sport » ; les sigles courts restent en capitales (TF1, BFM, M6).
    internal static string PrettyCase(string s)
    {
        if (s.Any(char.IsLower)) return s;
        return string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w =>
        {
            var letters = w.Where(char.IsLetter).ToList();
            var vowels = letters.Count(c => "AEIOUY".Contains(c));
            if (w.Any(char.IsDigit) || Acronyms.Contains(w) || (letters.Count <= 4 && vowels == 0)) return w;
            return w[..1].ToUpperInvariant() + w[1..].ToLowerInvariant();
        }));
    }
}

/// Une adresse d'une chaîne : sa qualité annoncée, et si c'est un secours.
public sealed record ChannelVariant(string Id, string Url, string RawName, ChannelQuality Quality, bool Backup)
{
    public string Label => Backup ? (Quality == ChannelQuality.Unknown ? "Secours" : Quality.Label() + " · secours") : Quality.Label();
}

/// Regroupe les entrées d'une playlist en chaînes : une chaîne = toutes ses variantes (4K, FHD, HD, SD, secours),
/// la meilleure d'abord. Le nom affiché est le nom propre ; l'identifiant (« ch:pays|clé ») ne dépend pas de la playlist.
public static class ChannelGrouping
{
    public sealed record Result(List<IPTVEntry> Channels, Dictionary<string, List<ChannelVariant>> Variants, Dictionary<string, string> GroupOf);

    public static Result Group(IReadOnlyList<IPTVEntry> entries)
    {
        var order = new List<string>();
        var members = new Dictionary<string, List<(IPTVEntry E, ChannelName.Parsed P, int I)>>();
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (ChannelName.IsDecorative(e.Name) || ChannelName.IsAccountInfo(e.Group)) continue;
            var p = ChannelName.Parse(e.Name);
            var country = e.Country ?? p.Country ?? "";
            var gid = $"ch:{country}|{(p.Key.Length == 0 ? e.Id : p.Key)}";
            if (!members.TryGetValue(gid, out var l)) { order.Add(gid); members[gid] = l = []; }
            l.Add((e, p, i));
        }
        var channels = new List<IPTVEntry>(order.Count);
        var variants = new Dictionary<string, List<ChannelVariant>>();
        var groupOf = new Dictionary<string, string>();
        foreach (var gid in order)
        {
            var m = members[gid].OrderBy(x => x.P.Backup ? 1 : 0).ThenByDescending(x => x.P.Quality).ThenBy(x => x.I).ToList();
            var best = m[0];
            var rep = best.E with
            {
                Id = gid,
                Name = best.P.Display,
                Logo = m.Select(x => x.E.Logo).FirstOrDefault(x => x != null),
                Number = m.Select(x => x.E.Number).OfType<int>().Select(x => (int?)x).Min(),
                TvgId = m.Select(x => x.E.TvgId).FirstOrDefault(x => x != null),
            };
            if (rep.Country == null && m.Select(x => x.E.Country ?? x.P.Country).FirstOrDefault(x => x != null) is { } c) rep = rep with { Country = c };
            channels.Add(rep);
            variants[gid] = m.Select(x => new ChannelVariant(x.E.Id, x.E.Url, x.E.Name, x.P.Quality, x.P.Backup)).ToList();
            foreach (var x in m) groupOf[x.E.Id] = gid;
        }
        return new Result(channels, variants, groupOf);
    }
}
