import Foundation
import SwiftSoup

public indirect enum SiteIndexerError: LocalizedError, Equatable {
    case needsLogin
    /// Méthode de recherche que le moteur ne sait pas faire (ni GET ni POST).
    case unsupportedMethod(String)
    /// Hôte, et la vraie cause réseau (DNS, délai, TLS…).
    case unreachable(String, reason: String)
    case http(Int, host: String)
    case challenge(String)
    /// Le site demande de cocher « Je suis humain » : il faut ouvrir la vérification et cliquer une fois.
    case needsHuman(String)
    /// Le site répond, mais sa page ne correspond plus à la définition (aucune ligne de résultats reconnue).
    case layoutChanged(String)
    case noMagnet
    /// Toutes les adresses ont échoué : l'erreur de la première (celle des réglages si elle est forcée), et les autres.
    case allAddressesFailed(first: SiteIndexerError, forced: String?, others: [String])

    public var errorDescription: String? {
        switch self {
        case .needsLogin: return "Ce site demande un compte : seuls les sites publics sont gérés comme source « site »."
        case .unsupportedMethod(let m): return "Ce site cherche avec la méthode « \(m.uppercased()) », que Strapontin ne gère pas."
        case .unreachable(let h, let reason): return "\(h) ne répond pas : \(reason)."
        case .http(let c, let h): return "\(h) répond \(c) (\(NetworkReason.http(c)))."
        case .challenge(let h):
            if SiteAccess.solver != nil {
                return "\(h) est protégé par Cloudflare, et même le navigateur intégré n'a pas pu passer la vérification. Réessaie plus tard, ou choisis un autre site."
            }
            return "\(h) est protégé par Cloudflare (vérification anti-robot) : Strapontin ne peut pas le lire. Désactive cette source ou choisis un autre site."
        case .needsHuman(let h):
            return "\(h) demande de cocher « Je suis humain » : ouvre la vérification et coche la case, une fois suffit."
        case .layoutChanged(let h):
            return "\(h) répond, mais sa page ne correspond plus à la définition Prowlarr (aucun résultat reconnu). Mets la définition à jour dans les réglages, ou retire ce site."
        case .noMagnet: return "Lien de téléchargement introuvable sur la page du torrent."
        case .allAddressesFailed(let first, let forced, let others):
            var s = first.errorDescription ?? ""
            if let forced { s = "L'adresse mise dans les réglages (\(forced)) ne marche pas : " + s }
            if others.isEmpty {
                if forced != nil { s += " La définition ne propose pas d'autre adresse : vide le champ « Adresse du site » ou mets la nouvelle." }
            } else {
                s += " Autres adresses de la définition essayées, sans succès : " + others.joined(separator: " ; ") + "."
            }
            return s
        }
    }

    /// Échec qui ne passera pas en réessayant (le site est protégé, ou le moteur ne sait pas le lire).
    public var isPermanent: Bool {
        switch self {
        // « page non reconnue » n'en fait pas partie : elle peut venir d'un site momentanément vide
        case .needsLogin, .unsupportedMethod, .challenge: return true
        case .allAddressesFailed(let first, _, let others):
            // toutes les adresses derrière Cloudflare
            guard case .challenge = first else { return false }
            return others.allSatisfy { $0.contains("Cloudflare") }
        default: return false
        }
    }

    /// Court, pour la liste des adresses essayées.
    var short: String {
        switch self {
        case .unreachable(let h, let r): return "\(h) (\(r))"
        case .http(let c, let h): return "\(h) (\(c))"
        case .challenge(let h): return "\(h) (Cloudflare)"
        case .needsHuman(let h): return "\(h) (case « Je suis humain » à cocher)"
        case .layoutChanged(let h): return "\(h) (page non reconnue)"
        default: return errorDescription ?? ""
        }
    }
}

/// Source « site » : un site public lu d'après sa définition Cardigann (voir SiteDefinition).
public actor SiteIndexer: IndexerSource {
    public nonisolated let movieCategories: [Int]
    public nonisolated let tvCategories: [Int]
    let definition: SiteDefinition
    let base: URL
    let forced: Bool
    let session: URLSession
    /// Adresse de repli qui a marché (celle des réglages ne répondant plus) : essayée en premier ensuite.
    private var working: URL?
    /// Dernière vérification « la page des derniers ajouts se lit » : sert à distinguer « rien pour ce titre »
    /// de « la page ne correspond plus à la définition ».
    private var layoutCheck: (date: Date, readable: Bool)?

    /// L'adresse réellement utilisée (celle des réglages, ou une adresse de repli de la définition).
    public var activeAddress: String { (working ?? base).host ?? (working ?? base).absoluteString }

    static func normalize(_ s: String) -> URL? {
        var a = s.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !a.isEmpty else { return nil }
        if !a.contains("://") { a = "https://" + a }
        if !a.hasSuffix("/") { a += "/" }
        return URL(string: a)
    }

    /// Adresses à essayer, dans l'ordre : celle qui a marché, celle des réglages, puis celles de la définition.
    var candidates: [URL] {
        var out: [URL] = []
        for u in [working, base].compactMap({ $0 }) + definition.links.compactMap(Self.normalize) where !out.contains(u) {
            out.append(u)
        }
        return Array(out.prefix(4))
    }

    /// `address` : adresse du site (vide = la première de la définition ; les sites publics changent souvent de domaine).
    public init(definition: SiteDefinition, address: String, movieCategories: [Int] = [], tvCategories: [Int] = [],
                protocolClasses: [AnyClass]? = nil) {
        self.definition = definition
        let given = address.trimmingCharacters(in: .whitespacesAndNewlines)
        base = Self.normalize(given.isEmpty ? (definition.links.first ?? "") : given) ?? URL(string: "https://invalid.invalid/")!
        // adresse forcée dans les réglages, et différente de celle de la définition
        forced = !given.isEmpty && Self.normalize(given) != definition.links.first.flatMap(Self.normalize)
        self.movieCategories = movieCategories.isEmpty ? TorznabClient.defaultMovieCategories : movieCategories
        self.tvCategories = tvCategories.isEmpty ? TorznabClient.defaultTVCategories : tvCategories
        let cfg = URLSessionConfiguration.default
        cfg.timeoutIntervalForRequest = 20
        // une page web, lue comme le ferait un navigateur (comme Prowlarr / Jackett)
        cfg.httpAdditionalHeaders = [
            "User-Agent": "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_0) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Safari/605.1.15",
            "Accept": "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
            "Accept-Language": "fr-FR,fr;q=0.9,en;q=0.8",
        ]
        if let protocolClasses { cfg.protocolClasses = protocolClasses + (cfg.protocolClasses ?? []) }
        session = URLSession(configuration: cfg)
    }

    // MARK: recherche

    public func search(_ query: String, categories: [Int], limit: Int, offset: Int) async throws -> [TorznabItem] {
        guard offset == 0 else { return [] }   // une seule page de résultats
        let items = try await run(keywords: query)
        return Array(Self.filter(items, categories: categories).prefix(limit))
    }

    public func searchMovie(title: String, year: Int?, tmdbId: Int?, imdbId: String?) async throws -> [TorznabItem] {
        // les sites cherchent dans le nom : l'année aide, mais un nom sans année ne sortirait pas
        if let year {
            let withYear = Self.filter(try await run(keywords: "\(title) \(year)"), categories: movieCategories)
            if !withYear.isEmpty { return withYear }
        }
        return Self.filter(try await run(keywords: title), categories: movieCategories)
    }

    public func searchTV(title: String, otherTitles: [String], season: Int?, episode: Int?,
                         imdbId: String?, tvdbId: Int?) async throws -> [TorznabItem] {
        var tag = ""
        if let season { tag = String(format: " S%02d", season) + (episode.map { String(format: "E%02d", $0) } ?? "") }
        var all: [TorznabItem] = [], ids = Set<String>(), seen = Set<String>()
        for t in [title] + otherTitles where !t.isEmpty && seen.insert(t.lowercased()).inserted {
            var found = try await run(keywords: t + tag)
            if found.isEmpty, !tag.isEmpty { found = try await run(keywords: t) }
            for it in Self.filter(found, categories: tvCategories) where ids.insert(it.id).inserted { all.append(it) }
        }
        return all
    }

    /// Garde les résultats des catégories demandées (même famille : 5070 compte pour 5000) ; sans catégorie, on garde.
    static func filter(_ items: [TorznabItem], categories: [Int]) -> [TorznabItem] {
        guard !categories.isEmpty else { return items }
        let families = Set(categories.map { $0 / 1000 })
        return items.filter { $0.categories.isEmpty || $0.categories.contains { families.contains($0 / 1000) } }
    }

    func values(keywords: String, base: URL? = nil) -> [String: String] {
        var v: [String: String] = [:]
        for (k, d) in definition.settings { v["Config." + k] = d }
        let kw = SiteFilters.apply(definition.keywordsFilters, to: keywords.trimmingCharacters(in: .whitespaces))
        v["Keywords"] = kw
        v["Query.Keywords"] = kw
        v["Config.sitelink"] = (base ?? working ?? self.base).absoluteString
        return v
    }

    /// Une page de résultats lue : les résultats, et le nombre de lignes trouvées par le sélecteur de la définition.
    struct Page { var items: [TorznabItem]; var rows: Int }

    func run(keywords: String) async throws -> [TorznabItem] {
        guard !definition.requiresLogin else { throw SiteIndexerError.needsLogin }
        let started = Date()
        var failures: [(URL, SiteIndexerError)] = []
        for (n, site) in candidates.enumerated() {
            // les adresses de repli : seulement s'il reste du temps (la recherche entière a un délai)
            if n > 0, Date().timeIntervalSince(started) > 12 { break }
            do {
                let found = try await run(keywords: keywords, base: site)
                if site != base || working != nil { working = site == base ? nil : site }
                return found
            } catch let e as SiteIndexerError {
                switch e {
                case .unreachable, .http, .challenge: failures.append((site, e))
                case .needsHuman: throw e   // une case à cocher : la montrer plutôt que d'essayer ailleurs
                default: throw e   // la définition elle-même : une autre adresse n'y changera rien
                }
            }
        }
        guard let first = failures.first else { throw SiteIndexerError.unreachable(base.host ?? "", reason: "aucune adresse") }
        let primary = failures.first { $0.0 == base } ?? first
        let others = failures.filter { $0.0 != primary.0 }.map(\.1.short)
        if failures.count == 1, !forced { throw primary.1 }
        throw SiteIndexerError.allAddressesFailed(first: primary.1, forced: forced && primary.0 == base ? base.host : nil,
                                                  others: others)
    }

    func run(keywords: String, base site: URL) async throws -> [TorznabItem] {
        let v = values(keywords: keywords, base: site)
        let method = SiteTemplate.render(definition.searchMethod, v).trimmingCharacters(in: .whitespaces).lowercased()
        guard method == "get" || method == "post" || method.isEmpty else { throw SiteIndexerError.unsupportedMethod(method) }
        // plusieurs pages de recherche (page 2, ou une par catégorie) : les deux premières, sans doublon
        var urls: [URL] = []
        for p in definition.searchPaths {
            let u = searchURL(v, path: p, base: site, post: method == "post")
            if !urls.contains(u) { urls.append(u) }
            if urls.count == 2 { break }
        }
        var all: [TorznabItem] = [], ids = Set<String>()
        for (n, url) in urls.enumerated() {
            if n > 0, definition.requestDelay > 0 {
                try? await Task.sleep(nanoseconds: UInt64(min(definition.requestDelay, 3) * 1_000_000_000))
            }
            let page: Page
            do {
                let body = try await get(url, form: method == "post" ? formBody(v) : nil)
                page = try parsePage(body, values: v)
            } catch { if n == 0 { throw error } else { break } }
            // rien de lu : soit le site n'a rien pour ce titre, soit sa page ne colle plus à la définition.
            // La page des derniers ajouts tranche (elle a toujours des résultats).
            if n == 0, page.items.isEmpty {
                let latest = keywords.trimmingCharacters(in: .whitespaces).isEmpty
                    ? false : ((try? await latestReadable(site)) ?? true)
                if !latest { throw SiteIndexerError.layoutChanged(site.host ?? "") }
            }
            for it in page.items where ids.insert(it.id).inserted { all.append(it) }
            if page.items.isEmpty { break }
        }
        return all
    }

    /// Rien trouvé pour un titre : la page des derniers ajouts se lit-elle ? Si non, c'est la page qui a changé,
    /// pas le titre qui manque. Gardé une heure.
    func latestReadable(_ site: URL) async throws -> Bool {
        if let c = layoutCheck, Date().timeIntervalSince(c.date) < 3600 { return c.readable }
        let v = values(keywords: "", base: site)
        let method = SiteTemplate.render(definition.searchMethod, v).trimmingCharacters(in: .whitespaces).lowercased()
        let url = searchURL(v, path: definition.searchPath, base: site, post: method == "post")
        let page = try parsePage(try await get(url, form: method == "post" ? formBody(v) : nil), values: v)
        let readable = !page.items.isEmpty
        layoutCheck = (Date(), readable)
        return readable
    }

    func parsePage(_ body: String, values v: [String: String]) throws -> Page {
        var rows = 0
        let items = definition.responseJSON ? try parse(json: body, values: v, rows: &rows) : try parse(html: body, values: v, rows: &rows)
        return Page(items: items, rows: rows)
    }

    func formBody(_ v: [String: String]) -> Data {
        var c = URLComponents()
        c.queryItems = definition.searchInputs.filter { $0.0 != "$raw" }.map { URLQueryItem(name: $0.0, value: SiteTemplate.render($0.1, v)) }
        return Data((c.percentEncodedQuery ?? "").replacingOccurrences(of: "+", with: "%2B").utf8)
    }

    func searchURL(_ v: [String: String], path template: String? = nil, base site: URL? = nil, post: Bool = false) -> URL {
        let site = site ?? working ?? base
        // les mots-clés vont dans le chemin : on les encode avant de rendre le modèle
        var pathValues = v
        for k in ["Keywords", "Query.Keywords"] {
            pathValues[k] = v[k]?.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed.subtracting(CharacterSet(charactersIn: "/?#")))
        }
        var path = SiteTemplate.render(template ?? definition.searchPath, pathValues)
        if path.hasPrefix("/") { path.removeFirst() }
        var url = URL(string: path, relativeTo: site)?.absoluteURL ?? site
        // POST : les champs vont dans le corps de la requête, pas dans l'adresse
        let inputs = post ? [] : definition.searchInputs.map { URLQueryItem(name: $0.0, value: SiteTemplate.render($0.1, v)) }
            .filter { !($0.value ?? "").isEmpty || $0.name != "$raw" }
        if !inputs.isEmpty, var c = URLComponents(url: url, resolvingAgainstBaseURL: true) {
            c.queryItems = (c.queryItems ?? []) + inputs.filter { $0.name != "$raw" }
            url = c.url ?? url
        }
        return url
    }

    func get(_ url: URL, form: Data? = nil) async throws -> String {
        var req = URLRequest(url: url)
        if let form {
            req.httpMethod = "POST"
            req.httpBody = form
            req.setValue("application/x-www-form-urlencoded; charset=UTF-8", forHTTPHeaderField: "Content-Type")
        }
        let (data, code) = try await load(req)
        guard code < 400 else { throw SiteIndexerError.http(code, host: url.host ?? "Le site") }
        return String(decoding: data, as: UTF8.self)
    }

    /// Un ancien domaine renvoie souvent vers l'accueil du nouveau en perdant le chemin : la page reçue (les derniers
    /// ajouts) se lit très bien, mais n'a rien à voir avec la recherche. Dans ce cas, l'adresse est à considérer comme
    /// morte, pour passer à la suivante. La raison à dire, ou nil si la page reçue est bien celle demandée.
    static func redirectDroppedPath(asked: URL, landed: URL?) -> String? {
        guard let landed, landed != asked else { return nil }
        let askedPath = asked.path.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        let landedPath = landed.path.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        guard !askedPath.isEmpty, landedPath.isEmpty, (landed.query ?? "").isEmpty else { return nil }
        return "il renvoie vers l'accueil de \(landed.host ?? "un autre site"), sans la recherche (adresse périmée)"
    }

    /// Une requête, avec ce qu'il faut pour passer une vérification anti-robot :
    /// 1. telle quelle (identité de navigateur) ; 2. avec une identité neutre (bien des API bloquent un « faux Safari ») ;
    /// 3. par un vrai navigateur (FlareSolverr, puis celui de l'app). Ce qui a marché pour un hôte sert ensuite d'emblée.
    func load(_ req: URLRequest) async throws -> (Data, Int) {
        let url = req.url!
        let host = url.host ?? "Le site"
        if SiteAccess.usesBrowser(host), let solver = SiteAccess.solver { return try await solve(req, with: solver) }
        var req = req
        if SiteAccess.usesPlain(host) { req.setValue(SiteAccess.plainAgent, forHTTPHeaderField: "User-Agent") }
        let (data, http) = try await send(req)
        if let lost = Self.redirectDroppedPath(asked: url, landed: http?.url) {
            throw SiteIndexerError.unreachable(host, reason: lost)
        }
        guard SiteAccess.isChallenge(String(decoding: data.prefix(4000), as: UTF8.self), headers: http) else {
            return (data, http?.statusCode ?? 0)
        }
        if !SiteAccess.usesPlain(host) {
            req.setValue(SiteAccess.plainAgent, forHTTPHeaderField: "User-Agent")
            if let (d2, h2) = try? await send(req),
               !SiteAccess.isChallenge(String(decoding: d2.prefix(4000), as: UTF8.self), headers: h2) {
                SiteAccess.remember(plain: host)
                return (d2, h2?.statusCode ?? 0)
            }
        }
        guard let solver = SiteAccess.solver else { throw SiteIndexerError.challenge(host) }
        return try await solve(req, with: solver)
    }

    private func send(_ req: URLRequest) async throws -> (Data, HTTPURLResponse?) {
        try await Self.send(req, session: session)
    }

    /// Une requête ; si le DNS du système ne trouve pas le site, le DNS de secours chiffré essaie (voir SecureDNS).
    static func send(_ req: URLRequest, session: URLSession) async throws -> (Data, HTTPURLResponse?) {
        let host = req.url?.host ?? req.url?.absoluteString ?? ""
        if SecureDNS.usedHosts[host] != nil, let r = try? await SecureDNS.send(req) { return (r.0, r.1) }
        do {
            if SecureDNS.simulatedBlocked.contains(host) { throw URLError(.cannotFindHost) }
            let (d, r) = try await session.data(for: req)
            return (d, r as? HTTPURLResponse)
        } catch {
            guard SecureDNS.isLookupFailure(error) else {
                throw SiteIndexerError.unreachable(host, reason: NetworkReason.describe(error))
            }
            do {
                let (d, r) = try await SecureDNS.send(req)
                return (d, r)
            } catch {
                throw SiteIndexerError.unreachable(host, reason: SecureDNS.deadDomain)
            }
        }
    }

    private func solve(_ req: URLRequest, with solver: ChallengeSolver) async throws -> (Data, Int) {
        let host = req.url?.host ?? "Le site"
        do {
            let (d, code) = try await solver.fetch(req.url!, form: req.httpMethod == "POST" ? req.httpBody : nil)
            if SiteAccess.isChallenge(String(decoding: d.prefix(4000), as: UTF8.self), headers: nil) {
                throw SiteIndexerError.challenge(host)
            }
            SiteAccess.remember(browser: host)
            SiteAccess.noteSolved(host)
            return (d, code)
        } catch is NeedsHuman {
            throw SiteIndexerError.needsHuman(host)
        } catch let e as SiteIndexerError {
            throw e
        } catch {
            throw SiteIndexerError.challenge(host)
        }
    }

    static func isChallenge(_ body: String, headers: HTTPURLResponse?) -> Bool { SiteAccess.isChallenge(body, headers: headers) }

    // MARK: lecture de la page de résultats

    func parse(html: String, values: [String: String]) throws -> [TorznabItem] {
        var rows = 0
        return try parse(html: html, values: values, rows: &rows)
    }

    func parse(html: String, values: [String: String], rows count: inout Int) throws -> [TorznabItem] {
        let doc = try SwiftSoup.parse(html, values["Config.sitelink"] ?? base.absoluteString)
        var out: [TorznabItem] = []
        let found = try doc.select(SiteTemplate.render(definition.rowsSelector, values)).array()
        count = found.count
        for row in found {
            var v = values
            var ok = true
            for f in definition.fields {
                guard let value = try field(f, in: row, values: v) else {
                    if !f.optional, ["title", "download"].contains(f.name) { ok = false }
                    continue
                }
                v["Result." + f.name] = value
            }
            guard ok, let item = item(from: v) else { continue }
            out.append(item)
        }
        return out
    }

    func field(_ f: SiteDefinition.Field, in row: Element, values: [String: String]) throws -> String? {
        var raw: String?
        if !f.cases.isEmpty, let sel = f.selector.map({ SiteTemplate.render($0, values) }) {
            guard let el = try row.select(sel).first() else { return f.defaultValue }
            // la clé est un sélecteur : il vise l'élément lui-même ou l'un de ses enfants
            raw = f.cases.first { k, _ in
                k == "*" || (try? el.select(k).first()) != nil
                    || ((try? row.select(k).array()) ?? []).contains { $0 === el }
            }?.1
        } else if let sel = f.selector.map({ SiteTemplate.render($0, values) }) {
            guard let el = try row.select(sel).first() else { return f.defaultValue }
            let copy = el.copy() as? Element ?? el
            if let rm = f.remove { try copy.select(rm).remove() }
            raw = try f.attribute.map { try copy.attr($0) } ?? copy.text()
        } else if let t = f.text {
            raw = SiteTemplate.render(t, values)
        }
        guard let raw else { return f.defaultValue.map { SiteTemplate.render($0, values) } }
        return SiteFilters.apply(f.filters, to: raw, values).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    // MARK: lecture d'une réponse JSON (API)

    func parse(json body: String, values: [String: String]) throws -> [TorznabItem] {
        var rows = 0
        return try parse(json: body, values: values, rows: &rows)
    }

    func parse(json body: String, values: [String: String], rows count: inout Int) throws -> [TorznabItem] {
        guard let root = try? JSONSerialization.jsonObject(with: Data(body.utf8), options: [.fragmentsAllowed]) else {
            throw TorznabError.notTorznab
        }
        // « $ » = la racine ; un filtre après (« $:has(…) ») n'est pas géré
        var path = SiteTemplate.render(definition.rowsSelector, values).trimmingCharacters(in: .whitespaces)
        if let colon = path.firstIndex(of: ":") { path = String(path[..<colon]) }
        if path.hasPrefix("$") { path.removeFirst() }
        if path.hasPrefix(".") { path.removeFirst() }
        let found: Any? = path.isEmpty ? root : Self.lookup(path, in: root)
        let list: [Any] = (found as? [Any]) ?? (found.map { [$0] } ?? [])
        var rows: [(row: Any, parent: Any?)] = []
        for r in list {
            if let attr = definition.rowsAttribute {
                let child = Self.lookup(attr, in: r)
                if definition.rowsMultiple, let children = child as? [Any] { rows += children.map { ($0, r) } }
                else if let child { rows.append((child, r)) }
            } else {
                rows.append((r, nil))
            }
        }
        count = rows.count
        var out: [TorznabItem] = []
        for (row, parent) in rows {
            var v = values
            var ok = true
            for f in definition.fields {
                guard let value = jsonField(f, row: row, parent: parent, values: v) else {
                    if !f.optional, f.name == "title" { ok = false }
                    continue
                }
                v["Result." + f.name] = value
            }
            guard ok, let item = item(from: v) else { continue }
            // l'API d'un grand site répond une ligne factice quand il n'y a rien
            if let h = item.infoHash, h.allSatisfy({ $0 == "0" }) { count -= 1; continue }
            out.append(item)
        }
        return out
    }

    func jsonField(_ f: SiteDefinition.Field, row: Any, parent: Any?, values: [String: String]) -> String? {
        var raw: String?
        if let sel = f.selector.map({ SiteTemplate.render($0, values) }) {
            let value = sel.hasPrefix("..") ? parent.flatMap { Self.lookup(String(sel.dropFirst(2)), in: $0) } : Self.lookup(sel, in: row)
            guard let text = value.flatMap(Self.text) else { return f.defaultValue.map { SiteTemplate.render($0, values) } }
            if !f.cases.isEmpty {
                raw = f.cases.first { $0.0 == text }?.1 ?? f.cases.first { $0.0 == "*" }?.1
            } else {
                raw = text
            }
        } else if let t = f.text {
            raw = SiteTemplate.render(t, values)
        }
        guard let raw else { return f.defaultValue.map { SiteTemplate.render($0, values) } }
        return SiteFilters.apply(f.filters, to: raw, values).trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// « data.movies », « torrents.0.hash »…
    static func lookup(_ path: String, in obj: Any) -> Any? {
        var cur: Any? = obj
        for key in path.split(separator: ".").map(String.init) {
            let k = key.replacingOccurrences(of: "[", with: "").replacingOccurrences(of: "]", with: "")
            if let d = cur as? [String: Any] { cur = d[k] }
            else if let a = cur as? [Any], let i = Int(k), a.indices.contains(i) { cur = a[i] }
            else { return nil }
        }
        return cur is NSNull ? nil : cur
    }

    static func text(_ v: Any) -> String? {
        switch v {
        case let s as String: return s
        case let n as NSNumber:
            if CFGetTypeID(n) == CFBooleanGetTypeID() { return n.boolValue ? "true" : "false" }
            return n.stringValue
        default: return nil
        }
    }

    func absolute(_ s: String?, site: String? = nil) -> String? {
        guard let s, !s.isEmpty else { return nil }
        if s.hasPrefix("magnet:") { return s }
        return URL(string: s, relativeTo: site.flatMap(URL.init(string:)) ?? working ?? base)?.absoluteString
    }

    func item(from v: [String: String]) -> TorznabItem? {
        func r(_ k: String) -> String? { v["Result." + k].flatMap { $0.isEmpty ? nil : $0 } }
        guard let title = r("title") else { return nil }
        let download = absolute(r("download") ?? r("magnet"), site: v["Config.sitelink"])
        let details = absolute(r("details") ?? r("comments"), site: v["Config.sitelink"])
        guard download != nil || details != nil else { return nil }
        var cats: [Int] = []
        if let c = r("category") { cats = c.split(separator: ",").compactMap { definition.categoryMap[String($0)] ?? Int($0) } }
        if let d = r("categorydesc"), let n = Newznab.category(named: d) { cats.append(n) }
        var it = TorznabItem(title: title, guid: download ?? details ?? title, size: r("size").map(SiteFilters.size) ?? 0,
                             categories: cats)
        if let d = download, d.hasPrefix("magnet:") { it.magnet = d } else { it.link = download }
        // API qui ne donne que l'empreinte : on fabrique le magnet (comme Prowlarr), avec quelques trackers publics
        if it.magnet == nil, it.link == nil || it.link == details, let h = r("infohash"), h.count == 40 || h.count == 32 {
            it.magnet = Self.magnet(hash: h, name: title)
            it.link = nil
        }
        it.detailsURL = details
        it.infoHash = r("infohash")?.lowercased() ?? it.magnet.flatMap { TorrentPayload.infoHash(magnet: $0) }
        it.seeders = r("seeders").flatMap(SiteFilters.int)
        it.leechers = r("leechers").flatMap(SiteFilters.int)
        if let s = it.seeders, let l = it.leechers { it.peers = s + l }
        it.grabs = r("grabs").flatMap(SiteFilters.int)
        it.published = r("date").flatMap { SiteFilters.date($0) }
        it.imdbId = r("imdb") ?? r("imdbid")
        if let f = r("downloadvolumefactor") { it.downloadFactor = Double(f) }
        return it
    }

    static let publicTrackers = [
        "udp://tracker.opentrackr.org:1337/announce", "udp://open.demonii.com:1337/announce",
        "udp://tracker.torrent.eu.org:451/announce", "udp://exodus.desync.com:6969/announce",
    ]

    static func magnet(hash: String, name: String) -> String {
        let dn = name.addingPercentEncoding(withAllowedCharacters: .urlQueryAllowed.subtracting(CharacterSet(charactersIn: "&=+"))) ?? ""
        let tr = publicTrackers.map { "&tr=" + ($0.addingPercentEncoding(withAllowedCharacters: .alphanumerics) ?? "") }.joined()
        return "magnet:?xt=urn:btih:\(hash.lowercased())&dn=\(dn)" + tr
    }

    // MARK: téléchargement

    public func fetchTorrent(_ item: TorznabItem) async throws -> TorrentPayload {
        if let m = item.magnet { return .magnet(m) }
        guard let link = item.link ?? item.detailsURL, let url = URL(string: link) else { throw TorznabError.noDownload }
        // la plupart des sites publics : le lien de la liste mène à la page du torrent, où est le magnet
        if !definition.downloadSelectors.isEmpty {
            let html = try await get(url)
            let doc = try SwiftSoup.parse(html, url.absoluteString)
            let v = values(keywords: "")
            for s in definition.downloadSelectors {
                guard let el = try doc.select(SiteTemplate.render(s.selector, v)).first() else { continue }
                let raw = SiteFilters.apply(s.filters, to: try s.attribute.map { try el.attr($0) } ?? el.text())
                guard let found = URL(string: raw, relativeTo: url)?.absoluteString, !raw.isEmpty else { continue }
                if found.hasPrefix("magnet:") || raw.hasPrefix("magnet:") { return .magnet(raw.hasPrefix("magnet:") ? raw : found) }
                return try await torrentFile(URL(string: found)!, name: item.title)
            }
            throw SiteIndexerError.noMagnet
        }
        return try await torrentFile(url, name: item.title)
    }

    func torrentFile(_ url: URL, name: String) async throws -> TorrentPayload {
        let (data, code) = try await load(URLRequest(url: url))
        guard code < 400, data.first == UInt8(ascii: "d") else { throw SiteIndexerError.noMagnet }
        let safe = name.components(separatedBy: CharacterSet(charactersIn: "/\\:")).joined(separator: "_")
        return .file(data, name: safe + ".torrent")
    }
}
