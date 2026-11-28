import Foundation

/// Fiches TMDb pour ce qu'on n'a pas encore : tendances et recherche.
extension TMDbClient {
    /// Tendances de la semaine (films ou séries).
    public func trending(_ kind: MediaKind) async throws -> [TMDbSearchResult] {
        results(try await get("/trending/\(kind.rawValue)/week"), kind: kind)
    }

    /// Films / séries populaires en ce moment.
    public func popular(_ kind: MediaKind) async throws -> [TMDbSearchResult] {
        results(try await get("/\(kind.rawValue)/popular"), kind: kind)
    }

    /// Numéros des saisons d'une série (sans les « spéciaux », saison 0).
    public func seasonNumbers(tvId: Int) async -> [Int] {
        guard let d = try? await get("/tv/\(tvId)") else { return [] }
        return (d["seasons"] as? [[String: Any]] ?? []).compactMap { $0["season_number"] as? Int }.filter { $0 > 0 }.sorted()
    }

    func results(_ d: [String: Any], kind: MediaKind) -> [TMDbSearchResult] {
        (d["results"] as? [[String: Any]] ?? []).compactMap { r in
            guard let id = r["id"] as? Int else { return nil }
            let date = (r["release_date"] as? String) ?? (r["first_air_date"] as? String) ?? ""
            return TMDbSearchResult(id: id, kind: kind, title: (r["title"] as? String) ?? (r["name"] as? String) ?? "?",
                                    year: Int(date.prefix(4)), overview: r["overview"] as? String ?? "",
                                    posterPath: r["poster_path"] as? String)
        }
    }
}

extension TMDbSearchResult {
    /// Pour afficher une fiche connue (un suivi, par ex.) avec les mêmes cartes que les résultats TMDb.
    public init(kind: MediaKind, tmdbId: Int, title: String, year: Int?, posterPath: String?) {
        self.init(id: tmdbId, kind: kind, title: title, year: year, overview: "", posterPath: posterPath)
    }
}

// MARK: « Pour toi »

extension TMDbClient {
    /// Recommandations TMDb à partir d'un titre (« Parce que tu as aimé … »).
    public func recommendations(_ kind: MediaKind, id: Int, because: String?) async throws -> [TMDbPick] {
        Self.picks(try await get("/\(kind.rawValue)/\(id)/recommendations"), kind: kind, because: because)
    }

    /// Découverte guidée par les genres préférés (« | » = l'un ou l'autre), titres bien notés et assez votés.
    public func discover(_ kind: MediaKind, genres: [Int], page: Int = 1) async throws -> [TMDbPick] {
        try await discover(kind, DiscoverQuery(genres: genres, page: page))
    }

    /// Découverte avec filtres (genre, tri, note, durée, époque).
    public func discover(_ kind: MediaKind, _ q: DiscoverQuery) async throws -> [TMDbPick] {
        Self.picks(try await get("/discover/\(kind.rawValue)", q.params(kind)), kind: kind, because: nil)
    }

    /// Dernier épisode diffusé d'une série (« aaaa-mm-jj », saison, épisode).
    public func lastAired(tvId: Int) async -> (date: String, season: Int, episode: Int)? {
        guard let d = try? await get("/tv/\(tvId)"), let e = d["last_episode_to_air"] as? [String: Any],
              let date = e["air_date"] as? String, let s = e["season_number"] as? Int, let n = e["episode_number"] as? Int
        else { return nil }
        return (date, s, n)
    }

    /// Les titres les plus connus d'une personne (rôles et réalisations), les plus votés d'abord.
    public func knownFor(personId: Int) async throws -> [TMDbSearchResult] {
        let d = try await get("/person/\(personId)/combined_credits")
        let all = (d["cast"] as? [[String: Any]] ?? []) + (d["crew"] as? [[String: Any]] ?? []).filter { ($0["job"] as? String) == "Director" }
        var seen = Set<String>()
        return all.compactMap { r -> (TMDbSearchResult, Int)? in
            guard let id = r["id"] as? Int, let kind = MediaKind(rawValue: r["media_type"] as? String ?? ""),
                  r["poster_path"] as? String != nil, seen.insert("\(kind.rawValue):\(id)").inserted else { return nil }
            let genres = r["genre_ids"] as? [Int] ?? []
            if kind == .tv, !Set(genres).isDisjoint(with: [10767, 10763, 99]) { return nil }   // talk-shows, actualités
            let date = (r["release_date"] as? String) ?? (r["first_air_date"] as? String) ?? ""
            return (TMDbSearchResult(id: id, kind: kind, title: (r["title"] as? String) ?? (r["name"] as? String) ?? "?",
                                     year: Int(date.prefix(4)), overview: r["overview"] as? String ?? "",
                                     posterPath: r["poster_path"] as? String), r["vote_count"] as? Int ?? 0)
        }
        .filter { $0.1 >= 50 }
        .sorted { $0.1 > $1.1 }
        .map(\.0)
    }

    /// Titres similaires (mots-clés et genres proches) : complète les recommandations.
    public func similar(_ kind: MediaKind, id: Int) async throws -> [TMDbPick] {
        Self.picks(try await get("/\(kind.rawValue)/\(id)/similar"), kind: kind, because: nil)
    }

    /// Démarrage à froid : les mieux notés.
    public func topRated(_ kind: MediaKind) async throws -> [TMDbPick] {
        Self.picks(try await get("/\(kind.rawValue)/top_rated"), kind: kind, because: nil)
    }

    /// Genres de TMDb dans la langue choisie : nom → identifiant.
    public func genreIds(_ kind: MediaKind) async throws -> [String: Int] {
        let list = try await get("/genre/\(kind.rawValue)/list")["genres"] as? [[String: Any]] ?? []
        var out: [String: Int] = [:]
        for g in list { if let id = g["id"] as? Int, let name = g["name"] as? String { out[name] = id } }
        return out
    }

    static func picks(_ d: [String: Any], kind: MediaKind, because: String?) -> [TMDbPick] {
        (d["results"] as? [[String: Any]] ?? []).compactMap { r in
            guard let id = r["id"] as? Int else { return nil }
            let date = (r["release_date"] as? String) ?? (r["first_air_date"] as? String) ?? ""
            return TMDbPick(tmdbId: id, kind: kind, title: (r["title"] as? String) ?? (r["name"] as? String) ?? "?",
                            year: Int(date.prefix(4)), overview: r["overview"] as? String ?? "",
                            posterPath: r["poster_path"] as? String, backdropPath: r["backdrop_path"] as? String,
                            genreIds: r["genre_ids"] as? [Int] ?? [], vote: r["vote_average"] as? Double ?? 0,
                            voteCount: r["vote_count"] as? Int ?? 0, popularity: r["popularity"] as? Double ?? 0,
                            because: because)
        }
    }
}

/// Filtres de la découverte TMDb.
public struct DiscoverQuery: Hashable, Sendable {
    public enum Sort: String, CaseIterable, Sendable { case popular = "popularity.desc", rated = "vote_average.desc", recent = "date.desc" }
    public var genres: [Int] = []
    /// Tous les genres (« , ») plutôt que l'un d'eux (« | »).
    public var allGenres = false
    public var sort: Sort = .popular
    public var minVotes = 200
    public var minRating: Double? = 6.5
    public var maxRuntime: Int?
    public var yearFrom: Int?
    public var yearTo: Int?
    public var page = 1

    public init(genres: [Int] = [], allGenres: Bool = false, sort: Sort = .popular, minVotes: Int = 200, minRating: Double? = 6.5,
                maxRuntime: Int? = nil, yearFrom: Int? = nil, yearTo: Int? = nil, page: Int = 1) {
        self.genres = genres; self.allGenres = allGenres; self.sort = sort; self.minVotes = minVotes; self.minRating = minRating
        self.maxRuntime = maxRuntime; self.yearFrom = yearFrom; self.yearTo = yearTo; self.page = page
    }

    public func params(_ kind: MediaKind) -> [String: String] {
        let dateField = kind == .movie ? "primary_release_date" : "first_air_date"
        var p = ["sort_by": sort == .recent ? "\(dateField).desc" : sort.rawValue, "vote_count.gte": String(minVotes),
                 "include_adult": "false", "page": String(page)]
        if let r = minRating { p["vote_average.gte"] = String(r) }
        if !genres.isEmpty { p["with_genres"] = genres.map(String.init).joined(separator: allGenres ? "," : "|") }
        if let m = maxRuntime { p["with_runtime.lte"] = String(m); p["with_runtime.gte"] = "60" }
        if let y = yearFrom { p["\(dateField).gte"] = "\(y)-01-01" }
        // jamais au-delà d'aujourd'hui : pas de titres annoncés sans date en tête des « récents »
        let today = ISO8601DateFormatter.string(from: Date(), timeZone: .current, formatOptions: [.withFullDate])
        if let y = yearTo { p["\(dateField).lte"] = min("\(y)-12-31", today) } else if sort == .recent { p["\(dateField).lte"] = today }
        return p
    }
}
