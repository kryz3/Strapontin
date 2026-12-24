import Foundation

/// Une source de releases : un indexeur Torznab, ou tout autre moyen de chercher et de récupérer des torrents.
public protocol IndexerSource: Sendable {
    var movieCategories: [Int] { get }
    var tvCategories: [Int] { get }
    func search(_ query: String, categories: [Int], limit: Int, offset: Int) async throws -> [TorznabItem]
    func searchMovie(title: String, year: Int?, tmdbId: Int?, imdbId: String?) async throws -> [TorznabItem]
    func searchTV(title: String, otherTitles: [String], season: Int?, episode: Int?,
                  imdbId: String?, tvdbId: Int?) async throws -> [TorznabItem]
    func fetchTorrent(_ item: TorznabItem) async throws -> TorrentPayload
}

extension TorznabClient: IndexerSource {}

/// Réglages d'une source, enregistrés avec l'app (la clé, elle, est dans son propre fichier 0600).
public struct IndexerConfig: Codable, Identifiable, Hashable, Sendable {
    public enum Kind: String, Codable, Sendable {
        /// API Torznab : l'indexeur lui-même, ou Jackett / Prowlarr.
        case torznab
        /// Site public lu dans l'app, d'après sa définition Prowlarr / Jackett (pas de clé).
        case site
    }

    /// Identifiant stable : sert au nom du fichier de clé et à relier un résultat à sa source.
    public var id: String
    public var name: String
    public var kind: Kind
    /// URL complète de l'API Torznab ; pour un site, son adresse (vide = la première de la définition).
    public var endpoint: String
    public var enabled: Bool
    /// Catégories Newznab, séparées par des virgules (vide = 2000 pour les films, 5000 pour les séries).
    public var movieCategories: String
    public var tvCategories: String
    /// Venue de la configuration de build (.env), tant qu'on n'y a pas touché.
    public var fromBuild: Bool
    /// Site : nom de la définition chez Prowlarr (ou adresse du fichier), et son contenu YAML.
    public var definitionId: String?
    public var definition: String?

    /// La source reprise des versions à un seul indexeur : sa clé reste dans « indexer-key ».
    public static let primaryId = "principal"

    public init(id: String = UUID().uuidString, name: String, kind: Kind = .torznab, endpoint: String = "",
                enabled: Bool = true, movieCategories: String = "", tvCategories: String = "", fromBuild: Bool = false) {
        self.id = id; self.name = name; self.kind = kind; self.endpoint = endpoint; self.enabled = enabled
        self.movieCategories = movieCategories; self.tvCategories = tvCategories; self.fromBuild = fromBuild
    }

    /// Réglages des versions à un seul indexeur → première source de la liste. Rien de réglé = liste vide.
    public static func migrate(endpoint: String?, movieCategories: String?, tvCategories: String?,
                               fromBuild: Bool, hasKey: Bool) -> [IndexerConfig] {
        let e = (endpoint ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        guard !e.isEmpty || hasKey else { return [] }
        return [IndexerConfig(id: primaryId, name: URL(string: e)?.host ?? "Indexeur", endpoint: e,
                              movieCategories: movieCategories ?? "", tvCategories: tvCategories ?? "",
                              fromBuild: fromBuild)]
    }

    public static func categories(_ s: String) -> [Int] {
        s.split(whereSeparator: { $0 == "," || $0 == " " }).compactMap { Int($0) }
    }
}

/// Plusieurs sources interrogées ensemble, dans l'ordre de priorité. Une source en panne ne fait jamais échouer
/// la recherche : on garde ce que les autres ont trouvé (c'est ce qui fait d'elles des sources de secours), et
/// l'erreur n'est levée que si toutes ont échoué. Les doublons (même empreinte, ou même nom de release) sont
/// gardés une fois, chez la source la plus prioritaire.
public actor IndexerPool {
    public struct Entry: Sendable {
        public var id: String
        public var name: String
        public var source: any IndexerSource
        public init(id: String, name: String, source: any IndexerSource) { self.id = id; self.name = name; self.source = source }
    }

    public let entries: [Entry]
    /// Sources en échec lors de la dernière recherche : nom → message.
    public private(set) var failures: [(name: String, message: String)] = []
    /// Les mêmes, par identifiant de source, avec l'erreur (pour réagir : définition à mettre à jour, case à cocher…).
    public private(set) var failedSources: [(id: String, error: Error)] = []

    /// Santé des sources d'une recherche à l'autre (mises de côté) ; nil = chaque recherche interroge tout.
    public let health: SourceHealth?

    public init(_ entries: [Entry], health: SourceHealth? = nil) {
        self.entries = entries; names = entries.map(\.name); self.health = health
    }

    public var isEmpty: Bool { entries.isEmpty }
    public nonisolated let names: [String]

    /// Recherche libre (`query` vide = derniers ajouts). `kind` nil = films et séries.
    public func search(_ query: String, kind: MediaKind?, limit: Int = 100) async throws -> [TorznabItem] {
        try await gather { s in
            let cats = kind == .movie ? s.movieCategories : kind == .tv ? s.tvCategories : s.movieCategories + s.tvCategories
            return try await s.search(query, categories: cats, limit: limit, offset: 0)
        }
    }

    /// `otherTitles` : le titre français d'un film étranger, etc. Les sites qui nomment leurs releases dans leur langue
    /// ne trouvent rien avec le seul titre original.
    public func searchMovie(title: String, otherTitles: [String] = [], year: Int?, tmdbId: Int?, imdbId: String?) async throws -> [TorznabItem] {
        var seen = Set([title.lowercased()])
        let others = otherTitles.filter { !$0.isEmpty && seen.insert($0.lowercased()).inserted }
        return try await gather { s in
            var all = try await s.searchMovie(title: title, year: year, tmdbId: tmdbId, imdbId: imdbId)
            var ids = Set(all.map(\.id))
            for t in others {
                guard let more = try? await s.searchMovie(title: t, year: year, tmdbId: nil, imdbId: nil) else { continue }
                for it in more where ids.insert(it.id).inserted { all.append(it) }
            }
            return all
        }
    }

    public func searchTV(title: String, otherTitles: [String] = [], season: Int?, episode: Int?,
                         imdbId: String?, tvdbId: Int? = nil) async throws -> [TorznabItem] {
        try await gather {
            try await $0.searchTV(title: title, otherTitles: otherTitles, season: season, episode: episode,
                                  imdbId: imdbId, tvdbId: tvdbId)
        }
    }

    /// Le .torrent (ou le magnet) chez la source qui a donné ce résultat.
    public func fetchTorrent(_ item: TorznabItem) async throws -> TorrentPayload {
        guard let e = entries.first(where: { $0.id == item.sourceId }) ?? entries.first else { throw TorznabError.noKey }
        return try await e.source.fetchTorrent(item)
    }

    /// Au-delà, une source est laissée de côté pour cette recherche (les autres ne l'attendent pas indéfiniment).
    public var timeout: TimeInterval = 25

    public struct NoAnswer: LocalizedError {
        public var errorDescription: String? { "aucune réponse" }
    }
    /// Aucune source n'a répondu : la raison de chacune, une par ligne.
    public struct AllSourcesFailed: LocalizedError {
        public var failures: [(name: String, message: String)]
        public var errorDescription: String? {
            "Aucune source n'a répondu :\n" + failures.map { "• \($0.name) : \($0.message)" }.joined(separator: "\n")
        }
    }

    public struct SourceTimeout: LocalizedError {
        public var errorDescription: String? { "pas de réponse à temps" }
    }

    static func withTimeout<T: Sendable>(_ seconds: TimeInterval, _ op: @escaping @Sendable () async throws -> T) async throws -> T {
        try await withThrowingTaskGroup(of: T.self) { g in
            g.addTask { try await op() }
            g.addTask {
                try await Task.sleep(nanoseconds: UInt64(seconds * 1_000_000_000))
                throw SourceTimeout()
            }
            defer { g.cancelAll() }
            guard let first = try await g.next() else { throw SourceTimeout() }
            return first
        }
    }

    /// Ce que chaque source a répondu à la dernière recherche (« Site : 12 », « Site : échec (…) »), pour le journal.
    public private(set) var report: [String] = []

    /// Mise de côté : la source n'est pas interrogée, et on dit jusqu'à quand.
    public struct Sidelined: LocalizedError {
        public var until: Date, reason: String
        public var errorDescription: String? {
            let f = DateFormatter(); f.locale = Locale(identifier: "fr_FR"); f.dateFormat = "HH:mm"
            return "mise de côté jusqu'à \(f.string(from: until)) après 3 échecs (\(reason))"
        }
    }

    private func gather(_ op: @escaping @Sendable (any IndexerSource) async throws -> [TorznabItem]) async throws -> [TorznabItem] {
        guard !entries.isEmpty else { throw TorznabError.noKey }
        // les sources mises de côté ne sont pas attendues (sauf si toutes le sont : mieux vaut essayer que rien)
        var paused: [Int: Sidelined] = [:]
        if let health {
            for (i, e) in entries.enumerated() {
                if let u = await health.sidelinedUntil(e.id) {
                    paused[i] = Sidelined(until: u, reason: await health.state(e.id).lastError ?? "")
                }
            }
            if paused.count == entries.count { paused = [:] }
        }
        let limit = timeout
        let (outcomes, durations): ([Result<[TorznabItem], Error>], [TimeInterval]) = await withTaskGroup(of: (Int, Result<[TorznabItem], Error>, TimeInterval).self) { group in
            for (i, e) in entries.enumerated() where paused[i] == nil {
                group.addTask {
                    let t0 = Date()
                    do { return (i, .success(try await Self.withTimeout(limit) { try await op(e.source) }), Date().timeIntervalSince(t0)) }
                    catch { return (i, .failure(error), Date().timeIntervalSince(t0)) }
                }
            }
            var out = [Result<[TorznabItem], Error>?](repeating: nil, count: entries.count)
            var times = [TimeInterval](repeating: -1, count: entries.count)
            for await (i, r, t) in group { out[i] = r; times[i] = t }
            for (i, p) in paused { out[i] = .failure(p) }
            // une source sans réponse est dite comme telle, jamais confondue avec la suivante
            return (out.map { $0 ?? .failure(NoAnswer()) }, times)
        }
        var lists: [[TorznabItem]] = []
        var failed: [(name: String, message: String)] = []
        var failedIds: [(id: String, error: Error)] = []
        var lines: [String] = []
        var firstError: Error?
        for (n, (e, r)) in zip(entries, outcomes).enumerated() {
            let dt = n < durations.count ? String(format: " en %.1f s", durations[n]) : ""
            switch r {
            case .success(let items):
                await health?.succeeded(e.id)
                lists.append(items.map { var it = $0; it.sourceId = e.id; return it })
                lines.append("\(e.name) : \(items.count)\(dt)")
            case .failure(let err):
                // une case « Je suis humain » à cocher n'est pas une panne : c'est à toi de jouer
                if let health, !(err is Sidelined), !Self.waitsForUser(err) {
                    await health.failed(e.id, reason: Self.shortReason(err))
                }
                failed.append((e.name, err.localizedDescription))
                failedIds.append((e.id, err))
                lines.append("\(e.name) : échec (\(err.localizedDescription))\(dt)")
                firstError = firstError ?? err
            }
        }
        failures = failed
        failedSources = failedIds
        report = lines
        // toutes en panne : chacune dit pourquoi (pas seulement la première)
        if lists.isEmpty, let firstError { throw failed.count > 1 ? AllSourcesFailed(failures: failed) : firstError }
        return Self.merge(lists)
    }

    static func waitsForUser(_ e: Error) -> Bool {
        if case .needsHuman = e as? SiteIndexerError { return true }
        if case .allAddressesFailed(let first, _, _) = e as? SiteIndexerError, case .needsHuman = first { return true }
        return false
    }

    /// La raison, courte (pour « mise de côté après 3 échecs (…) »).
    static func shortReason(_ e: Error) -> String {
        let m = e.localizedDescription
        var first = m.split(separator: "\n").first.map(String.init) ?? m
        // « hôte ne répond pas : cause, précisions » → « hôte ne répond pas : cause »
        let parts = first.components(separatedBy: " : ")
        if parts.count > 2 { first = parts.prefix(2).joined(separator: " : ") }
        if let comma = first.range(of: ", ", range: (first.range(of: " : ")?.upperBound ?? first.startIndex)..<first.endIndex) {
            first = String(first[..<comma.lowerBound])
        }
        if first.hasSuffix(".") { first.removeLast() }
        return first.count > 120 ? String(first.prefix(117)) + "…" : first
    }

    /// Réunit les listes dans l'ordre de priorité, sans doublon.
    public static func merge(_ lists: [[TorznabItem]]) -> [TorznabItem] {
        var seen = Set<String>(), out: [TorznabItem] = []
        for list in lists {
            for it in list {
                let keys = [it.infoHash.map { "h:" + $0.lowercased() }, "n:" + it.releaseName.lowercased()].compactMap { $0 }
                if keys.contains(where: seen.contains) { continue }
                seen.formUnion(keys)
                out.append(it)
            }
        }
        return out
    }
}
