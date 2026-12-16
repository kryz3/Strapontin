using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

namespace Strapontin.Core;

/// Définition d'un site au format Cardigann, celui des définitions de Prowlarr et Jackett (YAML) : où chercher,
/// comment lire le tableau de résultats, où trouver le lien de téléchargement. On en gère le sous-ensemble utile aux
/// sites publics : recherche en GET, lignes et champs par sélecteurs CSS, filtres de texte, page de détail pour le
/// magnet. Aucun site n'est décrit dans le code : la définition vient des réglages. Même moteur que sur Mac.
public sealed class SiteDefinition
{
    public sealed record Filter(string Name, List<string> Args);

    public sealed record Field(string Name, string? Selector, string? Attribute, string? Remove, string? Text,
                               List<Filter> Filters, bool Optional, string? Default, List<(string Key, string Value)> Cases);

    public sealed record Selector(string Css, string? Attribute, List<Filter> Filters);

    public string Id { get; }
    public string Name { get; }
    public List<string> Links { get; } = [];
    public bool RequiresLogin { get; }
    /// Réglages déclarés et leur valeur par défaut (cases à cocher : « true » / « false »).
    public Dictionary<string, string> Settings { get; } = [];
    /// Identifiant de catégorie du site → catégorie Newznab.
    public Dictionary<string, int> CategoryMap { get; } = [];
    public string SearchPath { get; }
    /// Toutes les pages de recherche (pages 2, 3… ou une page par catégorie selon les sites).
    public List<string> SearchPaths { get; } = [];
    /// Pause demandée entre deux requêtes, en secondes.
    public double RequestDelay { get; }
    public string SearchMethod { get; }
    public List<(string Key, string Value)> SearchInputs { get; } = [];
    public List<Filter> KeywordsFilters { get; }
    public string RowsSelector { get; }
    /// Réponse en JSON (API) plutôt qu'en page HTML ; lignes alors désignées par un chemin (« data.movies »).
    public bool ResponseJson { get; }
    /// JSON : chaque ligne se déplie en ses éléments de ce champ (« torrents » d'un film), le parent restant lisible par « ..x ».
    public string? RowsAttribute { get; }
    public bool RowsMultiple { get; }
    public List<Field> Fields { get; } = [];
    public List<Selector> DownloadSelectors { get; } = [];

    public sealed class ParseException(string message) : Exception(message)
    {
        public static ParseException NotYaml() => new("Ce n'est pas une définition de site (YAML au format Prowlarr / Jackett).");
        public static ParseException Missing(string k) => new($"Définition incomplète : « {k} » manque.");
    }

    static string? Str(object? v) => v switch
    {
        null => null,
        string s => s,
        bool b => b ? "true" : "false",
        IConvertible c => Convert.ToString(c, CultureInfo.InvariantCulture),
        _ => null,
    };

    static Dictionary<string, object?>? Map(object? v) =>
        v is Dictionary<object, object?> d ? d.ToDictionary(kv => Str(kv.Key) ?? "", kv => kv.Value) : null;

    static List<object?> List(object? v) => v as List<object?> ?? [];

    static List<Filter> Filters(object? v) => [.. List(v).Select(Map).OfType<Dictionary<string, object?>>().Select(f =>
    {
        var name = Str(f.GetValueOrDefault("name"));
        if (name == null) return null;
        var a = f.GetValueOrDefault("args");
        List<string> args = a is List<object?> l ? [.. l.Select(Str).OfType<string>()] : Str(a) is { } one ? [one] : [];
        return new Filter(name, args);
    }).OfType<Filter>()];

    public SiteDefinition(string yaml)
    {
        Dictionary<string, object?>? root;
        try { root = Map(new DeserializerBuilder().Build().Deserialize<object>(yaml)); } catch (Exception) { root = null; }
        if (root == null) throw ParseException.NotYaml();
        Id = Str(root.GetValueOrDefault("id")) ?? throw ParseException.Missing("id");
        Name = Str(root.GetValueOrDefault("name")) ?? Id;
        Links.AddRange(List(root.GetValueOrDefault("links")).Select(Str).OfType<string>());
        RequiresLogin = root.ContainsKey("login");
        foreach (var s in List(root.GetValueOrDefault("settings")).Select(Map).OfType<Dictionary<string, object?>>())
            if (Str(s.GetValueOrDefault("name")) is { } n) Settings[n] = Str(s.GetValueOrDefault("default")) ?? "";
        var caps = Map(root.GetValueOrDefault("caps"));
        foreach (var m in List(caps?.GetValueOrDefault("categorymappings")).Select(Map).OfType<Dictionary<string, object?>>())
            if (Str(m.GetValueOrDefault("id")) is { } k && Str(m.GetValueOrDefault("cat")) is { } c && Newznab.Category(c) is { } n) CategoryMap[k] = n;
        foreach (var (k, v) in Map(caps?.GetValueOrDefault("categories")) ?? [])
            if (Str(v) is { } c && Newznab.Category(c) is { } n) CategoryMap[k] = n;
        var search = Map(root.GetValueOrDefault("search")) ?? throw ParseException.Missing("search");
        var paths = List(search.GetValueOrDefault("paths")).Select(Map).OfType<Dictionary<string, object?>>().ToList();
        SearchPath = (paths.Count > 0 ? Str(paths[0].GetValueOrDefault("path")) : Str(search.GetValueOrDefault("path")))
            ?? throw ParseException.Missing("search.paths");
        SearchPaths.AddRange(paths.Select(x => Str(x.GetValueOrDefault("path"))).OfType<string>());
        if (SearchPaths.Count == 0) SearchPaths.Add(SearchPath);
        RequestDelay = double.TryParse(Str(root.GetValueOrDefault("requestDelay")), NumberStyles.Float, CultureInfo.InvariantCulture, out var delay) ? delay : 0;
        // peut être un modèle (« {{ if .Keywords }}post{{ else }}get{{ end }} ») : rendu au moment de chercher
        SearchMethod = (paths.Count > 0 ? Str(paths[0].GetValueOrDefault("method")) : null) ?? Str(search.GetValueOrDefault("method")) ?? "get";
        var inputs = (paths.Count > 0 ? Map(paths[0].GetValueOrDefault("inputs")) : null) ?? Map(search.GetValueOrDefault("inputs")) ?? [];
        SearchInputs.AddRange(inputs.Select(kv => (kv.Key, Str(kv.Value))).Where(kv => kv.Item2 != null)
            .Select(kv => (kv.Key, kv.Item2!)).OrderBy(kv => kv.Key, StringComparer.Ordinal));
        KeywordsFilters = Filters(search.GetValueOrDefault("keywordsfilters"));
        var rows = Map(search.GetValueOrDefault("rows"));
        RowsSelector = Str(rows?.GetValueOrDefault("selector")) ?? throw ParseException.Missing("search.rows");
        var response = (paths.Count > 0 ? Map(paths[0].GetValueOrDefault("response")) : null) ?? Map(search.GetValueOrDefault("response"));
        ResponseJson = Str(response?.GetValueOrDefault("type"))?.ToLowerInvariant() == "json";
        RowsAttribute = Str(rows?.GetValueOrDefault("attribute"));
        RowsMultiple = Str(rows?.GetValueOrDefault("multiple")) == "true";
        // l'ordre compte : un champ « text » peut reprendre un champ lu avant lui (ordre du fichier, gardé par le dictionnaire)
        foreach (var (name, raw) in Map(search.GetValueOrDefault("fields")) ?? [])
        {
            if (Map(raw) is not { } f) continue;
            var cases = new List<(string, string)>();
            foreach (var (k, v) in Map(f.GetValueOrDefault("case")) ?? []) if (Str(v) is { } val) cases.Add((k, val));
            Fields.Add(new Field(name, Str(f.GetValueOrDefault("selector")), Str(f.GetValueOrDefault("attribute")),
                Str(f.GetValueOrDefault("remove")), Str(f.GetValueOrDefault("text")), Filters(f.GetValueOrDefault("filters")),
                Str(f.GetValueOrDefault("optional")) == "true", Str(f.GetValueOrDefault("default")), cases));
        }
        if (!Fields.Any(f => f.Name == "title")) throw ParseException.Missing("search.fields.title");
        var dl = Map(root.GetValueOrDefault("download"));
        foreach (var s in List(dl?.GetValueOrDefault("selectors")).Select(Map).OfType<Dictionary<string, object?>>())
            if (Str(s.GetValueOrDefault("selector")) is { } css)
                DownloadSelectors.Add(new Selector(css, Str(s.GetValueOrDefault("attribute")), Filters(s.GetValueOrDefault("filters"))));
    }

    /// Les définitions publiques de Prowlarr, par nom (« mon-site » → …/v11/mon-site.yml), ou l'adresse d'un fichier.
    public static List<Uri> SourceUrls(string idOrUrl)
    {
        var t = idOrUrl.Trim();
        if (t.Contains("://")) return Uri.TryCreate(t, UriKind.Absolute, out var u) ? [u] : [];
        var id = t.ToLowerInvariant().Replace(".yml", "");
        if (id.Length == 0 || !id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')) return [];
        return [.. new[] { 11, 10, 9 }.Select(v => new Uri($"https://raw.githubusercontent.com/Prowlarr/Indexers/master/definitions/v{v}/{id}.yml"))];
    }

    /// Télécharge une définition et vérifie qu'elle se lit. Renvoie le texte YAML (gardé dans les réglages).
    public static async Task<(string Yaml, SiteDefinition Definition)> Fetch(string idOrUrl, HttpMessageHandler? handler = null)
    {
        var urls = SourceUrls(idOrUrl);
        if (urls.Count == 0) throw ParseException.Missing("nom de la définition");
        using var http = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: handler == null) { Timeout = TimeSpan.FromSeconds(20) };
        Exception last = new DefinitionNotFound(idOrUrl);
        foreach (var url in urls)
        {
            HttpResponseMessage resp;
            try { resp = await http.GetAsync(url); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                throw new DefinitionUnavailable(NetworkReason.Describe(e));
            }
            string yaml;
            using (resp)
            {
                var code = (int)resp.StatusCode;
                if (code >= 400)
                {
                    last = code == 404 ? new DefinitionNotFound(idOrUrl)
                        : new DefinitionUnavailable($"le serveur des définitions répond {code} ({NetworkReason.Http(code)})");
                    continue;
                }
                yaml = await resp.Content.ReadAsStringAsync();
            }
            try { return (yaml, new SiteDefinition(yaml)); }
            catch (ParseException e) { throw new DefinitionUnreadable(idOrUrl, e.Message); }
        }
        throw last;
    }

    /// Pourquoi le moteur ne pourra pas lire ce site, s'il y a une raison connue d'avance.
    public string? UnsupportedReason
    {
        get
        {
            if (RequiresLogin) return "demande un compte";
            var m = SiteTemplate.Render(SearchMethod, new Dictionary<string, string> { ["Keywords"] = "x", ["Query.Keywords"] = "x" }).Trim().ToLowerInvariant();
            if (!(m.Length == 0 || m == "get" || m == "post")) return $"recherche par « {m.ToUpperInvariant()} », non gérée";
            return null;
        }
    }

    public sealed class DefinitionNotFound(string name)
        : Exception($"Définition « {name} » introuvable chez Prowlarr : vérifie son nom (en minuscules, avec des tirets).");

    /// La définition n'a pas pu être téléchargée (réseau).
    public sealed class DefinitionUnavailable(string reason)
        : Exception($"Impossible de télécharger la définition chez Prowlarr : {reason}.");

    /// Téléchargée, mais pas lisible par Strapontin.
    public sealed class DefinitionUnreadable(string name, string reason)
        : Exception($"La définition « {name} » est téléchargée mais Strapontin ne sait pas la lire : {reason}");
}

/// Catégories Newznab standard, par nom (« Movies », « TV/Anime »…).
public static class Newznab
{
    static readonly Dictionary<string, int> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["console"] = 1000, ["console/xbox 360"] = 1050, ["console/ps3"] = 1080, ["console/other"] = 1090, ["console/ps4"] = 1180,
        ["console/nds"] = 1010, ["console/psp"] = 1020, ["console/wii"] = 1030, ["console/xbox"] = 1040, ["console/xbox one"] = 1140,
        ["movies"] = 2000, ["movies/foreign"] = 2010, ["movies/other"] = 2020, ["movies/sd"] = 2030, ["movies/hd"] = 2040,
        ["movies/uhd"] = 2045, ["movies/bluray"] = 2050, ["movies/3d"] = 2060, ["movies/dvd"] = 2070, ["movies/web-dl"] = 2080,
        ["audio"] = 3000, ["audio/mp3"] = 3010, ["audio/video"] = 3020, ["audio/audiobook"] = 3030, ["audio/lossless"] = 3040,
        ["audio/other"] = 3050, ["pc"] = 4000, ["pc/0day"] = 4010, ["pc/iso"] = 4020, ["pc/mac"] = 4030, ["pc/mobile-other"] = 4040,
        ["pc/games"] = 4050, ["pc/mobile-ios"] = 4060, ["pc/mobile-android"] = 4070,
        ["tv"] = 5000, ["tv/web-dl"] = 5010, ["tv/foreign"] = 5020, ["tv/sd"] = 5030, ["tv/hd"] = 5040, ["tv/uhd"] = 5045,
        ["tv/other"] = 5050, ["tv/sport"] = 5060, ["tv/anime"] = 5070, ["tv/documentary"] = 5080,
        ["xxx"] = 6000, ["books"] = 7000, ["books/ebook"] = 7020, ["books/comics"] = 7030, ["books/mags"] = 7010,
        ["books/technical"] = 7040, ["books/other"] = 7050, ["books/foreign"] = 7060, ["other"] = 8000, ["other/misc"] = 8010,
    };

    public static int? Category(string n)
    {
        if (int.TryParse(n, out var i)) return i;
        if (Names.TryGetValue(n, out var c)) return c;
        return Names.TryGetValue(n.Split('/')[0], out var top) ? top : null;
    }
}

/// Modèles « {{ … }} » : sous-ensemble des templates Go utilisés par les définitions.
public static class SiteTemplate
{
    /// Valeurs disponibles : « Keywords », « Query.Keywords », « Config.x », « Result.x »…
    public static string Render(string template, IReadOnlyDictionary<string, string> values)
    {
        if (!template.Contains("{{")) return template;
        var tokens = new List<(bool IsTag, string Text)>();
        var rest = template;
        while (true)
        {
            var open = rest.IndexOf("{{", StringComparison.Ordinal);
            if (open < 0) break;
            var close = rest.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0) break;
            if (open > 0) tokens.Add((false, rest[..open]));
            var inner = rest[(open + 2)..close];
            if (inner.StartsWith('-')) inner = inner[1..];
            if (inner.EndsWith('-')) inner = inner[..^1];
            tokens.Add((true, inner.Trim()));
            rest = rest[(close + 2)..];
        }
        if (rest.Length > 0) tokens.Add((false, rest));
        var i = 0;
        return Block(tokens, ref i, values).Text;
    }

    /// Vrai au sens des modèles : ni vide, ni « false », ni « 0 » (les cases à cocher valent « true » / « false »).
    internal static bool Truthy(string v) => v.Length > 0 && v != "false" && v != "0";

    /// Évalue une expression : « .Config.x », « "texte" », « (eq .A .B) », « and .A (not .B) », « or .A .B »…
    public static string Eval(string expr, IReadOnlyDictionary<string, string> values)
    {
        var atoms = Split(expr);
        if (atoms.Count == 0) return "";
        var head = atoms[0];
        var args = atoms.Skip(1).Select(a => Atom(a, values)).ToList();
        switch (head)
        {
            case "and": return args.FirstOrDefault(a => !Truthy(a)) ?? args.LastOrDefault() ?? "";
            case "or": return args.FirstOrDefault(Truthy) ?? args.LastOrDefault() ?? "";
            case "not": return Truthy(args.FirstOrDefault() ?? "") ? "false" : "true";
            case "eq": return args.Count >= 2 && args.Skip(1).Contains(args[0]) ? "true" : "false";
            case "ne": return args.Count >= 2 && args[0] != args[1] ? "true" : "false";
            case "re_replace": return args.Count == 3 ? SiteFilters.ReReplace(args[0], args[1], args[2]) : "";
            case "join": return args.FirstOrDefault() ?? "";   // listes (catégories) : pas gérées, valeur vide
            case "print": return string.Concat(args);
            default: return atoms.Count == 1 ? Atom(head, values) : "";
        }
    }

    static string Atom(string a, IReadOnlyDictionary<string, string> v)
    {
        if (a.Length >= 2 && a.StartsWith('(') && a.EndsWith(')')) return Eval(a[1..^1], v);
        if (a.Length >= 2 && a.StartsWith('"') && a.EndsWith('"')) return a[1..^1];
        if (!a.StartsWith('.')) return a;
        var key = a[1..];
        return key switch
        {
            "True" => "true",
            "False" => "false",
            "Keywords" => v.GetValueOrDefault("Keywords") ?? v.GetValueOrDefault("Query.Keywords") ?? "",
            _ => v.GetValueOrDefault(key) ?? "",
        };
    }

    /// Découpe en mots, en gardant ensemble « "…" » et « (…) ».
    static List<string> Split(string s)
    {
        var output = new List<string>();
        var cur = new StringBuilder();
        int depth = 0;
        var quoted = false;
        foreach (var c in s)
        {
            if (c == '"') quoted = !quoted;
            if (!quoted && c == '(') depth++;
            if (!quoted && c == ')') depth--;
            if (c == ' ' && !quoted && depth == 0) { if (cur.Length > 0) output.Add(cur.ToString()); cur.Clear(); continue; }
            cur.Append(c);
        }
        if (cur.Length > 0) output.Add(cur.ToString());
        return output;
    }

    /// Lit jusqu'à « else » / « end » ; renvoie le texte et le mot qui a arrêté la lecture.
    static (string Text, string? Stop) Block(List<(bool IsTag, string Text)> t, ref int i, IReadOnlyDictionary<string, string> v)
    {
        var sb = new StringBuilder();
        while (i < t.Count)
        {
            var tok = t[i++];
            if (!tok.IsTag) { sb.Append(tok.Text); continue; }
            var tag = tok.Text;
            if (tag == "end" || tag == "else" || tag.StartsWith("else if ")) return (sb.ToString(), tag);
            if (tag.StartsWith("if "))
            {
                var taken = Truthy(Eval(tag[3..], v));
                var (body, stop) = Block(t, ref i, v);
                var result = taken ? body : "";
                while (stop is { } s && s != "end")
                {
                    if (s.StartsWith("else if "))
                    {
                        var c = !taken && Truthy(Eval(s[8..], v));
                        (body, stop) = Block(t, ref i, v);
                        if (c) { result = body; taken = true; }
                    }
                    else
                    {
                        (body, stop) = Block(t, ref i, v);
                        if (!taken) { result = body; taken = true; }
                    }
                }
                sb.Append(result);
            }
            else if (tag.StartsWith("range ") || tag.StartsWith("with ")) Block(t, ref i, v);   // listes (catégories…) : pas gérées
            else sb.Append(Eval(tag, v));
        }
        return (sb.ToString(), null);
    }
}

public static class SiteFilters
{
    public static string Apply(IEnumerable<SiteDefinition.Filter> filters, string value, IReadOnlyDictionary<string, string>? values = null)
    {
        var v = value;
        var vals = values ?? new Dictionary<string, string>();
        foreach (var f in filters)
        {
            var a = f.Args.Select(x => SiteTemplate.Render(x, vals)).ToList();
            switch (f.Name)
            {
                case "replace" when a.Count == 2: v = a[0].Length > 0 ? v.Replace(a[0], a[1]) : v; break;
                case "re_replace" when a.Count == 2: v = ReReplace(v, a[0], a[1]); break;
                case "regexp" when a.Count > 0: v = FirstGroup(v, a[0]) ?? ""; break;
                case "append" when a.Count > 0: v += a[0]; break;
                case "prepend" when a.Count > 0: v = a[0] + v; break;
                case "trim": v = a.Count == 0 ? v.Trim() : v.Trim(a[0].ToCharArray()); break;
                case "tolower": v = v.ToLowerInvariant(); break;
                case "toupper": v = v.ToUpperInvariant(); break;
                case "urldecode": v = Uri.UnescapeDataString(v); break;
                case "urlencode": v = Uri.EscapeDataString(v); break;
                case "diacritics": v = RemoveDiacritics(v); break;
                case "split" when a.Count == 2:
                    var parts = v.Split(a[0]);
                    if (int.TryParse(a[1], out var n)) { var i = n < 0 ? parts.Length + n : n; v = i >= 0 && i < parts.Length ? parts[i] : ""; }
                    break;
                case "querystring" when a.Count > 0:
                    v = Uri.TryCreate(v, UriKind.Absolute, out var u)
                        ? System.Web.HttpUtility.ParseQueryString(u.Query)[a[0]] ?? "" : "";
                    break;
                default: break;   // timeago, dateparse… : les dates sont lues plus tard, le reste est ignoré
            }
        }
        return v;
    }

    static string RemoveDiacritics(string s) =>
        new([.. s.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)]);

    /// Regex à la Go (« $1 », « (?i) »).
    public static string ReReplace(string s, string pattern, string replacement)
    {
        try { return Regex.Replace(s, pattern, replacement); } catch (ArgumentException) { return s; }
    }

    internal static string? FirstGroup(string s, string pattern)
    {
        try
        {
            var m = Regex.Match(s, pattern);
            if (!m.Success) return null;
            return m.Groups.Count > 1 ? m.Groups[1].Value : m.Value;
        }
        catch (ArgumentException) { return null; }
    }

    /// « 1.4 GB », « 700 Mo », « 1,2 To » → octets.
    public static long Size(string s)
    {
        var t = s.Replace(',', '.').Replace(' ', ' ');
        if (FirstGroup(t, @"([0-9]+(?:\.[0-9]+)?)") is not { } num || !double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return 0;
        var u = t.ToLowerInvariant();
        double mult = u.Contains("tib") || u.Contains("tb") || u.Contains("to") ? 1_099_511_627_776
            : u.Contains("gib") || u.Contains("gb") || u.Contains("go") ? 1_073_741_824
            : u.Contains("mib") || u.Contains("mb") || u.Contains("mo") ? 1_048_576
            : u.Contains("kib") || u.Contains("kb") || u.Contains("ko") ? 1024 : 1;
        return (long)(n * mult);
    }

    /// Premier nombre entier (« 1 234 » → 1234).
    public static int? Int(string s) => int.TryParse(new string([.. s.Where(char.IsDigit)]), out var n) ? n : null;

    /// « 3 days ago », « il y a 2 heures », « 2 semaines » → date ; sinon formats courants.
    public static DateTimeOffset? Date(string s, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.Now;
        var t = s.ToLowerInvariant();
        (string, double)[] units = [("minute", 60), ("min", 60), ("hour", 3600), ("heure", 3600), ("day", 86400), ("jour", 86400),
            ("week", 604_800), ("semaine", 604_800), ("month", 2_592_000), ("mois", 2_592_000), ("year", 31_536_000), ("an", 31_536_000)];
        if (FirstGroup(t, @"(\d+)") is { } num && double.TryParse(num, out var n) && units.FirstOrDefault(x => t.Contains(x.Item1)) is { Item1: not null } u)
            return at.AddSeconds(-n * u.Item2);
        // horodatage Unix (API JSON)
        var digits = s.Trim();
        if (digits.Length >= 9 && digits.All(char.IsAsciiDigit) && long.TryParse(digits, out var unix)) return DateTimeOffset.FromUnixTimeSeconds(unix);
        if (t.Contains("today") || t.Contains("aujourd")) return at;
        if (t.Contains("yesterday") || t.Contains("hier")) return at.AddDays(-1);
        string[] formats = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd", "dd/MM/yyyy", "dd-MM-yyyy", "dd.MM.yyyy"];
        return DateTimeOffset.TryParseExact(s.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d) ? d : null;
    }
}
