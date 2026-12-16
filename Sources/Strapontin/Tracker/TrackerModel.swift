import Foundation
import StrapontinCore

/// L'indexeur Torznab dans Strapontin : recherche, envoi au moteur de téléchargement et suivi automatique des films / séries.
@MainActor
final class TrackerModel: ObservableObject {
    static let shared = TrackerModel()

    /// Les sources, dans l'ordre de priorité : toutes sont interrogées, la première l'emporte sur un doublon,
    /// les suivantes servent de secours quand elle est en panne ou n'a rien.
    @Published var indexers: [IndexerConfig] {
        didSet {
            if let data = try? JSONEncoder().encode(indexers) { d.set(data, forKey: "indexers") }
            pool = nil
        }
    }
    /// Clés API, par source (chacune dans son fichier 0600).
    @Published private(set) var keys: [String: String] = [:]
    @Published var autoEnabled: Bool { didSet { d.set(autoEnabled, forKey: "trackerAuto"); restartLoop() } }
    @Published var checkMinutes: Int { didSet { d.set(checkMinutes, forKey: "trackerMinutes"); restartLoop() } }
    @Published var prefs: GrabPreferences { didSet { saveState() } }
    @Published private(set) var follows: [Follow] = []
    @Published private(set) var history: [GrabRecord] = []

    @Published var results: [TorznabItem] = []
    @Published var searching = false
    @Published var error: String?
    /// Erreur du suivi automatique (vérification des sorties, rattrapage d'un titre suivi), séparée de celles d'une
    /// recherche ou d'un téléchargement fait à la main ; dit quel titre est concerné.
    @Published var autoError: String?
    @Published var lastCheck: Date?
    @Published var log: [String] = []

    let d = UserDefaults.standard
    var pool: IndexerPool?

    // MARK: fiabilité des sources (voir TrackerModel+Access)
    /// Santé des sources d'une recherche à l'autre : 3 échecs → mise de côté, puis revérifiée.
    let health = SourceHealth()
    /// Sources mises de côté : identifiant → (retour prévu, dernière erreur).
    @Published var sidelined: [String: (until: Date, reason: String)] = [:]
    /// Bonnes nouvelles à montrer un moment (« 1337x répond de nouveau », « définition mise à jour »).
    @Published var notices: [String] = []
    /// Ce qu'on sait de l'accès à chaque hôte : passé par le navigateur intégré, joint par le DNS de secours.
    @Published var browserHosts: Set<String> = []
    @Published var dnsHosts: [String: String] = [:]
    /// FlareSolverr (facultatif) : son adresse, et ce qui ne va pas s'il ne répond pas.
    @Published var flareSolverrAddress: String {
        didSet { d.set(flareSolverrAddress, forKey: "flareSolverr"); configureAccess() }
    }
    @Published var flareSolverrProblem: String?
    /// Définition mise à jour toute seule : identifiant de source → ce qui a changé.
    @Published var definitionNotes: [String: String] = [:]
    /// Source Torznab dont le site semble avoir déménagé : identifiant → nouvel hôte proposé.
    @Published var torznabMoves: [String: String] = [:]
    var definitionChecks: [String: Date] = [:]
    var recheckLoop: Task<Void, Never>?
    private var incompleteChecked = false
    private var loop: Task<Void, Never>?
    private let stateURL: URL

    /// Clé API : un fichier en 0600 dans Application Support (pas le trousseau, voir SecretFile).
    static var keyURL: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Strapontin/indexer-key")
    }

    /// Fichier de clé d'une source ; celle reprise de l'indexeur unique garde « indexer-key ».
    static func keyURL(for id: String) -> URL {
        id == IndexerConfig.primaryId ? keyURL
            : keyURL.deletingLastPathComponent().appendingPathComponent("indexer-\(id)-key")
    }

    /// Versions d'avant l'indexeur générique : un seul indexeur, clé dans « Strapontin/<nom>-key ». Elle est recopiée
    /// (l'ancien fichier reste, pour une ancienne version de l'app) ; l'adresse de l'API est à saisir une fois.
    private static func migrateLegacyKey() {
        guard SecretFile.read(keyURL) == nil else { return }
        let dir = keyURL.deletingLastPathComponent()
        let legacy = (try? FileManager.default.contentsOfDirectory(atPath: dir.path))?
            .filter { $0.hasSuffix("-key") && $0 != keyURL.lastPathComponent }.sorted() ?? []
        if legacy.count == 1, let k = SecretFile.read(dir.appendingPathComponent(legacy[0])), !k.isEmpty {
            SecretFile.write(k, to: keyURL)
        }
    }

    /// Indexeur fourni à la compilation (.env de celui qui compile, jamais en CI : voir scripts/bundle.sh) ou, pendant
    /// le développement, par les variables d'environnement INDEXER_URL / INDEXER_API_KEY. Il ne remplit que des
    /// réglages vides, puis il est recopié dans les réglages : une mise à jour compilée sans .env le garde.
    private static func adoptBuiltInIndexer() {
        func value(_ plist: String, _ env: String) -> String? {
            let v = (Bundle.main.object(forInfoDictionaryKey: plist) as? String) ?? ProcessInfo.processInfo.environment[env]
            let t = v?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            return t.isEmpty ? nil : t
        }
        let d = UserDefaults.standard
        if (d.string(forKey: "indexerURL") ?? "").isEmpty, let url = value("StrapontinIndexerURL", "INDEXER_URL") {
            let path = value("StrapontinIndexerPath", "INDEXER_API_PATH") ?? ""
            d.set(Self.join(url, path), forKey: "indexerURL")
            d.set(true, forKey: "indexerFromBuild")
        }
        if SecretFile.read(keyURL) == nil, let key = value("StrapontinIndexerKey", "INDEXER_API_KEY") {
            SecretFile.write(key, to: keyURL)
            d.set(true, forKey: "indexerFromBuild")
        }
    }

    /// Adresse de base + chemin de l'API (« https://x » + « /api » ; un chemin vide garde l'adresse telle quelle).
    static func join(_ base: String, _ path: String) -> String {
        var b = base
        while b.hasSuffix("/") { b.removeLast() }
        let p = path.trimmingCharacters(in: .whitespaces)
        return p.isEmpty ? b : b + (p.hasPrefix("/") ? p : "/" + p)
    }

    private init() {
        Self.migrateLegacyKey()
        Self.adoptBuiltInIndexer()
        // Versions à un seul indexeur : ses réglages deviennent la première source (les anciennes clés restent,
        // pour une ancienne version de l'app). Rien n'est écrit ici : pas de didSet dans init.
        let list: [IndexerConfig]
        if let data = d.data(forKey: "indexers"), let saved = try? JSONDecoder().decode([IndexerConfig].self, from: data) {
            list = saved
        } else {
            list = IndexerConfig.migrate(endpoint: d.string(forKey: "indexerURL"),
                                             movieCategories: d.string(forKey: "indexerMovieCategories"),
                                             tvCategories: d.string(forKey: "indexerTVCategories"),
                                             fromBuild: d.bool(forKey: "indexerFromBuild"),
                                             hasKey: SecretFile.read(Self.keyURL) != nil)
        }
        indexers = list
        var k: [String: String] = [:]
        for ix in list { k[ix.id] = SecretFile.read(Self.keyURL(for: ix.id)) }
        // STRAPONTIN_INDEXER_KEY : essais dans une copie isolée de l'app, sans recopier la clé
        if let e = ProcessInfo.processInfo.environment["STRAPONTIN_INDEXER_KEY"], !e.isEmpty, let first = list.first {
            k[first.id] = e
        }
        keys = k
        autoEnabled = d.object(forKey: "trackerAuto") == nil ? true : d.bool(forKey: "trackerAuto")
        checkMinutes = d.object(forKey: "trackerMinutes") as? Int ?? 15
        prefs = GrabPreferences()
        let dir = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Strapontin", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        stateURL = dir.appendingPathComponent("tracker.json")
        flareSolverrAddress = d.string(forKey: "flareSolverr") ?? ""
        loadState()
        configureAccess()
        startReliability()
    }

    /// Une source prête : active, avec une adresse et une clé (un site : avec sa définition).
    func isReady(_ ix: IndexerConfig) -> Bool {
        guard ix.enabled else { return false }
        switch ix.kind {
        case .torznab:
            return !ix.endpoint.trimmingCharacters(in: .whitespaces).isEmpty
                && !(keys[ix.id] ?? "").trimmingCharacters(in: .whitespaces).isEmpty
        case .site:
            return siteDefinition(ix) != nil
        }
    }

    func siteDefinition(_ ix: IndexerConfig) -> SiteDefinition? {
        ix.definition.flatMap { try? SiteDefinition(yaml: $0) }
    }

    var configured: Bool { indexers.contains(where: isReady) || EssaiHarness.fakeTracker != nil }

    func key(for id: String) -> String { keys[id] ?? "" }

    func setKey(_ value: String, for id: String) {
        let k = value.trimmingCharacters(in: .whitespacesAndNewlines)
        let url = Self.keyURL(for: id)
        if k.isEmpty { try? FileManager.default.removeItem(at: url) } else { SecretFile.write(k, to: url) }
        keys[id] = k.isEmpty ? nil : k
        if let i = indexers.firstIndex(where: { $0.id == id }), indexers[i].fromBuild { indexers[i].fromBuild = false }
        pool = nil
    }

    func addIndexer(_ kind: IndexerConfig.Kind = .torznab) {
        indexers.append(IndexerConfig(name: kind == .site ? "Site \(indexers.count + 1)" : "Source \(indexers.count + 1)", kind: kind))
    }

    /// Télécharge la définition d'un site (nom Prowlarr ou adresse du fichier) et la garde avec la source.
    func loadDefinition(_ idOrURL: String, for id: String) async throws -> SiteDefinition {
        let (yaml, def) = try await SiteDefinition.fetch(idOrURL)
        guard let i = indexers.firstIndex(where: { $0.id == id }) else { return def }
        // nom par défaut, ou celui de la définition d'avant : il prend le nom du nouveau site
        let old = siteDefinition(indexers[i])?.name
        indexers[i].definitionId = idOrURL.trimmingCharacters(in: .whitespacesAndNewlines)
        indexers[i].definition = yaml
        if indexers[i].name.hasPrefix("Site ") || indexers[i].name.isEmpty || indexers[i].name == old { indexers[i].name = def.name }
        return def
    }

    /// Liste des sites publics (Prowlarr), chargée à l'ouverture du choix et gardée une semaine.
    @Published private(set) var catalog: [SiteCatalog.Entry] = []
    @Published private(set) var catalogProgress: Double?
    @Published private(set) var catalogError: String?

    private var catalogFile: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Strapontin/site-catalog.json")
    }

    func loadCatalog(force: Bool = false) async {
        if catalog.isEmpty, let d = try? Data(contentsOf: catalogFile), let l = try? JSONDecoder().decode([SiteCatalog.Entry].self, from: d) {
            catalog = SiteCatalog.sort(l, preferredLanguage: "fr")
        }
        let age = (try? catalogFile.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate).map { -$0.timeIntervalSinceNow } ?? .infinity
        guard force || catalog.isEmpty || age > 7 * 86400, catalogProgress == nil else { return }
        catalogProgress = 0
        catalogError = nil
        do {
            let l = try await SiteCatalog.load(preferredLanguage: "fr") { p in
                Task { @MainActor in if TrackerModel.shared.catalogProgress != nil { TrackerModel.shared.catalogProgress = p } }
            }
            catalog = l
            try? FileManager.default.createDirectory(at: catalogFile.deletingLastPathComponent(), withIntermediateDirectories: true)
            try? JSONEncoder().encode(l).write(to: catalogFile)
        } catch {
            if catalog.isEmpty { catalogError = "Liste indisponible : \(NetworkReason.message(error))" }
        }
        catalogProgress = nil
        screenCatalog()
    }

    /// Sites de la liste que le moteur ne sait pas lire (Cloudflare, méthode non gérée…) : marqués dans la liste,
    /// non ajoutables pendant un mois (un site peut retirer sa protection).
    struct Unsupported: Codable {
        var reason: String
        var date: Date
        /// Durée de la mise à l'écart, en jours (défaut 30 ; moins pour un site qui ne répond pas ou a changé de page).
        var days: Double?
        var expired: Bool { -date.timeIntervalSinceNow > (days ?? 30) * 86400 }
    }
    @Published private(set) var unsupportedSites: [String: Unsupported] = {
        guard let data = UserDefaults.standard.data(forKey: "siteUnsupported"),
              let all = try? JSONDecoder().decode([String: Unsupported].self, from: data) else { return [:] }
        return all.filter { !$0.value.expired }
    }() {
        didSet { if let data = try? JSONEncoder().encode(unsupportedSites) { d.set(data, forKey: "siteUnsupported") } }
    }

    func unsupportedReason(_ definitionId: String) -> String? { unsupportedSites[definitionId]?.reason }

    /// Oublie les mises à l'écart dont la raison correspond (elles seront revérifiées).
    func forgetUnsupported(where match: (String) -> Bool) {
        unsupportedSites = unsupportedSites.filter { !match($0.value.reason) }
    }

    /// Sites de la liste vérifiés par une vraie recherche (date) : seuls ceux-là sont proposés à l'ajout.
    @Published private(set) var verifiedSites: [String: Date] = {
        guard let data = UserDefaults.standard.data(forKey: "siteVerified"),
              let all = try? JSONDecoder().decode([String: Date].self, from: data) else { return [:] }
        return all.filter { -$0.value.timeIntervalSinceNow < 7 * 86400 }
    }() {
        didSet { if let data = try? JSONEncoder().encode(verifiedSites) { d.set(data, forKey: "siteVerified") } }
    }
    /// Vérification des sites de la liste en cours : faits / total.
    @Published private(set) var screening: (done: Int, total: Int)?
    private var screenTask: Task<Void, Never>?

    func isVerified(_ id: String) -> Bool { verifiedSites[id] != nil }

    /// Ce qu'un site de la liste a donné à la vérification.
    enum Screen: Sendable { case works, unsupported(String, days: Double), unknown }

    /// Vérifie en fond chaque site public de la liste (définition, puis une vraie recherche), une fois par semaine :
    /// la liste ne propose que ceux qui marchent ; les autres sont mis à l'écart avec leur raison.
    func screenCatalog() {
        guard screenTask == nil else { return }
        let todo = catalog.filter { $0.isPublic && verifiedSites[$0.id] == nil && unsupportedSites[$0.id] == nil }
        guard !todo.isEmpty else { return }
        screening = (0, todo.count)
        screenTask = Task { [weak self] in
            await withTaskGroup(of: (String, Screen).self) { group in
                var next = 0
                func add() {
                    guard next < todo.count else { return }
                    let e = todo[next]; next += 1
                    group.addTask { (e.id, await Self.screen(e.id)) }
                }
                for _ in 0..<6 { add() }
                for await (id, r) in group {
                    guard let self else { return }
                    switch r {
                    case .works: self.verifiedSites[id] = Date()
                    case .unsupported(let why, let days): self.unsupportedSites[id] = Unsupported(reason: why, date: Date(), days: days)
                    case .unknown: break
                    }
                    if let s = self.screening { self.screening = (s.done + 1, s.total) }
                    add()
                }
            }
            self?.screening = nil
            self?.screenTask = nil
        }
    }

    /// Un site : sa définition se lit-elle, et une recherche (« Dune », sinon les derniers ajouts) donne-t-elle des résultats ?
    nonisolated static func screen(_ id: String) async -> Screen {
        let def: SiteDefinition
        do { def = try await SiteDefinition.fetch(id).definition } catch {
            if error is SiteDefinition.DefinitionUnreadable { return .unsupported(NetworkReason.message(error), days: 30) }
            return .unknown   // GitHub injoignable : on réessaiera
        }
        if let r = def.unsupportedReason { return .unsupported("Ce site \(r).", days: 30) }
        let s = SiteIndexer(definition: def, address: "")
        do {
            let found = try await withThrowingTaskGroup(of: Int.self) { g -> Int in
                g.addTask {
                    let n = try await s.search(trialTitle, categories: [], limit: 100, offset: 0).count
                    return n > 0 ? n : try await s.search("", categories: [], limit: 100, offset: 0).count
                }
                g.addTask { try await Task.sleep(nanoseconds: 40_000_000_000); throw SiteIndexerError.unreachable(id, reason: "pas de réponse à temps") }
                let n = try await g.next() ?? 0
                g.cancelAll()
                return n
            }
            return found > 0 ? .works : .unsupported("Aucun résultat lisible sur ce site.", days: 7)
        } catch let e as SiteIndexerError {
            // définitif (Cloudflare…) : un mois ; ne répond pas ou page changée : on revérifie dans quelques jours
            return .unsupported(e.localizedDescription, days: e.isPermanent ? 30 : 3)
        } catch {
            return .unsupported(NetworkReason.message(error), days: 3)
        }
    }

    /// Branche un site de la liste : définition chargée, puis une vraie recherche. Un site que Strapontin ne pourra
    /// jamais lire (Cloudflare, méthode non gérée, définition illisible) n'est pas ajouté ; une panne passagère, si.
    /// Renvoie ce qu'il faut dire sur la ligne du site.
    func addSite(_ e: SiteCatalog.Entry) async -> String {
        var ix = IndexerConfig(name: e.name, kind: .site)
        ix.enabled = true
        indexers.append(ix)
        let def: SiteDefinition
        do { def = try await loadDefinition(e.id, for: ix.id) } catch {
            removeIndexer(ix.id)
            if error is SiteDefinition.DefinitionUnreadable { unsupportedSites[e.id] = Unsupported(reason: NetworkReason.message(error), date: Date()) }
            return "Non ajouté : " + NetworkReason.message(error)
        }
        if let r = def.unsupportedReason {
            removeIndexer(ix.id)
            unsupportedSites[e.id] = Unsupported(reason: "Ce site \(r).", date: Date())
            return "Non ajouté : ce site \(r)."
        }
        ix = indexers.first { $0.id == ix.id } ?? ix
        let t = await trial(ix)
        if t.ok { verifiedSites[e.id] = Date(); return t.message }
        if t.permanent {
            removeIndexer(ix.id)
            unsupportedSites[e.id] = Unsupported(reason: t.message, date: Date())
            return "Non ajouté : " + t.message
        }
        return "Ajouté, mais l'essai a échoué (panne passagère ?) : " + t.message
    }

    func hasSite(_ definitionId: String) -> Bool { indexers.contains { $0.definitionId == definitionId } }

    /// Retire une source et sa clé.
    func removeIndexer(_ id: String) {
        indexers.removeAll { $0.id == id }
        setKey("", for: id)
    }

    func moveIndexer(_ id: String, by offset: Int) {
        guard let i = indexers.firstIndex(where: { $0.id == id }), indexers.indices.contains(i + offset) else { return }
        indexers.swapAt(i, i + offset)
    }

    /// Client pour une source Torznab (bouton « Tester » des réglages compris).
    func makeClient(_ ix: IndexerConfig) -> TorznabClient {
        TorznabClient(endpoint: ix.endpoint, apiKey: key(for: ix.id),
                      movieCategories: IndexerConfig.categories(ix.movieCategories),
                      tvCategories: IndexerConfig.categories(ix.tvCategories))
    }

    func makeSource(_ ix: IndexerConfig) -> (any IndexerSource)? {
        switch ix.kind {
        case .torznab: return makeClient(ix)
        case .site:
            return siteDefinition(ix).map {
                SiteIndexer(definition: $0, address: ix.endpoint, movieCategories: IndexerConfig.categories(ix.movieCategories),
                            tvCategories: IndexerConfig.categories(ix.tvCategories))
            }
        }
    }

    /// Dernier essai de chaque source (bouton « Tester », ajout depuis la liste), affiché sur sa ligne.
    @Published private(set) var lastTests: [String: String] = [:]

    struct Trial { var message: String; var ok: Bool; var permanent: Bool }

    /// « Tester » : une vraie recherche d'un titre connu (site) ou les capacités de l'API (Torznab).
    func test(_ ix: IndexerConfig) async -> String { await trial(ix).message }

    static let trialTitle = "Dune"

    func trial(_ ix: IndexerConfig) async -> Trial {
        let t: Trial
        do {
            switch ix.kind {
            case .torznab:
                let caps = try await makeClient(ix).caps()
                t = Trial(message: "✓ Connecté (\(caps.categories.count) catégories)", ok: true, permanent: false)
            case .site:
                guard let def = siteDefinition(ix) else {
                    t = Trial(message: Self.noDefinition, ok: false, permanent: false)
                    break
                }
                if let r = def.unsupportedReason {
                    t = Trial(message: "Ce site \(r) : Strapontin ne peut pas l'utiliser.", ok: false, permanent: true)
                    break
                }
                let s = SiteIndexer(definition: def, address: ix.endpoint)
                let items = try await s.search(Self.trialTitle, categories: [], limit: 100, offset: 0)
                var via = ""
                let active = await s.activeAddress
                let configured = (ix.endpoint.isEmpty ? def.links.first : ix.endpoint)
                    .flatMap { URL(string: $0.contains("://") ? $0 : "https://" + $0)?.host }
                if let configured, active != configured { via = " — via \(active) : \(configured) ne répond plus" }
                if !items.isEmpty {
                    t = Trial(message: "✓ Recherche « \(Self.trialTitle) » : \(items.count) résultats\(via)", ok: true, permanent: false)
                } else {
                    // rien pour ce titre (site d'animés…) : la page des derniers ajouts dit si le site se lit
                    let latest = try await s.search("", categories: [], limit: 100, offset: 0)
                    t = Trial(message: "✓ Site lu (\(latest.count) \(latest.count > 1 ? "derniers ajouts" : "dernier ajout")), rien pour « \(Self.trialTitle) »\(via)",
                              ok: true, permanent: false)
                }
            }
        } catch let e as SiteIndexerError {
            t = Trial(message: e.localizedDescription, ok: false, permanent: e.isPermanent)
        } catch {
            t = Trial(message: NetworkReason.message(error), ok: false, permanent: false)
        }
        lastTests[ix.id] = t.message
        return t
    }

    static let noDefinition = "Aucune définition chargée : cette source est ignorée. Indique le nom de la définition Prowlarr et clique « Charger », ou retire la source."

    private func tracker() throws -> IndexerPool {
        guard configured else { throw TorznabError.noKey }
        if let pool { return pool }
        // copie d'essai : indexeur factice local (torrents publics), sans la clé
        let p: IndexerPool
        if let fake = EssaiHarness.fakeTracker {
            p = IndexerPool([.init(id: "essai", name: "Essai", source: TorznabClient(endpoint: fake, apiKey: "essai"))])
        } else {
            p = IndexerPool(indexers.filter(isReady).compactMap { ix in
                makeSource(ix).map { .init(id: ix.id, name: ix.name, source: $0) }
            }, health: health)
        }
        pool = p
        Self.journal("Sources interrogées : " + indexers.map { "\($0.name) (\(isReady($0) ? "prête" : $0.enabled ? "pas prête" : "inactive"))" }.joined(separator: ", "))
        return p
    }

    /// Sources en panne lors de la dernière recherche, à afficher sans masquer les résultats des autres.
    @Published private(set) var sourceWarnings: String?
    /// Fiche : les sources qui n'ont pas répondu à la recherche de ses versions (une par ligne).
    @Published private(set) var versionFailures: [String: String] = [:]

    func noteFailures(_ p: IndexerPool) async {
        sourceWarnings = await failureLines(p)
        await react(to: p.failedSources)
    }

    /// Les sources qui n'ont pas répondu à la dernière recherche, une par ligne (« Nom : raison ») ; nil si aucune.
    /// Les sources actives qu'on n'a pas pu interroger le disent aussi, au lieu d'être ignorées en silence.
    private func failureLines(_ p: IndexerPool) async -> String? {
        let idle = indexers.filter { $0.enabled && $0.kind == .site && siteDefinition($0) == nil }
            .map { (name: $0.name, message: "aucune définition chargée, source ignorée (Réglages › Recherche)") }
        let f = await p.failures + idle
        return f.isEmpty ? nil : f.map { "\($0.name) : \($0.message)" }.joined(separator: "\n")
    }

    // MARK: recherche manuelle

    func search(_ q: String, kind: MediaKind?) {
        // « Tout » = films + séries : sans catégorie, un indexeur renvoie aussi le reste (livres, musique…)
        run { [self] in
            let t = try tracker()
            results = try await t.search(q, kind: kind)
            await noteFailures(t)
        }
    }

    /// Tous les résultats pour une fiche (bouton « Chercher » de la fiche de la fiche).
    func search(for media: Media, season: Int? = nil) {
        run { [self] in
            let t = try tracker()
            results = media.kind == .movie
                ? try await t.searchMovie(title: media.originalTitle ?? media.title, otherTitles: [media.title], year: media.year, tmdbId: media.tmdbId, imdbId: media.imdbId)
                : try await t.searchTV(title: media.originalTitle ?? media.title, otherTitles: [media.title], season: season,
                                       episode: nil, imdbId: media.imdbId, tvdbId: media.tvdbId)
            await noteFailures(t)
        }
    }

    /// Pastilles de la recherche : une seule recherche texte sur l'indexeur pour toute la requête, comptée fiche par fiche
    /// (identifiant TMDb, sinon titre et année). Les premiers films sans résultat sont revérifiés par leur identifiant
    /// TMDb (titre français tapé, release au titre anglais). Mis en cache pour la session.
    func availability(query: String, for results: [TMDbSearchResult]) async -> [String: Int] {
        guard configured, !results.isEmpty, let t = try? tracker() else { return [:] }
        let q = query.trimmingCharacters(in: .whitespaces).lowercased()
        var items = availabilityCache[q]
        if items == nil {
            items = try? await t.search(q, kind: nil)
            if let items { availabilityCache[q] = items }
        }
        guard let items else { return [:] }
        var out: [String: Int] = [:]
        for r in results {
            out[Media.key(r.kind, r.id)] = TrackerAvailability.count(items, kind: r.kind, tmdbId: r.id, title: r.title, year: r.year)
        }
        // une fiche déjà ouverte fait foi : même nombre sur l'affiche de la recherche et dans la fiche
        for (k, n) in availabilityById where out[k] != nil { out[k] = n }
        for r in results.prefix(4) where r.kind == .movie && out[Media.key(r.kind, r.id)] == 0 {
            if Task.isCancelled { break }
            let k = Media.key(r.kind, r.id)
            if let n = availabilityById[k] { out[k] = n; continue }
            guard let found = try? await t.searchMovie(title: r.title, year: r.year, tmdbId: r.id, imdbId: nil) else { continue }
            let n = TrackerAvailability.count(found, kind: .movie, tmdbId: r.id, title: r.title, year: r.year)
            availabilityById[k] = n
            out[k] = n
        }
        return out
    }
    private var availabilityCache: [String: [TorznabItem]] = [:]
    /// Nombre de versions par fiche (film), observé par les pastilles : la fiche et la recherche disent la même chose.
    @Published private(set) var availabilityById: [String: Int] = [:]

    /// Nombre de versions trouvées par la fiche d'un film (source de vérité pour la pastille de la recherche).
    func noteVersions(_ count: Int, for key: String) { availabilityById[key] = count }

    private func run(_ op: @escaping () async throws -> Void) {
        searching = true
        error = nil
        Task {
            do { try await op() } catch { self.error = NetworkReason.message(error) }
            searching = false
        }
    }

    /// Versions dispo pour une fiche, la recommandée en premier (nil = ne passe pas les préférences).
    /// Avec `episode` : recherche tvsearch saison + épisode, sans les saisons complètes.
    func versions(for media: Media, season: Int? = nil, episode: Int? = nil) async throws -> [RankedRelease] {
        let t = try tracker()
        let items = media.kind == .movie
            ? try await t.searchMovie(title: media.originalTitle ?? media.title, otherTitles: [media.title], year: media.year, tmdbId: media.tmdbId, imdbId: media.imdbId)
            : try await t.searchTV(title: media.originalTitle ?? media.title, otherTitles: [media.title], season: season,
                                   episode: episode, imdbId: media.imdbId, tvdbId: media.tvdbId)
        let f = Follow(media: media)
        // une série suivie peut avoir sa propre qualité ; une série commencée garde celle de ses épisodes
        let own = quality(for: media.key)
        // langue, qualité et tailles : Mes préférences, puis ce qui a été choisi pour ce titre
        let seriesPrefs = MyPrefs.shared.grab(media.key).overriding(own)
        let style = media.kind == .tv && own == nil ? styles(for: [media.key])[media.key] : nil
        let ranked = items.compactMap { it -> RankedRelease? in
            let info = ReleaseInfo.parse(it.releaseName)
            // la recherche par titre ramène parfois d'autres œuvres : on ne garde que celle-ci
            guard AutoGrab.matches(it, f) else { return nil }
            if media.kind == .tv, let season, info.season != season { return nil }
            if media.kind == .tv, let season, let episode, !info.isRelease(season: season, episode: episode) { return nil }
            return RankedRelease(item: it, info: info, score: ReleasePicker.score(it, info, prefs: seriesPrefs, style: style))
        }
        .sorted(by: RankedRelease.better)
        let what = media.kind == .movie ? media.title : "\(media.title) S\(season ?? 0)" + (episode.map { "E\($0)" } ?? "")
        Self.journal("\(what) : \(items.count) résultats, \(ranked.count) retenus · [\(t.names.joined(separator: ", "))] " + (await t.report).joined(separator: " · ")
                      + " · ex. : " + items.prefix(3).map(\.releaseName).joined(separator: " | "))
        if media.kind == .movie { noteVersions(ranked.count, for: media.key) }
        versionFailures[media.key] = await failureLines(t)
        await react(to: t.failedSources)
        return ranked
    }

    /// Journal des recherches (~/Library/Logs/Strapontin/recherches.log) : ce que chaque source a répondu, pour comprendre
    /// une fiche vide. Gardé court (les 400 dernières lignes).
    nonisolated static func journal(_ line: String) {
        let dir = FileManager.default.urls(for: .libraryDirectory, in: .userDomainMask)[0].appendingPathComponent("Logs/Strapontin")
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let url = dir.appendingPathComponent("recherches.log")
        let stamp = ISO8601DateFormatter().string(from: Date())
        var lines = ((try? String(contentsOf: url, encoding: .utf8)) ?? "").split(separator: "\n").map(String.init)
        lines.append("\(stamp) \(line)")
        try? lines.suffix(400).joined(separator: "\n").appending("\n").write(to: url, atomically: true, encoding: .utf8)
    }

    /// Hashs envoyés au moteur de téléchargement pendant cette session (pour afficher « Envoyé »).
    @Published private(set) var sent: Set<String> = []

    struct Sending {
        var mediaKey: String
        var info: ReleaseInfo
    }
    /// Envois en cours, par release : une série peut en avoir plusieurs à la fois (un par épisode).
    @Published private(set) var sending: [String: Sending] = [:]
    /// Fiches (clé TMDb) dont un envoi est en cours : la fiche affiche « Envoi… » tout de suite.
    var pending: Set<String> { Set(sending.values.map(\.mediaKey)) }

    func isSending(_ mediaKey: String, season: Int, episode: Int) -> Bool {
        sending.values.contains { $0.mediaKey == mediaKey && $0.info.season == season && ($0.info.episodes?.contains(episode) ?? true) }
    }

    func isSendingSeason(_ mediaKey: String, _ season: Int) -> Bool {
        sending.values.contains { $0.mediaKey == mediaKey && $0.info.season == season }
    }

    /// Déjà chez le moteur ? D'après l'empreinte quand on l'a : un téléchargement annulé peut être repris.
    func isSent(_ r: RankedRelease) -> Bool {
        if sending[r.id] != nil { return true }
        guard let h = r.item.infoHash?.lowercased() else { return sent.contains(r.id) }
        return DownloadsModel.shared.torrents.contains { $0.hash.lowercased() == h }
    }
    /// Dernière erreur d'envoi, par fiche, affichée sur la fiche elle-même.
    @Published var grabErrors: [String: String] = [:]

    /// Torrents envoyés pour une fiche (et une saison), du plus récent au plus ancien.
    func hashes(for mediaKey: String, season: Int? = nil) -> [String] {
        history.reversed().filter { $0.followId == mediaKey && (season == nil || $0.season == nil || $0.season == season) }
            .compactMap { $0.infoHash?.lowercased() }
    }

    // MARK: envoi au moteur de téléchargement

    /// Dossier où ranger : « Séries » pour les séries, le premier dossier de la bibliothèque pour le reste.
    func destination(for kind: MediaKind?) -> String? {
        let folders = AppSettings.shared.folders
        if kind == .tv, let s = folders.first(where: { $0.localizedCaseInsensitiveContains("série") || $0.localizedCaseInsensitiveContains("serie") }) {
            return s
        }
        return folders.first { !$0.localizedCaseInsensitiveContains("série") } ?? folders.first
    }

    func grab(_ item: TorznabItem, to dest: String?, follow: Follow? = nil, media: Media? = nil) async throws {
        let engine = try await TorrentEngine.shared.client()
        let info = ReleaseInfo.parse(item.releaseName)
        if let h = item.infoHash?.lowercased(), try await engine.knownHashes().contains(h) {
            // déjà chez le moteur (glissé-déposé…) : rien à renvoyer, mais il prend cette fiche et cet épisode
            if let m = media ?? follow?.asMedia {
                DownloadsModel.shared.link(hash: h, media: m, mediaKey: m.key, season: info.season, episode: info.episode,
                                           episodeEnd: info.episodeEnd, source: .tracker)
            }
            return
        }
        // une fois pour toutes : qBittorrent marque les fichiers incomplets, la bibliothèque les ignore jusqu'à la fin
        // (le moteur intégré les range déjà dans un dossier à part)
        if !incompleteChecked, let qbit = engine as? QbitClient {
            if (try? await qbit.incompleteFilesHidden()) == false { try? await qbit.hideIncompleteFiles() }
            incompleteChecked = true
        }
        let payload = try await tracker().fetchTorrent(item)
        try await send(payload, release: item.releaseName, media: media ?? follow?.asMedia, season: info.season,
                       episode: info.episode, episodeEnd: info.episodeEnd, infoHash: item.infoHash, to: dest, engine: engine)
        sent.insert(item.id)
    }

    /// Envoi au moteur + historique. L'empreinte vient de l'indexeur, sinon du .torrent lui-même :
    /// c'est elle qui relie le téléchargement à sa fiche (progression affichée sur la fiche).
    func send(_ payload: TorrentPayload, release: String, media: Media?, season: Int?, episode: Int?, episodeEnd: Int?,
              infoHash: String?, to dest: String?, engine: any TorrentClient) async throws {
        let hash = (infoHash ?? payload.infoHash)?.lowercased()
        // lien torrent ↔ fiche noté avant l'envoi : l'affiche porte la bonne fiche dès le premier passage
        if let hash {
            DownloadsModel.shared.link(hash: hash, media: media, mediaKey: media?.key, season: season, episode: episode,
                                       episodeEnd: episodeEnd, source: media == nil ? .manual : .tracker)
            // l'affiche apparaît tout de suite dans « En téléchargement », sans attendre le moteur
            DownloadsModel.shared.showStarting(hash: hash, name: release, savePath: dest)
        }
        do {
            try await engine.add(payload, savePath: dest)
        } catch {
            if let hash { DownloadsModel.shared.dropStarting(hash: hash) }
            throw error
        }
        history.append(GrabRecord(followId: media?.key ?? "", season: season, episode: episode,
                                  infoHash: hash, release: release, date: Date()))
        note("↓ \(release)")
        saveState()
        DownloadsModel.shared.refreshSoon()
    }

    /// Fiche d'où l'on a ouvert la recherche « autrement » sur l'indexeur : ce qu'on y prend lui est rattaché.
    @Published var searchContext: Media?

    func grabManually(_ item: TorznabItem, to dest: String?) {
        let media = searchContext
        Task {
            do { error = nil; try await grab(item, to: dest ?? destination(for: media?.kind), media: media) } catch { self.error = NetworkReason.message(error) }
        }
    }

    /// Depuis une fiche : l'état (envoi en cours, erreur) s'affiche sur la fiche.
    func grab(_ r: RankedRelease, media: Media) { grab([r], media: media) }

    /// Une ou plusieurs releases (« les épisodes manquants ») : toutes marquées « Envoi… » tout de suite, envoyées l'une après l'autre.
    func grab(_ releases: [RankedRelease], media: Media) {
        let key = media.key
        var todo: [RankedRelease] = []
        for r in releases where sending[r.id] == nil {
            // film : un envoi à la fois ; série : pas deux fois le même épisode
            if media.kind == .movie, pending.contains(key) { continue }
            if media.kind == .tv, let s = r.info.season {
                let busy = r.info.episodes.map { $0.contains { isSending(key, season: s, episode: $0) } } ?? isSendingSeason(key, s)
                if busy { continue }
            }
            sending[r.id] = Sending(mediaKey: key, info: r.info)
            todo.append(r)
        }
        guard !todo.isEmpty else { return }
        grabErrors[key] = nil
        Task {
            for r in todo {
                do {
                    try await grab(r.item, to: destination(for: media.kind), media: media)
                    // avant d'enlever « Envoi… », sinon « Télécharger » réapparaît un instant
                    await DownloadsModel.shared.refresh()
                } catch { grabErrors[key] = NetworkReason.message(error) }
                sending[r.id] = nil
            }
        }
    }

    // MARK: suivi

    func isFollowed(_ m: Media) -> Bool { follows.contains { $0.id == m.key } }

    /// Qualité propre à une série suivie (nil = celle des réglages).
    /// La qualité choisie pour ce titre (Mes préférences sinon). Une seule source : le choix du titre.
    func quality(for key: String) -> QualityChoice? { MyPrefs.shared.choice(key)?.quality ?? follows.first { $0.id == key }?.quality }
    func setQuality(_ q: QualityChoice?, for key: String) {
        MyPrefs.shared.update(key) { $0.quality = q }
    }
    /// Recopie la qualité du titre dans son suivi (téléchargement automatique).
    func syncQuality(_ q: QualityChoice?, for key: String) {
        guard let i = follows.firstIndex(where: { $0.id == key }), follows[i].quality != q else { return }
        follows[i].quality = q
        saveState()
    }

    /// Qualité et source des épisodes déjà dans la bibliothèque, par fiche.
    func styles(for keys: [String]) -> [String: SeriesStyle] {
        let files = LibraryStore.shared.files
        var out: [String: SeriesStyle] = [:]
        for k in Set(keys) {
            let names = files.filter { $0.mediaKey == k && $0.isEpisode }.map(\.fileName)
            if let st = SeriesStyle.from(names: names) { out[k] = st }
        }
        return out
    }

    /// backfill : cherche tout de suite (film, ou toutes les saisons manquantes d'une série).
    /// Sans backfill, une série ne prend que ce qui sort, à partir de la dernière saison qu'on a sur le disque.
    func follow(_ m: Media, backfill doBackfill: Bool) {
        guard !isFollowed(m) else { return }
        let lastOwned = LibraryStore.shared.files.filter { $0.mediaKey == m.key }.compactMap(\.season).max()
        var f = Follow(media: m, fromSeason: doBackfill ? 1 : (lastOwned ?? 1))
        f.quality = MyPrefs.shared.choice(m.key)?.quality
        follows.append(f)
        saveState()
        if doBackfill { Task { await backfill(f) } }
    }

    func unfollow(_ id: String) {
        follows.removeAll { $0.id == id }
        saveState()
    }

    func start() { restartLoop() }

    private func restartLoop() {
        loop?.cancel()
        guard autoEnabled else { loop = nil; return }
        loop = Task { [weak self] in
            while !Task.isCancelled {
                await self?.checkNew()
                let m = max(5, self?.checkMinutes ?? 15)   // les indexeurs demandent de rester raisonnable
                try? await Task.sleep(nanoseconds: UInt64(m) * 60_000_000_000)
            }
        }
    }

    /// Passage périodique : les 100 derniers films + séries publiés, comparés à la liste de suivi.
    func checkNew() async {
        guard configured, TorrentEngine.shared.available, !follows.isEmpty else { return }
        do {
            let t = try tracker()
            let items = try await t.search("", kind: nil, limit: 100)
            for f in await t.failures { note("✗ \(f.name) : \(f.message)") }
            lastCheck = Date()
            autoError = nil
            await apply(items, follows: follows)
        } catch {
            autoError = "Vérification des nouveautés pour tes \(follows.count) suivis impossible.\n" + NetworkReason.message(error)
        }
    }

    private func backfill(_ f: Follow) async {
        do {
            let t = try tracker()
            let items = f.kind == .movie
                ? try await t.searchMovie(title: f.originalTitle ?? f.title, otherTitles: [f.title], year: f.year, tmdbId: f.tmdbId, imdbId: f.imdbId)
                : try await t.searchTV(title: f.originalTitle ?? f.title, otherTitles: [f.title], season: nil, episode: nil,
                                       imdbId: f.imdbId, tvdbId: f.tvdbId)
            await apply(items, follows: [f])
        } catch {
            autoError = "Suivi de « \(f.title) » : recherche des épisodes impossible.\n" + NetworkReason.message(error)
        }
    }

    private func apply(_ items: [TorznabItem], follows: [Follow]) async {
        let store = LibraryStore.shared
        var owned: [String: Set<EpisodeKey>] = [:]
        var ownedMovies = Set<String>()
        for file in store.files {
            guard let k = file.mediaKey else { continue }
            if let s = file.season, let e = file.episode { owned[k, default: []].insert(EpisodeKey(s, e)) }
            else if !file.isEpisode { ownedMovies.insert(k) }
        }
        // ce qui est déjà chez le moteur compte aussi (choisi à la main, glissé-déposé) : pas de doublon
        await DownloadsModel.shared.refresh()
        for f in follows where f.kind == .tv {
            owned[f.id, default: []].formUnion(EpisodeRules.owned(store.files.filter { $0.mediaKey == f.id }))
            owned[f.id, default: []].formUnion(EpisodeTransfer.occupied(DownloadsModel.shared.allTransfers(for: f.id)))
            for s in sending.values where s.mediaKey == f.id {
                guard let n = s.info.season else { continue }
                for e in s.info.episodes ?? 0...0 { owned[f.id, default: []].insert(EpisodeKey(n, e)) }
            }
        }
        var languages: [String: [ReleaseLanguage]] = [:]
        let withChoices = follows.map { f -> Follow in
            var f = f
            if let c = MyPrefs.shared.choice(f.id) {
                if let q = c.quality { f.quality = q }
                if let l = c.language { languages[f.id] = l.releaseOrder }
            }
            return f
        }
        let decisions = AutoGrab.decide(items: items, follows: withChoices, owned: owned, ownedMovies: ownedMovies,
                                        history: history, prefs: prefs, styles: styles(for: follows.map(\.id)),
                                        languages: languages)
        for dec in decisions {
            // pris à la main pendant ce passage
            if dec.follow.kind == .tv, let s = dec.info.season, let e = dec.info.episode,
               isSending(dec.follow.id, season: s, episode: e)
                || DownloadsModel.shared.allTransfers(for: dec.follow.id).contains(where: { $0.covers(season: s, episode: e) }) { continue }
            do {
                try await grab(dec.item, to: destination(for: dec.follow.kind), follow: dec.follow)
            } catch {
                note("✗ \(dec.item.releaseName) : \(NetworkReason.message(error))")
            }
        }
    }

    private func note(_ s: String) {
        log.insert("\(Date().formatted(date: .omitted, time: .shortened))  \(s)", at: 0)
        if log.count > 200 { log.removeLast(log.count - 200) }
    }

    // MARK: persistance (les clés API sont dans leurs propres fichiers, pas ici)

    private struct State: Codable { var follows: [Follow]; var history: [GrabRecord]; var prefs: GrabPreferences }

    private func loadState() {
        guard let data = try? Data(contentsOf: stateURL), let s = try? JSONDecoder().decode(State.self, from: data) else { return }
        follows = s.follows
        history = s.history
        prefs = s.prefs
    }

    private func saveState() {
        let s = State(follows: follows, history: Array(history.suffix(2000)), prefs: prefs)
        if let data = try? JSONEncoder().encode(s) { Persist.save(data, to: stateURL, what: "tes suivis et préférences de téléchargement") }
    }
}

struct RankedRelease: Identifiable {
    /// La liste est triée : celles qui passent les préférences d'abord. Vrai pour la première des autres.
    static func isFirstOther(_ list: [RankedRelease], _ i: Int) -> Bool {
        i < list.count && list[i].score == nil && (i == 0 || list[i - 1].score != nil)
    }

    var id: String { item.id }
    var item: TorznabItem
    var info: ReleaseInfo
    var score: Double?

    static func better(_ a: RankedRelease, _ b: RankedRelease) -> Bool {
        (a.score ?? -1, a.item.seeders ?? 0) > (b.score ?? -1, b.item.seeders ?? 0)
    }
}
