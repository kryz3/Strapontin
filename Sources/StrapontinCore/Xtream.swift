import Foundation

/// Fournisseurs « Xtream Codes » : la playlist M3U est une adresse `get.php?username=…&password=…` ; leur API donne le
/// catalogue à la demande proprement rangé (films, séries avec saisons et épisodes, catégories, résumés, affiches).
public struct XtreamAccount: Hashable, Sendable {
    public var base: String       // https://hote:port
    public var username: String
    public var password: String

    /// Reconnaît une adresse de playlist Xtream (`/get.php?username=…&password=…`).
    public static func from(playlistURL: String) -> XtreamAccount? {
        guard let c = URLComponents(string: playlistURL), c.path.hasSuffix("get.php") || c.path.hasSuffix("player_api.php"),
              let u = c.queryItems?.first(where: { $0.name == "username" })?.value,
              let p = c.queryItems?.first(where: { $0.name == "password" })?.value,
              let scheme = c.scheme, let host = c.host else { return nil }
        return XtreamAccount(base: "\(scheme)://\(host)" + (c.port.map { ":\($0)" } ?? ""), username: u, password: p)
    }

    public func api(_ action: String, _ extra: [String: String] = [:]) -> URL? {
        var c = URLComponents(string: base + "/player_api.php")
        c?.queryItems = [URLQueryItem(name: "username", value: username), URLQueryItem(name: "password", value: password),
                         URLQueryItem(name: "action", value: action)] + extra.map { URLQueryItem(name: $0.key, value: $0.value) }
        return c?.url
    }

    /// Le guide des programmes du compte (XMLTV), quand la playlist n'en annonce pas d'autre.
    public var guideURL: String? {
        var c = URLComponents(string: base + "/xmltv.php")
        c?.queryItems = [URLQueryItem(name: "username", value: username), URLQueryItem(name: "password", value: password)]
        return c?.url?.absoluteString
    }

    public func liveURL(_ id: Int, ext: String = "ts") -> String { "\(base)/live/\(username)/\(password)/\(id).\(ext)" }
    public func movieURL(_ id: Int, ext: String) -> String { "\(base)/movie/\(username)/\(password)/\(id).\(ext)" }
    public func episodeURL(_ id: String, ext: String) -> String { "\(base)/series/\(username)/\(password)/\(id).\(ext)" }
}

extension XtreamAccount {
    /// Le compte d'une adresse de flux Xtream (`/live/<id>/<mdp>/123.ts`, `/movie/…`, `/series/…`).
    public static func from(streamURL: String) -> XtreamAccount? {
        guard let c = URLComponents(string: streamURL), let scheme = c.scheme, let host = c.host else { return nil }
        let parts = c.path.split(separator: "/").map(String.init)
        guard parts.count >= 4, ["live", "movie", "series"].contains(parts[parts.count - 4]) else { return nil }
        return XtreamAccount(base: "\(scheme)://\(host)" + (c.port.map { ":\($0)" } ?? ""),
                             username: parts[parts.count - 3], password: parts[parts.count - 2])
    }

    /// L'adresse qui donne l'état du compte (`player_api.php` sans action).
    public var statusURL: URL? {
        var c = URLComponents(string: base + "/player_api.php")
        c?.queryItems = [URLQueryItem(name: "username", value: username), URLQueryItem(name: "password", value: password)]
        return c?.url
    }
}

/// L'état d'un abonnement Xtream (`user_info` de `player_api.php`) : expiré, suspendu, connexions…
public struct XtreamAccountStatus: Equatable, Sendable {
    public var authenticated: Bool
    public var status: String
    public var expires: Date?
    public var activeConnections: Int?
    public var maxConnections: Int?

    public init(authenticated: Bool, status: String, expires: Date?, activeConnections: Int?, maxConnections: Int?) {
        self.authenticated = authenticated; self.status = status; self.expires = expires
        self.activeConnections = activeConnections; self.maxConnections = maxConnections
    }

    public static func parse(_ data: Data) -> XtreamAccountStatus? {
        guard let j = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let info = j["user_info"] as? [String: Any] else { return nil }
        return XtreamAccountStatus(authenticated: XtreamParser.int(info["auth"]) == 1,
                                   status: (info["status"] as? String) ?? "",
                                   expires: XtreamParser.double(info["exp_date"]).flatMap { $0 > 0 ? Date(timeIntervalSince1970: $0) : nil },
                                   activeConnections: XtreamParser.int(info["active_cons"]),
                                   maxConnections: XtreamParser.int(info["max_connections"]))
    }

    /// Ce qui empêche de regarder, en clair ; nil si le compte est utilisable.
    /// `countConnections` : seulement quand un flux vient d'être refusé (sinon ce lecteur peut être la connexion comptée).
    public func problem(now: Date = Date(), timeZone: TimeZone = .current, countConnections: Bool = true) -> String? {
        guard authenticated else { return "Identifiants IPTV refusés par le serveur : vérifie l'adresse de la playlist." }
        let f = DateFormatter()
        f.locale = Locale(identifier: "fr_FR")
        f.timeZone = timeZone
        f.dateFormat = "dd/MM/yyyy"
        switch status.lowercased() {
        case "expired":
            return "Abonnement IPTV expiré" + (expires.map { " le \(f.string(from: $0))" } ?? "") + " : renouvelle-le chez ton fournisseur."
        case "banned": return "Compte IPTV suspendu par le fournisseur (statut « Banned »)."
        case "disabled": return "Compte IPTV désactivé par le fournisseur (statut « Disabled »)."
        case "active", "":
            if let e = expires, e < now { return "Abonnement IPTV expiré le \(f.string(from: e)) : renouvelle-le chez ton fournisseur." }
            if countConnections, let a = activeConnections, let m = maxConnections, m > 0, a >= m {
                return "Nombre maximal de connexions atteint (\(a)/\(m)) : un autre appareil regarde déjà avec ce compte."
            }
            return nil
        default: return "Compte IPTV refusé par le serveur (statut « \(status) »)."
        }
    }
}

/// Un film ou une série du catalogue à la demande.
public struct VODItem: Identifiable, Hashable, Sendable {
    public var id: String
    public var kind: IPTVKind            // .movie ou .series
    public var name: String
    public var poster: String?
    public var category: String
    public var plot: String?
    public var rating: Double?
    public var year: Int?
    public var tmdbId: Int?
    /// Film : adresse à lire. Série : vide (épisodes à demander).
    public var url: String?
    /// Série Xtream : identifiant pour get_series_info.
    public var seriesId: Int?

    public init(id: String, kind: IPTVKind, name: String, poster: String?, category: String, plot: String?, rating: Double?,
                year: Int?, tmdbId: Int?, url: String?, seriesId: Int?) {
        self.id = id; self.kind = kind; self.name = name; self.poster = poster; self.category = category; self.plot = plot
        self.rating = rating; self.year = year; self.tmdbId = tmdbId; self.url = url; self.seriesId = seriesId
    }
}

public struct VODEpisode: Identifiable, Hashable, Sendable {
    public var id: String
    public var season: Int
    public var episode: Int
    public var title: String
    public var plot: String?
    public var still: String?
    public var duration: String?
    public var url: String

    public init(id: String, season: Int, episode: Int, title: String, plot: String?, still: String?, duration: String?, url: String) {
        self.id = id; self.season = season; self.episode = episode; self.title = title; self.plot = plot; self.still = still
        self.duration = duration; self.url = url
    }
}

public enum XtreamParser {
    static func int(_ v: Any?) -> Int? { (v as? Int) ?? (v as? String).flatMap { Int($0) } }
    static func double(_ v: Any?) -> Double? { (v as? Double) ?? (v as? Int).map(Double.init) ?? (v as? String).flatMap { Double($0) } }

    public static func categories(_ data: Data) -> [String: String] {
        let list = (try? JSONSerialization.jsonObject(with: data)) as? [[String: Any]] ?? []
        var out: [String: String] = [:]
        for c in list { if let id = c["category_id"].map({ "\($0)" }), let n = c["category_name"] as? String { out[id] = n } }
        return out
    }

    public static func movies(_ data: Data, account: XtreamAccount, categories: [String: String]) -> [VODItem] {
        let list = (try? JSONSerialization.jsonObject(with: data)) as? [[String: Any]] ?? []
        return list.compactMap { m in
            guard let id = int(m["stream_id"]), let name = m["name"] as? String else { return nil }
            let ext = (m["container_extension"] as? String).flatMap { $0.isEmpty ? nil : $0 } ?? "mp4"
            let cat = m["category_id"].map { "\($0)" }.flatMap { categories[$0] } ?? "Films"
            return VODItem(id: "xt-movie-\(id)", kind: .movie, name: name, poster: (m["stream_icon"] as? String).flatMap { $0.isEmpty ? nil : $0 },
                           category: cat, plot: m["plot"] as? String, rating: double(m["rating"]),
                           year: int(m["year"]) ?? VODTitle.year(name), tmdbId: int(m["tmdb"]) ?? int(m["tmdb_id"]),
                           url: account.movieURL(id, ext: ext), seriesId: nil)
        }
    }

    public static func series(_ data: Data, categories: [String: String]) -> [VODItem] {
        let list = (try? JSONSerialization.jsonObject(with: data)) as? [[String: Any]] ?? []
        return list.compactMap { s in
            guard let id = int(s["series_id"]), let name = s["name"] as? String else { return nil }
            let cat = s["category_id"].map { "\($0)" }.flatMap { categories[$0] } ?? "Séries"
            return VODItem(id: "xt-series-\(id)", kind: .series, name: name, poster: (s["cover"] as? String).flatMap { $0.isEmpty ? nil : $0 },
                           category: cat, plot: s["plot"] as? String, rating: double(s["rating"]),
                           year: (s["releaseDate"] as? String).flatMap { Int($0.prefix(4)) } ?? VODTitle.year(name),
                           tmdbId: int(s["tmdb"]) ?? int(s["tmdb_id"]), url: nil, seriesId: id)
        }
    }

    /// get_live_streams : les chaînes, rangées par catégorie. Identifiants stables « <playlist>/x<stream_id> ».
    public static func liveChannels(_ data: Data, account: XtreamAccount, categories: [String: String], playlist: String) -> [IPTVEntry] {
        let list = (try? JSONSerialization.jsonObject(with: data)) as? [[String: Any]] ?? []
        return list.compactMap { c in
            guard let id = int(c["stream_id"]), let name = c["name"] as? String else { return nil }
            let group = c["category_id"].map { "\($0)" }.flatMap { categories[$0] } ?? "Autres"
            let tvg = (c["epg_channel_id"] as? String).flatMap { $0.isEmpty ? nil : $0 }
            return IPTVEntry(id: "\(playlist)/x\(id)", name: name, url: account.liveURL(id), tvgId: tvg,
                             logo: (c["stream_icon"] as? String).flatMap { $0.isEmpty ? nil : $0 }, group: group,
                             number: int(c["num"]), kind: .live, playlist: playlist,
                             country: IPTVCountry.detect(group: group, name: name, tvgId: tvg))
        }
    }

    /// get_vod_streams / get_series : l'index léger des films et séries (pas d'adresse, rebâtie à la lecture).
    /// Une entrée de get_vod_streams / get_series, champs utiles seulement (les serveurs mettent nombres ou textes).
    struct LeanVOD: Decodable {
        struct Flex: Decodable {
            var int: Int?; var text: String?
            init(from d: Decoder) throws {
                let c = try d.singleValueContainer()
                if let i = try? c.decode(Int.self) { int = i; text = String(i) }
                else if let s = try? c.decode(String.self) { text = s; int = Int(s.trimmingCharacters(in: .whitespaces)) }
                else if let x = try? c.decode(Double.self) { int = Int(x); text = String(x) }
            }
        }
        var stream_id: Flex?; var series_id: Flex?; var name: Flex?; var container_extension: Flex?
        var year: Flex?; var releaseDate: Flex?; var cover: Flex?; var stream_icon: Flex?; var tmdb: Flex?; var tmdb_id: Flex?
    }
    /// Lecture légère d'une liste entière (dizaines de milliers de titres) : décodage direct des seuls champs utiles,
    /// sans l'arbre complet de JSONSerialization (qui faisait monter l'app à plus d'un Go). Nil si ce n'est pas une liste.
    public static func vodRefsLean(_ data: Data, kind: IPTVKind) -> [VODRef]? {
        struct Item: Decodable {
            var v: LeanVOD?
            init(from d: Decoder) throws { v = try? LeanVOD(from: d) }
        }
        guard let list = try? JSONDecoder().decode([Item].self, from: data) else { return nil }
        return list.compactMap { it in
            guard let m = it.v, let id = (kind == .series ? m.series_id : m.stream_id)?.int, let name = m.name?.text else { return nil }
            let ext = m.container_extension?.text.flatMap { $0.isEmpty ? nil : $0 }
            let year = m.year?.int ?? m.releaseDate?.text.flatMap { Int($0.prefix(4)) }
            let poster = (kind == .series ? m.cover : m.stream_icon)?.text.flatMap { $0.isEmpty ? nil : $0 }
            return VODRef(id: "x\(kind == .series ? "s" : "m")\(id)", kind: kind, name: name, tmdb: m.tmdb?.int ?? m.tmdb_id?.int,
                          stream: id, ext: ext, poster: poster, year: year.flatMap { (1900...2099).contains($0) ? $0 : nil })
        }
    }

    public static func vodRefs(_ data: Data, kind: IPTVKind) -> [VODRef] {
        let list = (try? JSONSerialization.jsonObject(with: data)) as? [[String: Any]] ?? []
        return list.compactMap { m in
            let idKey = kind == .series ? "series_id" : "stream_id"
            guard let id = int(m[idKey]), let name = m["name"] as? String else { return nil }
            let ext = (m["container_extension"] as? String).flatMap { $0.isEmpty ? nil : $0 }
            let year = int(m["year"]) ?? (m["releaseDate"] as? String).flatMap { Int($0.prefix(4)) }
            let poster = ((m[kind == .series ? "cover" : "stream_icon"]) as? String).flatMap { $0.isEmpty ? nil : $0 }
            return VODRef(id: "x\(kind == .series ? "s" : "m")\(id)", kind: kind, name: name, tmdb: int(m["tmdb"]) ?? int(m["tmdb_id"]),
                          stream: id, ext: ext, poster: poster, year: year.flatMap { (1900...2099).contains($0) ? $0 : nil })
        }
    }

    /// get_short_epg : ce qui passe et la suite (titres en base64).
    public static func shortEPG(_ data: Data) -> [ProgramGuide.Program] {
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let list = root["epg_listings"] as? [[String: Any]] else { return [] }
        func text(_ v: Any?) -> String? {
            guard let s = v as? String else { return nil }
            return Data(base64Encoded: s).flatMap { String(data: $0, encoding: .utf8) } ?? s
        }
        return list.compactMap { e in
            guard let start = double(e["start_timestamp"]), let stop = double(e["stop_timestamp"]), let t = text(e["title"]) else { return nil }
            return ProgramGuide.Program(start: Date(timeIntervalSince1970: start), stop: Date(timeIntervalSince1970: stop), title: t,
                                        detail: text(e["description"]))
        }
    }

    /// get_series_info : épisodes par saison.
    public static func episodes(_ data: Data, account: XtreamAccount) -> [VODEpisode] {
        guard let root = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let bySeason = root["episodes"] as? [String: Any] else { return [] }
        var out: [VODEpisode] = []
        for (key, value) in bySeason {
            for e in value as? [[String: Any]] ?? [] {
                guard let id = e["id"].map({ "\($0)" }) else { continue }
                let info = e["info"] as? [String: Any] ?? [:]
                let ext = (e["container_extension"] as? String).flatMap { $0.isEmpty ? nil : $0 } ?? "mp4"
                let n = int(e["episode_num"]) ?? 0
                out.append(VODEpisode(id: id, season: int(e["season"]) ?? Int(key) ?? 1, episode: n,
                                      title: (e["title"] as? String) ?? "Épisode \(n)", plot: info["plot"] as? String,
                                      still: info["movie_image"] as? String, duration: info["duration"] as? String,
                                      url: account.episodeURL(id, ext: ext)))
            }
        }
        return renumberAbsolute(out.sorted { ($0.season, $0.episode) < ($1.season, $1.episode) })
    }

    /// Certains fournisseurs numérotent les épisodes d'un bout à l'autre de la série (saison 2 : 23, 24…) : on les
    /// ramène à la numérotation par saison de TMDb (1, 2…) quand une saison reprend exactement là où la précédente
    /// s'arrête. Une saison incomplète (5 à 10 seulement) garde ses numéros.
    public static func renumberAbsolute(_ list: [VODEpisode]) -> [VODEpisode] {
        var out = list
        let lastOf = Dictionary(grouping: list, by: \.season).mapValues { $0.map(\.episode).max() ?? 0 }
        for s in Set(list.map(\.season)) where s > 1 {
            let idx = out.indices.filter { out[$0].season == s }.sorted { out[$0].episode < out[$1].episode }
            let nums = idx.map { out[$0].episode }
            guard let first = nums.first, first > 1, let prev = lastOf[s - 1], first == prev + 1,
                  nums == Array(first..<(first + nums.count)) else { continue }
            for (i, j) in idx.enumerated() { out[j].episode = i + 1 }
        }
        return out
    }
}

/// Titres du catalogue IPTV, souvent bruités (« FR | Dune (2021) [MULTI] 4K ») : le titre et l'année pour TMDb.
public enum VODTitle {
    public static func clean(_ name: String) -> String {
        var s = name
        // préfixes de langue ou de fournisseur : « FR | », « |FR| », « VF - »
        s = s.replacingOccurrences(of: #"^\s*(\|?[A-Z]{2,4}\|?\s*[|:\-]\s*)+"#, with: "", options: .regularExpression)
        s = s.replacingOccurrences(of: #"[\[\(][^\]\)]*(multi|vf|vostfr|4k|uhd|hd|fhd|sd|1080p|720p|hdr)[^\]\)]*[\]\)]"#, with: "",
                                   options: [.regularExpression, .caseInsensitive])
        s = s.replacingOccurrences(of: #"\b(4K|UHD|FHD|HD|SD|HEVC|MULTI|VF|VOSTFR|1080p|720p|HDR)\b"#, with: "",
                                   options: [.regularExpression, .caseInsensitive])
        s = s.replacingOccurrences(of: #"\(\s*(19|20)\d{2}\s*\)"#, with: "", options: .regularExpression)
        s = s.replacingOccurrences(of: #"\s+-\s*(19|20)\d{2}\s*$"#, with: "", options: .regularExpression)
        return s.replacingOccurrences(of: #"\s{2,}"#, with: " ", options: .regularExpression)
            .trimmingCharacters(in: CharacterSet(charactersIn: " -|:"))
    }

    public static func year(_ name: String) -> Int? {
        guard let r = name.range(of: #"\b(19|20)\d{2}\b"#, options: .regularExpression) else { return nil }
        return Int(name[r])
    }
}
