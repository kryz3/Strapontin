import Foundation
import SwiftSoup

public enum SiteIndexerError: LocalizedError {
    case needsLogin, unsupportedMethod, unreachable(String), http(Int), challenge(String), noMagnet

    public var errorDescription: String? {
        switch self {
        case .needsLogin: return "Ce site demande un compte : seuls les sites publics sont gérés comme source « site »."
        case .unsupportedMethod: return "Ce site cherche par formulaire (POST) : pas encore géré."
        case .unreachable(let h): return "Site injoignable (\(h)). L'adresse a peut-être changé : mets la nouvelle dans les réglages."
        case .http(let c): return "Le site a répondu \(c). L'adresse a peut-être changé."
        case .challenge(let h): return "\(h) affiche une vérification anti-robot : il ne peut pas être lu automatiquement pour l'instant."
        case .noMagnet: return "Lien de téléchargement introuvable sur la page du torrent."
        }
    }
}

/// Source « site » : un site public lu d'après sa définition Cardigann (voir SiteDefinition).
public actor SiteIndexer: IndexerSource {
    public nonisolated let movieCategories: [Int]
    public nonisolated let tvCategories: [Int]
    let definition: SiteDefinition
    let base: URL
    let session: URLSession

    /// `address` : adresse du site (vide = la première de la définition ; les sites publics changent souvent de domaine).
    public init(definition: SiteDefinition, address: String, movieCategories: [Int] = [], tvCategories: [Int] = [],
                protocolClasses: [AnyClass]? = nil) {
        self.definition = definition
        var a = address.trimmingCharacters(in: .whitespacesAndNewlines)
        if a.isEmpty { a = definition.links.first ?? "" }
        if !a.contains("://") { a = "https://" + a }
        if !a.hasSuffix("/") { a += "/" }
        base = URL(string: a) ?? URL(string: "https://invalid.invalid/")!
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

    func values(keywords: String) -> [String: String] {
        var v: [String: String] = [:]
        for (k, d) in definition.settings { v["Config." + k] = d }
        let kw = SiteFilters.apply(definition.keywordsFilters, to: keywords.trimmingCharacters(in: .whitespaces))
        v["Keywords"] = kw
        v["Query.Keywords"] = kw
        v["Config.sitelink"] = base.absoluteString
        return v
    }

    func run(keywords: String) async throws -> [TorznabItem] {
        guard !definition.requiresLogin else { throw SiteIndexerError.needsLogin }
        guard definition.searchMethod == "get" else { throw SiteIndexerError.unsupportedMethod }
        let v = values(keywords: keywords)
        // plusieurs pages de recherche (page 2, ou une par catégorie) : les deux premières, sans doublon
        var urls: [URL] = []
        for p in definition.searchPaths {
            let u = searchURL(v, path: p)
            if !urls.contains(u) { urls.append(u) }
            if urls.count == 2 { break }
        }
        var all: [TorznabItem] = [], ids = Set<String>()
        for (n, url) in urls.enumerated() {
            if n > 0, definition.requestDelay > 0 {
                try? await Task.sleep(nanoseconds: UInt64(min(definition.requestDelay, 3) * 1_000_000_000))
            }
            let items: [TorznabItem]
            do {
                let body = try await get(url)
                items = definition.responseJSON ? try parse(json: body, values: v) : try parse(html: body, values: v)
            } catch { if n == 0 { throw error } else { break } }
            for it in items where ids.insert(it.id).inserted { all.append(it) }
            if items.isEmpty { break }
        }
        return all
    }

    func searchURL(_ v: [String: String], path template: String? = nil) -> URL {
        // les mots-clés vont dans le chemin : on les encode avant de rendre le modèle
        var pathValues = v
        for k in ["Keywords", "Query.Keywords"] {
            pathValues[k] = v[k]?.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed.subtracting(CharacterSet(charactersIn: "/?#")))
        }
        var path = SiteTemplate.render(template ?? definition.searchPath, pathValues)
        if path.hasPrefix("/") { path.removeFirst() }
        var url = URL(string: path, relativeTo: base)?.absoluteURL ?? base
        let inputs = definition.searchInputs.map { URLQueryItem(name: $0.0, value: SiteTemplate.render($0.1, v)) }
            .filter { !($0.value ?? "").isEmpty || $0.name != "$raw" }
        if !inputs.isEmpty, var c = URLComponents(url: url, resolvingAgainstBaseURL: true) {
            c.queryItems = (c.queryItems ?? []) + inputs.filter { $0.name != "$raw" }
            url = c.url ?? url
        }
        return url
    }

    func get(_ url: URL) async throws -> String {
        let data: Data, resp: URLResponse
        do { (data, resp) = try await session.data(from: url) } catch { throw SiteIndexerError.unreachable(url.host ?? url.absoluteString) }
        let http = resp as? HTTPURLResponse
        let code = http?.statusCode ?? 0
        let body = String(decoding: data, as: UTF8.self)
        if Self.isChallenge(body, headers: http) { throw SiteIndexerError.challenge(url.host ?? "Le site") }
        guard code < 400 else { throw SiteIndexerError.http(code) }
        return body
    }

    static func isChallenge(_ body: String, headers: HTTPURLResponse?) -> Bool {
        if headers?.value(forHTTPHeaderField: "cf-mitigated") == "challenge" { return true }
        let head = body.prefix(4000).lowercased()
        return head.contains("just a moment...") || head.contains("cf-chl-") || head.contains("challenge-platform")
            || head.contains("ddos-guard")
    }

    // MARK: lecture de la page de résultats

    func parse(html: String, values: [String: String]) throws -> [TorznabItem] {
        let doc = try SwiftSoup.parse(html, base.absoluteString)
        var out: [TorznabItem] = []
        for row in try doc.select(SiteTemplate.render(definition.rowsSelector, values)).array() {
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
            if let h = item.infoHash, h.allSatisfy({ $0 == "0" }) { continue }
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

    func absolute(_ s: String?) -> String? {
        guard let s, !s.isEmpty else { return nil }
        if s.hasPrefix("magnet:") { return s }
        return URL(string: s, relativeTo: base)?.absoluteString
    }

    func item(from v: [String: String]) -> TorznabItem? {
        func r(_ k: String) -> String? { v["Result." + k].flatMap { $0.isEmpty ? nil : $0 } }
        guard let title = r("title") else { return nil }
        let download = absolute(r("download") ?? r("magnet"))
        let details = absolute(r("details") ?? r("comments"))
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
        let data: Data, resp: URLResponse
        do { (data, resp) = try await session.data(from: url) } catch { throw SiteIndexerError.unreachable(url.host ?? "") }
        let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
        guard code < 400, data.first == UInt8(ascii: "d") else { throw SiteIndexerError.noMagnet }
        let safe = name.components(separatedBy: CharacterSet(charactersIn: "/\\:")).joined(separator: "_")
        return .file(data, name: safe + ".torrent")
    }
}
