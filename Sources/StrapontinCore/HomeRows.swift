import Foundation

/// Générateur pseudo-aléatoire à graine (SplitMix64) : le même tirage pour une même graine, testable.
public struct SeededRandom: RandomNumberGenerator, Sendable {
    private var state: UInt64
    public init(seed: UInt64) { state = seed &+ 0x9E37_79B9_7F4A_7C15 }
    public mutating func next() -> UInt64 {
        state &+= 0x9E37_79B9_7F4A_7C15
        var z = state
        z = (z ^ (z >> 30)) &* 0xBF58_476D_1CE4_E5B9
        z = (z ^ (z >> 27)) &* 0x94D0_49BB_1331_11EB
        return z ^ (z >> 31)
    }
}

/// Rangées personnalisées de l'Accueil : assemblage pur (dédoublonnage, exclusions, ordre qui varie), testable.
public enum HomeRows {
    public struct Row: Identifiable, Hashable, Sendable {
        /// Place dans l'Accueil : 0 = toujours en tête dans l'ordre donné, 1 = mélangées à chaque ouverture,
        /// 2 = rangées par genre, à la suite, dans l'ordre des goûts.
        public enum Tier: Int, Sendable, Comparable {
            case top = 0, mixed = 1, genre = 2
            public static func < (a: Self, b: Self) -> Bool { a.rawValue < b.rawValue }
        }
        public var id: String
        public var title: String
        public var items: [TMDbSearchResult]
        public var tier: Tier
        /// Ne pas retirer ce qu'on possède ou suit déjà (« Nouveaux épisodes de tes séries »).
        public var keepOwned: Bool
        /// Nombre minimal de titres pour garder la rangée (nil = celui de l'assemblage).
        public var minimum: Int?
        public init(id: String, title: String, items: [TMDbSearchResult], tier: Tier, keepOwned: Bool = false, minimum: Int? = nil) {
            self.id = id; self.title = title; self.items = items; self.tier = tier; self.keepOwned = keepOwned; self.minimum = minimum
        }
    }

    public static func key(_ r: TMDbSearchResult) -> String { Media.key(r.kind, r.id) }

    /// - rows : rangées candidates, dans l'ordre souhaité à l'intérieur de chaque niveau.
    /// - exclude : déjà vu, déjà là, refusé (clés « movie:ID »).
    /// - taken : titres déjà montrés plus haut sur la page (la rangée « Pour toi »), à ne pas répéter.
    /// - seed : change à chaque ouverture ; l'ordre des rangées mélangées et le haut de chaque rangée en dépendent.
    public static func assemble(_ rows: [Row], exclude: Set<String>, taken: Set<String> = [], seed: UInt64,
                                minItems: Int = 6, maxItems: Int = 20, jitter: Int = 5) -> [Row] {
        var rng = SeededRandom(seed: seed)
        let top = rows.filter { $0.tier == .top }
        var mixed = rows.filter { $0.tier == .mixed }
        mixed.shuffle(using: &rng)
        let genre = rows.filter { $0.tier == .genre }
        var seen = taken
        var out: [Row] = []
        for row in top + mixed + genre {
            var items: [TMDbSearchResult] = []
            var keys = Set<String>()
            for r in row.items {
                let k = key(r)
                guard keys.insert(k).inserted, !seen.contains(k), row.keepOwned || !exclude.contains(k) else { continue }
                items.append(r)
            }
            guard items.count >= (row.minimum ?? minItems) else { continue }
            items = shuffleNear(Array(items.prefix(maxItems + jitter)), jitter: jitter, rng: &rng)
            items = Array(items.prefix(maxItems))
            seen.formUnion(items.map(key))
            var r = row
            r.items = items
            out.append(r)
        }
        return out
    }

    /// Mélange léger : chaque élément peut avancer ou reculer d'environ `jitter` places, le haut reste le haut.
    public static func shuffleNear<T>(_ items: [T], jitter: Int, rng: inout SeededRandom) -> [T] {
        guard jitter > 0 else { return items }
        return items.enumerated()
            .map { (Double($0.offset) + Double.random(in: 0..<Double(jitter), using: &rng), $0.element) }
            .sorted { $0.0 < $1.0 }
            .map(\.1)
    }

    /// Pépites : bien notées et peu connues. On garde la moitié la moins populaire, la mieux notée d'abord.
    public static func gems(_ picks: [TMDbPick], minVote: Double = 7.3, minVotes: Int = 300) -> [TMDbPick] {
        let good = picks.filter { $0.vote >= minVote && $0.voteCount >= minVotes }
        guard !good.isEmpty else { return [] }
        let pops = good.map(\.popularity).sorted()
        let median = pops[(pops.count - 1) / 2]
        return good.filter { $0.popularity <= median }.sorted { $0.vote > $1.vote }
    }

    /// Les personnes qui reviennent le plus dans ce qu'on regarde (têtes d'affiche seulement) ; au moins deux titres.
    public static func frequentPeople(_ casts: [(cast: [CastMember], weight: Double)], top billing: Int = 4,
                                      minTitles: Int = 2) -> [(person: CastMember, score: Double)] {
        var score: [Int: Double] = [:]
        var count: [Int: Int] = [:]
        var who: [Int: CastMember] = [:]
        for (cast, w) in casts {
            for c in cast.prefix(billing) {
                score[c.id, default: 0] += w
                count[c.id, default: 0] += 1
                who[c.id] = who[c.id] ?? c
            }
        }
        return score.filter { (count[$0.key] ?? 0) >= minTitles }
            .sorted { $0.value != $1.value ? $0.value > $1.value : $0.key < $1.key }
            .compactMap { e in who[e.key].map { ($0, e.value) } }
    }
}

/// Nouveau tirage du fil « Pour toi » : le classement reste, mais chaque ouverture mélange un peu le haut du fil
/// et repousse à la fin ce qu'on a vu passer récemment.
public enum FeedDraw {
    public static func order<T>(_ ranked: [T], id: (T) -> String, recent: Set<String>, seed: UInt64, jitter: Int = 6) -> [T] {
        var rng = SeededRandom(seed: seed)
        let fresh = ranked.filter { !recent.contains(id($0)) }
        let old = ranked.filter { recent.contains(id($0)) }
        return HomeRows.shuffleNear(fresh, jitter: jitter, rng: &rng) + HomeRows.shuffleNear(old, jitter: jitter, rng: &rng)
    }
}

/// « Titres similaires » d'une fiche : recommandations d'abord, puis titres similaires bien notés ; sans doublon,
/// sans le titre lui-même ni ce qu'on a refusé.
public enum SimilarTitles {
    public static func merge(recommendations: [TMDbPick], similar: [TMDbPick], selfKey: String, refused: Set<String>,
                             limit: Int = 24) -> [TMDbPick] {
        var seen: Set<String> = [selfKey]
        var out: [TMDbPick] = []
        let goodSimilar = similar.filter { $0.voteCount >= 50 && $0.vote >= 6 }
        for p in recommendations + goodSimilar where !refused.contains(p.id) && p.posterPath != nil {
            if seen.insert(p.id).inserted { out.append(p) }
            if out.count == limit { break }
        }
        return out
    }
}
