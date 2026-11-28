import StrapontinCore
import SwiftUI

/// Rangées personnalisées de l'Accueil, tirées du profil de goûts de « Pour toi » :
/// « Parce que tu as regardé… », « Tes genres », « Avec … », nouveaux épisodes, streaming, pépites, films courts,
/// puis une rangée par genre préféré. Les candidats viennent de TMDb (en cache six heures) ; chaque ouverture de
/// l'Accueil en refait un tirage sans réseau (ordre des rangées, haut de chaque rangée).
@MainActor
final class HomeRowsModel: ObservableObject {
    static let shared = HomeRowsModel()

    @Published private(set) var rows: [HomeRows.Row] = []
    @Published private(set) var loading = false
    /// Tuiles « Parcourir par genre » (films), dans l'ordre des goûts.
    @Published private(set) var genreTiles: [(id: Int, name: String)] = []

    private var raw: [String: HomeRows.Row] = [:]
    private var order: [String] = []
    private var fetchedAt: Date?
    private var drawnAt: Date?
    private var seed = UInt64.random(in: 0...UInt64.max)
    /// Titres déjà sur la page au-dessus (rangée « Pour toi ») : pas répétés dessous.
    var taken: Set<String> = []

    private struct Spec {
        var id: String
        var title: String
        var tier: HomeRows.Row.Tier
        var keepOwned = false
        var minimum: Int? = nil
        var load: @Sendable () async -> [TMDbSearchResult]
    }

    /// À l'ouverture de l'Accueil : les candidats au besoin, sinon un nouveau tirage (pas juste après une visite).
    func appear() async {
        if fetchedAt == nil || Date().timeIntervalSince(fetchedAt!) > 6 * 3600 {
            await fetch()
        } else if Date().timeIntervalSince(drawnAt ?? .distantPast) > ForYouModel.keepPosition {
            seed = UInt64.random(in: 0...UInt64.max)
            assemble()
        }
    }

    private func fetch() async {
        let fy = ForYouModel.shared
        guard !loading, let c = fy.client() else { return }
        loading = true
        defer { loading = false }
        let t0 = ContinuousClock.now
        await fy.ensureGenres()
        await fy.loadStreamedDetails(c)
        seed = UInt64.random(in: 0...UInt64.max)
        let specs = makeSpecs(c)
        order = specs.map(\.id)
        raw = raw.filter { order.contains($0.key) }
        genreTiles = fy.genreList(.movie)
        // chaque rangée s'affiche dès qu'elle arrive
        await withTaskGroup(of: HomeRows.Row.self) { group in
            for s in specs {
                group.addTask {
                    HomeRows.Row(id: s.id, title: s.title, items: await s.load(), tier: s.tier, keepOwned: s.keepOwned, minimum: s.minimum)
                }
            }
            for await row in group {
                raw[row.id] = row
                assemble()
            }
        }
        fetchedAt = Date()
        Perf.log("accueil : \(rows.count) rangées personnalisées", since: t0)
    }

    private func assemble() {
        let fy = ForYouModel.shared
        var exclude = fy.excluded()
        // ce qu'on a fini en streaming compte comme vu
        for r in IPTVStore.shared.streams {
            if let k = r.mediaKey, let t = TitleKey(id: k), Watch.point(t)?.watched == true { exclude.insert(k) }
        }
        var list = order.compactMap { raw[$0] }
        if let s = streamingRow(from: list, exclude: exclude) { list.append(s) }
        withAnimation(.easeOut(duration: 0.25)) {
            rows = HomeRows.assemble(list, exclude: exclude, taken: taken, seed: seed)
        }
        drawnAt = Date()
    }

    /// « Dispo en streaming chez toi » : parmi tous les candidats, ceux que la playlist propose (recherche locale).
    private func streamingRow(from list: [HomeRows.Row], exclude: Set<String>) -> HomeRows.Row? {
        guard IPTVStore.shared.vodLookup.count > 0 else { return nil }
        var seen = Set<String>()
        let pool = list.filter { !$0.keepOwned }.flatMap(\.items)
            + ForYouModel.shared.cards.map { TMDbSearchResult(kind: $0.kind, tmdbId: $0.tmdbId, title: $0.title, year: $0.year, posterPath: $0.posterPath) }
        let found = pool.filter { r in
            let k = HomeRows.key(r)
            guard !exclude.contains(k), seen.insert(k).inserted else { return false }
            return !IPTVVOD.find(r.kind, tmdbId: r.id, titles: [r.title], year: r.year).isEmpty
        }
        return HomeRows.Row(id: "streaming", title: "Dispo en streaming chez toi", items: found, tier: .mixed)
    }

    private func makeSpecs(_ c: TMDbClient) -> [Spec] {
        let fy = ForYouModel.shared
        let profile = fy.currentProfile()
        var specs: [Spec] = []

        // nouveaux épisodes des séries qu'on a ou qu'on suit (dernier épisode diffusé il y a moins d'un mois)
        var series: [TMDbSearchResult] = []
        var seenSeries = Set<Int>()
        for item in LibraryStore.shared.items.sorted(by: { $0.lastPlayed > $1.lastPlayed }) {
            if let m = item.media, m.kind == .tv, seenSeries.insert(m.tmdbId).inserted {
                series.append(TMDbSearchResult(kind: .tv, tmdbId: m.tmdbId, title: m.title, year: m.year, posterPath: m.posterPath))
            }
        }
        for f in TrackerModel.shared.follows.reversed() where f.kind == .tv && seenSeries.insert(f.tmdbId).inserted {
            series.append(TMDbSearchResult(kind: .tv, tmdbId: f.tmdbId, title: f.title, year: f.year, posterPath: f.posterPath))
        }
        if !series.isEmpty {
            let list = Array(series.prefix(40))
            specs.append(Spec(id: "new-episodes", title: "Nouveaux épisodes de tes séries", tier: .top, keepOwned: true, minimum: 1) {
                let cut = ISO8601DateFormatter.string(from: Date().addingTimeInterval(-30 * 86400), timeZone: .current, formatOptions: [.withFullDate])
                let today = ISO8601DateFormatter.string(from: Date(), timeZone: .current, formatOptions: [.withFullDate])
                var found: [(TMDbSearchResult, String)] = []
                await withTaskGroup(of: (TMDbSearchResult, String)?.self) { g in
                    for s in list {
                        g.addTask {
                            guard let a = await c.lastAired(tvId: s.id), a.date >= cut, a.date <= today else { return nil }
                            return (s, a.date)
                        }
                    }
                    for await r in g { if let r { found.append(r) } }
                }
                return found.sorted { $0.1 > $1.1 }.map(\.0)
            })
        }

        // « Parce que tu as regardé … » : les deux titres de départ les plus récents
        let likes = Set(fy.reactions.filter { $0.value.reaction == .like }.keys)
        for s in fy.seedTitles().prefix(2) {
            let key = Media.key(s.kind, s.tmdbId)
            let verb = likes.contains(key) ? "aimé" : (watched(key) ? "regardé" : "dans ta bibliothèque")
            let title = verb == "dans ta bibliothèque" ? "Si tu aimes \(s.title)" : "Parce que tu as \(verb) \(s.title)"
            let kind = s.kind, id = s.tmdbId, name = s.title
            specs.append(Spec(id: "because-\(key)", title: title, tier: .mixed) {
                res((try? await c.recommendations(kind, id: id, because: name)) ?? [])
            })
        }

        // tes genres : les trois dominants, films et séries mêlés
        let topMovie = fy.topGenres(profile, kind: .movie)
        let topTV = fy.topGenres(profile, kind: .tv)
        if !topMovie.isEmpty {
            let names = topMovie.compactMap { fy.genreName($0, kind: .movie) }
            let label = names.count > 1 ? names.dropLast().joined(separator: ", ") + " et " + names.last! : names.joined()
            specs.append(Spec(id: "tastes", title: "Tes genres : \(label)", tier: .mixed) {
                async let m = c.discover(.movie, DiscoverQuery(genres: topMovie, page: 2))
                async let t = c.discover(.tv, DiscoverQuery(genres: topTV))
                let a = res((try? await m) ?? []), b = res((try? await t) ?? [])
                return zip(a, b).flatMap { [$0, $1] } + a.dropFirst(b.count) + b.dropFirst(a.count)
            })
        }

        // avec … : les têtes d'affiche qui reviennent dans ce qu'on regarde
        var casts: [(cast: [CastMember], weight: Double)] = []
        for item in LibraryStore.shared.items {
            guard let cast = item.media?.cast else { continue }
            casts.append((cast, item.allWatched ? 2 : item.inProgress ? 1.5 : 1))
        }
        for (_, m) in fy.streamedTitles() { if let cast = m.cast { casts.append((cast, 1.5)) } }
        for p in HomeRows.frequentPeople(casts).prefix(2) {
            let pid = p.person.id
            specs.append(Spec(id: "person-\(pid)", title: "Avec \(p.person.name)", tier: .mixed) {
                (try? await c.knownFor(personId: pid)) ?? []
            })
        }

        let anyTaste = Array((topMovie.isEmpty ? [18, 35, 53] : topMovie).prefix(4))
        specs.append(Spec(id: "gems", title: "Pépites : très bien notées, moins connues", tier: .mixed) {
            async let p1 = c.discover(.movie, DiscoverQuery(genres: anyTaste, sort: .rated, minVotes: 300, minRating: 7.3))
            async let p2 = c.discover(.movie, DiscoverQuery(genres: anyTaste, sort: .rated, minVotes: 300, minRating: 7.3, page: 2))
            return res(HomeRows.gems(((try? await p1) ?? []) + ((try? await p2) ?? [])))
        })
        specs.append(Spec(id: "short", title: "Courts : moins de 1 h 40", tier: .mixed) {
            res((try? await c.discover(.movie, DiscoverQuery(genres: anyTaste, maxRuntime: 100))) ?? [])
        })

        // rangées par genre, les préférés d'abord (au démarrage : les genres les plus courants)
        let movieGenres = fy.topGenres(profile, kind: .movie, count: 4)
        for g in (movieGenres.isEmpty ? [28, 35, 18, 53] : movieGenres) {
            guard let name = fy.genreName(g, kind: .movie) else { continue }
            specs.append(Spec(id: "genre-movie-\(g)", title: "Films · \(name)", tier: .genre) {
                res((try? await c.discover(.movie, DiscoverQuery(genres: [g]))) ?? [])
            })
        }
        for g in fy.topGenres(profile, kind: .tv, count: 2) {
            guard let name = fy.genreName(g, kind: .tv) else { continue }
            specs.append(Spec(id: "genre-tv-\(g)", title: "Séries · \(name)", tier: .genre) {
                res((try? await c.discover(.tv, DiscoverQuery(genres: [g]))) ?? [])
            })
        }
        return specs
    }

    private func watched(_ key: String) -> Bool {
        if let item = LibraryStore.shared.items.first(where: { $0.media.map { Media.key($0.kind, $0.tmdbId) } == key }) {
            return item.lastPlayed > 0
        }
        return IPTVStore.shared.streams.contains { $0.mediaKey == key }
    }
}

/// Les rangées personnalisées, avec des squelettes tant que les premières ne sont pas arrivées.
struct PersonalRows: View {
    @ObservedObject private var model = HomeRowsModel.shared
    var range: Range<Int>
    var showSkeleton = false

    var body: some View {
        let rows = Array(model.rows.dropFirst(range.lowerBound).prefix(range.count))
        ForEach(rows) { row in TMDbShelf(title: row.title, results: row.items) }
        if showSkeleton, model.loading, model.rows.count < range.upperBound {
            ForEach(0..<max(0, min(2, range.upperBound - model.rows.count)), id: \.self) { _ in SkeletonShelf(title: "Choisis pour toi") }
        }
    }
}

/// « Parcourir par genre » : une tuile par genre, vers la page filtrable.
struct GenreTiles: View {
    @ObservedObject private var model = HomeRowsModel.shared

    var body: some View {
        if !model.genreTiles.isEmpty {
            VStack(alignment: .leading, spacing: 14) {
                Text("Parcourir par genre").font(.system(size: 21, weight: .bold)).padding(.horizontal, Theme.margin)
                ScrollView(.horizontal, showsIndicators: false) {
                    LazyHStack(spacing: 14) {
                        ForEach(model.genreTiles, id: \.id) { g in
                            NavigationLink(value: GenreLink.value(.movie, g.id)) { GenreTile(name: g.name, id: g.id) }
                                .buttonStyle(.plain)
                        }
                    }
                    .padding(.horizontal, Theme.margin)
                }
            }
        }
    }
}

struct GenreTile: View {
    let name: String
    let id: Int
    @State private var hover = false

    var body: some View {
        let hue = Double((id * 37) % 360) / 360
        Text(name).font(.system(size: 16, weight: .bold)).foregroundStyle(.white)
            .lineLimit(2).multilineTextAlignment(.leading)
            .padding(14)
            .frame(width: 170, height: 88, alignment: .bottomLeading)
            .background(LinearGradient(colors: [Color(hue: hue, saturation: 0.55, brightness: 0.55),
                                                Color(hue: hue, saturation: 0.7, brightness: 0.28)],
                                       startPoint: .topLeading, endPoint: .bottomTrailing),
                        in: RoundedRectangle(cornerRadius: 12))
            .overlay(RoundedRectangle(cornerRadius: 12).stroke(.white.opacity(hover ? 0.5 : 0.1), lineWidth: 1.5))
            .scaleEffect(hover ? 1.04 : 1)
            .animation(.easeOut(duration: 0.15), value: hover)
            .onHover { hover = $0 }
    }
}

enum GenreLink {
    static func value(_ kind: MediaKind, _ id: Int) -> String { "genre:\(kind.rawValue):\(id)" }
    static func parse(_ s: String) -> (MediaKind, Int)? {
        let p = s.split(separator: ":")
        guard p.count == 3, p[0] == "genre", let k = MediaKind(rawValue: String(p[1])), let id = Int(p[2]) else { return nil }
        return (k, id)
    }
}

/// Page d'un genre, filtrable : films ou séries, tri, époque, note, disponible en streaming.
struct GenrePage: View {
    @State var kind: MediaKind
    @State var genreId: Int
    @ObservedObject private var fy = ForYouModel.shared
    @ObservedObject private var iptv = IPTVStore.shared
    @State private var sort: DiscoverQuery.Sort = .popular
    @State private var era: Era = .all
    @State private var minRating: Double = 6
    @State private var streamingOnly = false
    @State private var hideOwned = true
    @State private var results: [TMDbSearchResult] = []
    @State private var page = 0
    @State private var loading = false
    @State private var exhausted = false

    enum Era: String, CaseIterable, Identifiable {
        case all = "Toutes les époques", y2020 = "Depuis 2020", y2010 = "Années 2010", y2000 = "Années 2000",
             y1990 = "Années 90", older = "Avant 1990"
        var id: String { rawValue }
        var range: (Int?, Int?) {
            switch self {
            case .all: (nil, nil)
            case .y2020: (2020, nil)
            case .y2010: (2010, 2019)
            case .y2000: (2000, 2009)
            case .y1990: (1990, 1999)
            case .older: (nil, 1989)
            }
        }
    }

    private var queryKey: String { "\(kind.rawValue)|\(genreId)|\(sort.rawValue)|\(era.rawValue)|\(minRating)|\(streamingOnly)|\(hideOwned)" }

    private var genreName: String { fy.genreName(genreId, kind: kind) ?? "Genre" }

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 22) {
                Text("\(kind == .movie ? "Films" : "Séries") · \(genreName)").font(.system(size: 30, weight: .bold))
                    .padding(.horizontal, Theme.margin)
                filters.padding(.horizontal, Theme.margin)
                if results.isEmpty && loading {
                    SkeletonShelf(title: "")
                } else if results.isEmpty {
                    ContentUnavailableView("Rien avec ces filtres", systemImage: "line.3.horizontal.decrease.circle",
                                           description: Text(streamingOnly ? "Aucun titre de ce genre dans ta playlist avec ces filtres. Enlève « Dispo en streaming » ou élargis l'époque." : "Élargis l'époque ou baisse la note minimale."))
                        .padding(.top, 40)
                } else {
                    TMDbShelf(title: "", results: results, grid: true)
                    if !exhausted {
                        HStack {
                            Spacer()
                            Button { Task { await loadMore() } } label: {
                                if loading { ProgressView().controlSize(.small) } else { Text("Plus de titres") }
                            }
                            .disabled(loading)
                            Spacer()
                        }
                    }
                }
            }
            .padding(.top, 96).padding(.bottom, 40)
        }
        .ignoresSafeArea(edges: .top)
        .background(Theme.backdrop)
        .task(id: queryKey) {
            await fy.ensureGenres()
            results = []; page = 0; exhausted = false
            await loadMore()
        }
    }

    private var filters: some View {
        HStack(spacing: 14) {
            HStack(spacing: 14) {
            Picker("", selection: Binding(get: { kind }, set: { switchKind($0) })) {
                Text("Films").tag(MediaKind.movie)
                Text("Séries").tag(MediaKind.tv)
            }
            .pickerStyle(.segmented).fixedSize()
            Picker("Genre", selection: $genreId) {
                ForEach(fy.genreList(kind), id: \.id) { Text($0.name).tag($0.id) }
            }
            .fixedSize()
            Picker("Tri", selection: $sort) {
                Text("Populaires").tag(DiscoverQuery.Sort.popular)
                Text("Mieux notés").tag(DiscoverQuery.Sort.rated)
                Text("Plus récents").tag(DiscoverQuery.Sort.recent)
            }
            .fixedSize()
            Picker("Époque", selection: $era) { ForEach(Era.allCases) { Text($0.rawValue).tag($0) } }.fixedSize()
            Picker("Note", selection: $minRating) {
                Text("Toutes les notes").tag(0.0)
                Text("Note 6 et plus").tag(6.0)
                Text("Note 7 et plus").tag(7.0)
                Text("Note 8 et plus").tag(8.0)
            }
            .fixedSize()
            }
            .labelsHidden()
            if iptv.vodLookup.count > 0 { Toggle("Dispo en streaming", isOn: $streamingOnly).toggleStyle(.checkbox) }
            Toggle("Masquer ce que j'ai déjà ou que j'ai refusé", isOn: $hideOwned).toggleStyle(.checkbox)
        }
        .font(.system(size: 13))
    }

    /// Les genres n'ont pas les mêmes numéros côté films et séries : on garde le même nom quand il existe.
    private func switchKind(_ k: MediaKind) {
        guard k != kind else { return }
        let name = genreName
        let list = fy.genreList(k)
        kind = k
        genreId = list.first { $0.name == name }?.id
            ?? list.first { $0.name.localizedCaseInsensitiveContains(name) || name.localizedCaseInsensitiveContains($0.name) }?.id
            ?? list.first?.id ?? genreId
    }

    private func loadMore() async {
        guard !loading, let c = fy.client() else { return }
        loading = true
        defer { loading = false }
        let key = queryKey
        let (from, to) = era.range
        var added = 0
        let owned = hideOwned ? fy.excluded() : []
        var have = Set(results.map(HomeRows.key))
        // avec « Dispo en streaming », on feuillette plus loin pour trouver assez de titres
        let maxPages = streamingOnly ? 6 : 1
        for _ in 0..<maxPages {
            page += 1
            let q = DiscoverQuery(genres: [genreId], sort: sort, minVotes: sort == .recent ? 30 : (sort == .rated ? 300 : 100),
                                  minRating: minRating > 0 ? minRating : nil, yearFrom: from, yearTo: to, page: page)
            guard let picks = try? await c.discover(kind, q), key == queryKey else { return }
            if picks.isEmpty { exhausted = true; break }
            for p in picks {
                let r = TMDbSearchResult(kind: p.kind, tmdbId: p.tmdbId, title: p.title, year: p.year, posterPath: p.posterPath)
                let k = HomeRows.key(r)
                guard !owned.contains(k), have.insert(k).inserted else { continue }
                if streamingOnly, IPTVVOD.find(r.kind, tmdbId: r.id, titles: [r.title], year: r.year).isEmpty { continue }
                results.append(r)
                added += 1
            }
            if added >= 20 { break }
        }
        if added == 0, streamingOnly { exhausted = true }
    }
}

/// Une proposition TMDb en carte d'affiche.
private func res(_ p: [TMDbPick]) -> [TMDbSearchResult] {
    p.map { TMDbSearchResult(kind: $0.kind, tmdbId: $0.tmdbId, title: $0.title, year: $0.year, posterPath: $0.posterPath) }
}

/// « Titres similaires » en bas d'une fiche : chaque affiche ouvre sa fiche, le retour remonte la chaîne.
struct SimilarShelf: View {
    let kind: MediaKind
    let tmdbId: Int
    @State private var results: [TMDbSearchResult]?

    var body: some View {
        Group {
            if let results {
                if !results.isEmpty { TMDbShelf(title: "Titres similaires", results: results) }
            } else if ForYouModel.shared.client() != nil {
                SkeletonShelf(title: "Titres similaires")
            }
        }
        .task(id: "\(kind.rawValue):\(tmdbId)") {
            guard let c = ForYouModel.shared.client() else { return }
            let k = kind, id = tmdbId
            async let rec = c.recommendations(k, id: id, because: nil)
            async let sim = c.similar(k, id: id)
            let refused = Set(ForYouModel.shared.reactions.filter { $0.value.reaction == .dislike }.keys)
            let merged = SimilarTitles.merge(recommendations: (try? await rec) ?? [], similar: (try? await sim) ?? [],
                                             selfKey: Media.key(k, id), refused: refused)
            if !Task.isCancelled { results = res(merged) }
        }
    }
}
