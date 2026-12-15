import Foundation
import Yams

/// Définition d'un site au format Cardigann, celui des définitions de Prowlarr et Jackett (YAML) : où chercher,
/// comment lire le tableau de résultats, où trouver le lien de téléchargement. On en gère le sous-ensemble utile aux
/// sites publics : recherche en GET, lignes et champs par sélecteurs CSS, filtres de texte, page de détail pour le
/// magnet. Aucun site n'est décrit dans le code : la définition vient des réglages.
public struct SiteDefinition: Sendable, Equatable {
    public struct Filter: Sendable, Equatable {
        public var name: String
        public var args: [String]
    }

    public struct Field: Sendable, Equatable {
        public var name: String
        public var selector: String?
        public var attribute: String?
        public var remove: String?
        public var text: String?
        public var filters: [Filter]
        public var optional: Bool
        public var defaultValue: String?
        /// « case » : premier sélecteur présent dans la ligne → valeur.
        public var cases: [(String, String)]

        public static func == (a: Field, b: Field) -> Bool {
            a.name == b.name && a.selector == b.selector && a.attribute == b.attribute && a.remove == b.remove
                && a.text == b.text && a.filters == b.filters && a.optional == b.optional && a.defaultValue == b.defaultValue
                && a.cases.map(\.0) == b.cases.map(\.0) && a.cases.map(\.1) == b.cases.map(\.1)
        }
    }

    public struct Selector: Sendable, Equatable {
        public var selector: String
        public var attribute: String?
        public var filters: [Filter]
    }

    public var id: String
    public var name: String
    public var links: [String]
    public var requiresLogin: Bool
    /// Réglages déclarés et leur valeur par défaut (cases à cocher : « true » / « false »).
    public var settings: [String: String]
    /// Identifiant de catégorie du site → catégorie Newznab.
    public var categoryMap: [String: Int]
    public var searchPath: String
    /// Toutes les pages de recherche (pages 2, 3… ou une page par catégorie selon les sites).
    public var searchPaths: [String]
    /// Pause demandée entre deux requêtes, en secondes.
    public var requestDelay: Double
    public var searchMethod: String
    public var searchInputs: [(String, String)]
    public var keywordsFilters: [Filter]
    public var rowsSelector: String
    /// Réponse en JSON (API) plutôt qu'en page HTML ; lignes alors désignées par un chemin (« data.movies »).
    public var responseJSON: Bool
    /// JSON : chaque ligne se déplie en ses éléments de ce champ (« torrents » d'un film), le parent restant lisible par « ..x ».
    public var rowsAttribute: String?
    public var rowsMultiple: Bool
    public var fields: [Field]
    public var downloadSelectors: [Selector]

    public static func == (a: SiteDefinition, b: SiteDefinition) -> Bool {
        a.id == b.id && a.links == b.links && a.searchPath == b.searchPath && a.rowsSelector == b.rowsSelector
            && a.fields == b.fields && a.downloadSelectors == b.downloadSelectors && a.categoryMap == b.categoryMap
            && a.searchInputs.map(\.0) == b.searchInputs.map(\.0) && a.searchInputs.map(\.1) == b.searchInputs.map(\.1)
    }

    public enum ParseError: LocalizedError {
        case notYAML, missing(String)
        public var errorDescription: String? {
            switch self {
            case .notYAML: return "Ce n'est pas une définition de site (YAML au format Prowlarr / Jackett)."
            case .missing(let k): return "Définition incomplète : « \(k) » manque."
            }
        }
    }

    public init(yaml: String) throws {
        guard let root = (try? Yams.load(yaml: yaml)) as? [String: Any] else { throw ParseError.notYAML }
        func str(_ v: Any?) -> String? {
            switch v {
            case let s as String: return s
            case let i as Int: return String(i)
            case let d as Double: return String(d)
            case let b as Bool: return b ? "true" : "false"
            default: return nil
            }
        }
        func filters(_ v: Any?) -> [Filter] {
            (v as? [[String: Any]] ?? []).compactMap { f in
                guard let n = str(f["name"]) else { return nil }
                let args: [String]
                if let a = f["args"] as? [Any] { args = a.compactMap(str) } else if let a = str(f["args"]) { args = [a] } else { args = [] }
                return Filter(name: n, args: args)
            }
        }
        guard let id = str(root["id"]) else { throw ParseError.missing("id") }
        self.id = id
        name = str(root["name"]) ?? id
        links = (root["links"] as? [Any] ?? []).compactMap(str)
        requiresLogin = root["login"] != nil
        var settings: [String: String] = [:]
        for s in root["settings"] as? [[String: Any]] ?? [] {
            if let n = str(s["name"]) { settings[n] = str(s["default"]) ?? "" }
        }
        self.settings = settings
        var map: [String: Int] = [:]
        let caps = root["caps"] as? [String: Any]
        for m in caps?["categorymappings"] as? [[String: Any]] ?? [] {
            if let k = str(m["id"]), let c = str(m["cat"]), let n = Newznab.category(named: c) { map[k] = n }
        }
        for (k, v) in caps?["categories"] as? [String: Any] ?? [:] {
            if let c = str(v), let n = Newznab.category(named: c) { map[k] = n }
        }
        categoryMap = map
        guard let search = root["search"] as? [String: Any] else { throw ParseError.missing("search") }
        let paths = search["paths"] as? [[String: Any]]
        guard let p = paths?.first.flatMap({ str($0["path"]) }) ?? str(search["path"]) else { throw ParseError.missing("search.paths") }
        searchPath = p
        searchPaths = paths?.compactMap { str($0["path"]) } ?? [p]
        if searchPaths.isEmpty { searchPaths = [p] }
        requestDelay = str(root["requestDelay"]).flatMap(Double.init) ?? 0
        // peut être un modèle (« {{ if .Keywords }}post{{ else }}get{{ end }} ») : rendu au moment de chercher
        searchMethod = paths?.first.flatMap { str($0["method"]) } ?? str(search["method"]) ?? "get"
        let inputs = (paths?.first?["inputs"] as? [String: Any]) ?? (search["inputs"] as? [String: Any]) ?? [:]
        searchInputs = inputs.compactMap { k, v in str(v).map { (k, $0) } }.sorted { $0.0 < $1.0 }
        keywordsFilters = filters(search["keywordsfilters"])
        guard let rows = search["rows"] as? [String: Any], let rs = str(rows["selector"]) else { throw ParseError.missing("search.rows") }
        rowsSelector = rs
        let response = paths?.first?["response"] as? [String: Any] ?? search["response"] as? [String: Any]
        responseJSON = str(response?["type"])?.lowercased() == "json"
        rowsAttribute = str(rows["attribute"])
        rowsMultiple = str(rows["multiple"]) == "true"
        // l'ordre compte : un champ « text » peut reprendre un champ lu avant lui. Yams garde l'ordre du fichier
        // seulement avec un nœud : on relit donc les clés de « fields » dans l'ordre du texte.
        let fieldsNode = (try? Yams.compose(yaml: yaml))?["search"]?["fields"]
        let order = fieldsNode?.mapping?.keys.compactMap(\.string) ?? []
        let raw = search["fields"] as? [String: Any] ?? [:]
        fields = (order.isEmpty ? raw.keys.sorted() : order).compactMap { name in
            guard let f = raw[name] as? [String: Any] else { return nil }
            var cases: [(String, String)] = []
            if let node = fieldsNode?[Node(name)]?["case"]?.mapping {
                for (k, v) in node { if let k = k.string, let v = v.string { cases.append((k, v)) } }
            }
            return Field(name: name, selector: str(f["selector"]), attribute: str(f["attribute"]), remove: str(f["remove"]),
                         text: str(f["text"]), filters: filters(f["filters"]), optional: (f["optional"] as? Bool) ?? false,
                         defaultValue: str(f["default"]), cases: cases)
        }
        guard fields.contains(where: { $0.name == "title" }) else { throw ParseError.missing("search.fields.title") }
        let dl = (root["download"] as? [String: Any])?["selectors"] as? [[String: Any]] ?? []
        downloadSelectors = dl.compactMap { s in
            str(s["selector"]).map { Selector(selector: $0, attribute: str(s["attribute"]), filters: filters(s["filters"])) }
        }
    }
}

extension SiteDefinition {
    /// Les définitions publiques de Prowlarr, par nom (« mon-site » → …/v11/mon-site.yml), ou l'adresse d'un fichier.
    public static func sourceURLs(for idOrURL: String) -> [URL] {
        let t = idOrURL.trimmingCharacters(in: .whitespacesAndNewlines)
        if t.contains("://") { return URL(string: t).map { [$0] } ?? [] }
        let id = t.lowercased().replacingOccurrences(of: ".yml", with: "")
        guard !id.isEmpty, id.allSatisfy({ $0.isLetter || $0.isNumber || $0 == "-" || $0 == "_" || $0 == "." }) else { return [] }
        return [11, 10, 9].compactMap {
            URL(string: "https://raw.githubusercontent.com/Prowlarr/Indexers/master/definitions/v\($0)/\(id).yml")
        }
    }

    /// Télécharge une définition et vérifie qu'elle se lit. Renvoie le texte YAML (gardé dans les réglages).
    public static func fetch(_ idOrURL: String, session: URLSession = .shared) async throws -> (yaml: String, definition: SiteDefinition) {
        let urls = sourceURLs(for: idOrURL)
        guard !urls.isEmpty else { throw ParseError.missing("nom de la définition") }
        var lastError: Error = ParseError.notYAML
        for url in urls {
            let data: Data, resp: URLResponse
            do { (data, resp) = try await session.data(from: url) } catch {
                throw DefinitionUnavailable(reason: NetworkReason.describe(error))
            }
            let code = (resp as? HTTPURLResponse)?.statusCode ?? 200
            guard code < 400 else {
                lastError = code == 404 ? DefinitionNotFound(name: idOrURL) as Error
                    : DefinitionUnavailable(reason: "le serveur des définitions répond \(code) (\(NetworkReason.http(code)))")
                continue
            }
            let yaml = String(decoding: data, as: UTF8.self)
            do { return (yaml, try SiteDefinition(yaml: yaml)) } catch {
                throw DefinitionUnreadable(name: idOrURL, reason: error.localizedDescription)
            }
        }
        throw lastError
    }

    /// Pourquoi le moteur ne pourra pas lire ce site, s'il y a une raison connue d'avance.
    public var unsupportedReason: String? {
        if requiresLogin { return "demande un compte" }
        let m = SiteTemplate.render(searchMethod, ["Keywords": "x", "Query.Keywords": "x"]).trimmingCharacters(in: .whitespaces).lowercased()
        if !(m.isEmpty || m == "get" || m == "post") { return "recherche par « \(m.uppercased()) », non gérée" }
        return nil
    }

    /// La définition n'a pas pu être téléchargée (réseau).
    public struct DefinitionUnavailable: LocalizedError {
        public var reason: String
        public var errorDescription: String? { "Impossible de télécharger la définition chez Prowlarr : \(reason)." }
    }

    /// Téléchargée, mais pas lisible par Strapontin.
    public struct DefinitionUnreadable: LocalizedError {
        public var name: String
        public var reason: String
        public var errorDescription: String? { "La définition « \(name) » est téléchargée mais Strapontin ne sait pas la lire : \(reason)" }
    }

    public struct DefinitionNotFound: LocalizedError {
        public var name: String
        public var errorDescription: String? { "Définition « \(name) » introuvable chez Prowlarr : vérifie son nom (en minuscules, avec des tirets)." }
    }
}

/// Catégories Newznab standard, par nom (« Movies », « TV/Anime »…).
public enum Newznab {
    static let names: [String: Int] = [
        "console": 1000, "console/xbox 360": 1050, "console/ps3": 1080, "console/other": 1090, "console/ps4": 1180,
        "console/nds": 1010, "console/psp": 1020, "console/wii": 1030, "console/xbox": 1040, "console/xbox one": 1140,
        "movies": 2000, "movies/foreign": 2010, "movies/other": 2020, "movies/sd": 2030, "movies/hd": 2040,
        "movies/uhd": 2045, "movies/bluray": 2050, "movies/3d": 2060, "movies/dvd": 2070, "movies/web-dl": 2080,
        "audio": 3000, "audio/mp3": 3010, "audio/video": 3020, "audio/audiobook": 3030, "audio/lossless": 3040,
        "audio/other": 3050, "pc": 4000, "pc/0day": 4010, "pc/iso": 4020, "pc/mac": 4030, "pc/mobile-other": 4040,
        "pc/games": 4050, "pc/mobile-ios": 4060, "pc/mobile-android": 4070,
        "tv": 5000, "tv/web-dl": 5010, "tv/foreign": 5020, "tv/sd": 5030, "tv/hd": 5040, "tv/uhd": 5045,
        "tv/other": 5050, "tv/sport": 5060, "tv/anime": 5070, "tv/documentary": 5080,
        "xxx": 6000, "books": 7000, "books/ebook": 7020, "books/comics": 7030, "books/mags": 7010,
        "books/technical": 7040, "books/other": 7050, "books/foreign": 7060, "other": 8000, "other/misc": 8010,
    ]

    public static func category(named n: String) -> Int? {
        if let i = Int(n) { return i }
        return names[n.lowercased()] ?? names[String(n.lowercased().split(separator: "/").first ?? "")]
    }
}

// MARK: - modèles « {{ … }} » (sous-ensemble des templates Go utilisés par les définitions)

public enum SiteTemplate {
    /// Valeurs disponibles : « Keywords », « Query.Keywords », « Config.x », « Result.x »…
    public static func render(_ template: String, _ values: [String: String]) -> String {
        guard template.contains("{{") else { return template }
        var tokens: [(isTag: Bool, text: String)] = []
        var rest = Substring(template)
        while let open = rest.range(of: "{{") {
            if open.lowerBound > rest.startIndex { tokens.append((false, String(rest[..<open.lowerBound]))) }
            guard let close = rest.range(of: "}}", range: open.upperBound..<rest.endIndex) else { break }
            var inner = String(rest[open.upperBound..<close.lowerBound])
            if inner.hasPrefix("-") { inner.removeFirst() }
            if inner.hasSuffix("-") { inner.removeLast() }
            tokens.append((true, inner.trimmingCharacters(in: .whitespaces)))
            rest = rest[close.upperBound...]
        }
        if !rest.isEmpty { tokens.append((false, String(rest))) }
        var i = 0
        return block(tokens, &i, values).text
    }

    /// Vrai au sens des modèles : ni vide, ni « false », ni « 0 » (les cases à cocher valent « true » / « false »).
    static func truthy(_ v: String) -> Bool { !v.isEmpty && v != "false" && v != "0" }

    /// Évalue une expression : « .Config.x », « "texte" », « (eq .A .B) », « and .A (not .B) », « or .A .B »…
    public static func eval(_ expr: String, _ values: [String: String]) -> String {
        let atoms = split(expr)
        guard let head = atoms.first else { return "" }
        let args = atoms.dropFirst().map { atom($0, values) }
        switch head {
        case "and": return args.first(where: { !truthy($0) }) ?? args.last ?? ""
        case "or": return args.first(where: truthy) ?? args.last ?? ""
        case "not": return truthy(args.first ?? "") ? "false" : "true"
        case "eq": return args.count >= 2 && args.dropFirst().contains(args[0]) ? "true" : "false"
        case "ne": return args.count >= 2 && args[0] != args[1] ? "true" : "false"
        case "re_replace": return args.count == 3 ? SiteFilters.reReplace(args[0], args[1], args[2]) : ""
        case "join": return args.first ?? ""   // listes (catégories) : pas gérées, valeur vide
        case "print": return args.joined()
        default: return atoms.count == 1 ? atom(head, values) : ""
        }
    }

    private static func atom(_ a: String, _ v: [String: String]) -> String {
        if a.hasPrefix("("), a.hasSuffix(")") { return eval(String(a.dropFirst().dropLast()), v) }
        if a.hasPrefix("\""), a.hasSuffix("\""), a.count >= 2 { return String(a.dropFirst().dropLast()) }
        guard a.hasPrefix(".") else { return a }
        let key = String(a.dropFirst())
        switch key {
        case "True": return "true"
        case "False": return "false"
        case "Keywords": return v["Keywords"] ?? v["Query.Keywords"] ?? ""
        default: return v[key] ?? ""
        }
    }

    /// Découpe en mots, en gardant ensemble « "…" » et « (…) ».
    private static func split(_ s: String) -> [String] {
        var out: [String] = [], cur = "", depth = 0, quoted = false
        for c in s {
            if c == "\"" { quoted.toggle() }
            if !quoted, c == "(" { depth += 1 }
            if !quoted, c == ")" { depth -= 1 }
            if c == " ", !quoted, depth == 0 { if !cur.isEmpty { out.append(cur) }; cur = ""; continue }
            cur.append(c)
        }
        if !cur.isEmpty { out.append(cur) }
        return out
    }

    /// Lit jusqu'à « else » / « end » ; renvoie le texte et le mot qui a arrêté la lecture.
    private static func block(_ t: [(isTag: Bool, text: String)], _ i: inout Int, _ v: [String: String]) -> (text: String, stop: String?) {
        var out = ""
        while i < t.count {
            let tok = t[i]; i += 1
            guard tok.isTag else { out += tok.text; continue }
            let tag = tok.text
            if tag == "end" || tag == "else" || tag.hasPrefix("else if ") { return (out, tag) }
            if tag.hasPrefix("if ") {
                var taken = truthy(eval(String(tag.dropFirst(3)), v))
                var (body, stop) = block(t, &i, v)
                var result = taken ? body : ""
                while let s = stop, s != "end" {
                    if s.hasPrefix("else if ") {
                        let c = !taken && truthy(eval(String(s.dropFirst(8)), v))
                        (body, stop) = block(t, &i, v)
                        if c { result = body; taken = true }
                    } else {
                        (body, stop) = block(t, &i, v)
                        if !taken { result = body; taken = true }
                    }
                }
                out += result
            } else if tag.hasPrefix("range ") || tag.hasPrefix("with ") {
                _ = block(t, &i, v)   // listes (catégories…) : pas gérées, la recherche se fait sans
            } else {
                out += eval(tag, v)
            }
        }
        return (out, nil)
    }
}

// MARK: - filtres

public enum SiteFilters {
    public static func apply(_ filters: [SiteDefinition.Filter], to value: String, _ values: [String: String] = [:]) -> String {
        var v = value
        for f in filters {
            let a = f.args.map { SiteTemplate.render($0, values) }
            switch f.name {
            case "replace" where a.count == 2: v = v.replacingOccurrences(of: a[0], with: a[1])
            case "re_replace" where a.count == 2: v = reReplace(v, a[0], a[1])
            case "regexp" where !a.isEmpty: v = firstGroup(v, a[0]) ?? ""
            case "append" where !a.isEmpty: v += a[0]
            case "prepend" where !a.isEmpty: v = a[0] + v
            case "trim": v = a.isEmpty ? v.trimmingCharacters(in: .whitespacesAndNewlines) : v.trimmingCharacters(in: CharacterSet(charactersIn: a[0]))
            case "tolower": v = v.lowercased()
            case "toupper": v = v.uppercased()
            case "urldecode": v = v.removingPercentEncoding ?? v
            case "urlencode": v = v.addingPercentEncoding(withAllowedCharacters: .alphanumerics) ?? v
            case "diacritics": v = v.folding(options: .diacriticInsensitive, locale: nil)
            case "split" where a.count == 2:
                let parts = v.components(separatedBy: a[0])
                if let n = Int(a[1]) { let i = n < 0 ? parts.count + n : n; v = parts.indices.contains(i) ? parts[i] : "" }
            case "querystring" where !a.isEmpty:
                v = URLComponents(string: v)?.queryItems?.first { $0.name == a[0] }?.value ?? ""
            default: break   // timeago, dateparse… : les dates sont lues plus tard, le reste est ignoré
            }
        }
        return v
    }

    /// Regex à la Go (« $1 », « (?i) ») avec NSRegularExpression.
    public static func reReplace(_ s: String, _ pattern: String, _ template: String) -> String {
        guard let re = try? NSRegularExpression(pattern: pattern) else { return s }
        let t = template.replacingOccurrences(of: #"\$\{(\d+)\}"#, with: "\\$$1", options: .regularExpression)
        return re.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: t)
    }

    static func firstGroup(_ s: String, _ pattern: String) -> String? {
        guard let re = try? NSRegularExpression(pattern: pattern),
              let m = re.firstMatch(in: s, range: NSRange(s.startIndex..., in: s)) else { return nil }
        let r = m.numberOfRanges > 1 ? m.range(at: 1) : m.range
        return Range(r, in: s).map { String(s[$0]) }
    }

    /// « 1.4 GB », « 700 Mo », « 1,2 To » → octets.
    public static func size(_ s: String) -> Int64 {
        let t = s.replacingOccurrences(of: ",", with: ".").replacingOccurrences(of: "\u{00A0}", with: " ")
        guard let num = firstGroup(t, #"([0-9]+(?:\.[0-9]+)?)"#), let n = Double(num) else { return 0 }
        let u = t.lowercased()
        let mult: Double
        if u.contains("tib") || u.contains("tb") || u.contains("to") { mult = 1_099_511_627_776 }
        else if u.contains("gib") || u.contains("gb") || u.contains("go") { mult = 1_073_741_824 }
        else if u.contains("mib") || u.contains("mb") || u.contains("mo") { mult = 1_048_576 }
        else if u.contains("kib") || u.contains("kb") || u.contains("ko") { mult = 1024 }
        else { mult = 1 }
        return Int64(n * mult)
    }

    /// Premier nombre entier (« 1 234 » → 1234).
    public static func int(_ s: String) -> Int? {
        Int(s.filter(\.isNumber))
    }

    /// « 3 days ago », « il y a 2 heures », « 2 semaines » → date ; sinon formats courants.
    public static func date(_ s: String, now: Date = Date()) -> Date? {
        let t = s.lowercased()
        let units: [(String, Double)] = [("minute", 60), ("min", 60), ("hour", 3600), ("heure", 3600), ("day", 86400),
                                         ("jour", 86400), ("week", 604_800), ("semaine", 604_800), ("month", 2_592_000),
                                         ("mois", 2_592_000), ("year", 31_536_000), ("an", 31_536_000)]
        if let n = firstGroup(t, #"(\d+)"#).flatMap(Double.init), let u = units.first(where: { t.contains($0.0) }) {
            return now.addingTimeInterval(-n * u.1)
        }
        // horodatage Unix (API JSON)
        let digits = s.trimmingCharacters(in: .whitespaces)
        if digits.count >= 9, digits.allSatisfy(\.isNumber), let n = Double(digits) { return Date(timeIntervalSince1970: n) }
        if t.contains("today") || t.contains("aujourd") { return now }
        if t.contains("yesterday") || t.contains("hier") { return now.addingTimeInterval(-86400) }
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        for p in ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd", "dd/MM/yyyy", "dd-MM-yyyy", "dd.MM.yyyy"] {
            f.dateFormat = p
            if let d = f.date(from: s.trimmingCharacters(in: .whitespaces)) { return d }
        }
        return nil
    }
}
