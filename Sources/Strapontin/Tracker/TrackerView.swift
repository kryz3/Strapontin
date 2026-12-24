import StrapontinCore
import SwiftUI

/// Onglet « Indexeur » : recherche, liste de suivi et journal.
struct TrackerView: View {
    @StateObject private var model = TrackerModel.shared
    @EnvironmentObject var settings: AppSettings
    @State private var query = ""
    @State private var kind: MediaKind? = nil
    @State private var selection: TorznabItem.ID?
    @State private var pane = 0

    var body: some View {
        VStack(spacing: 0) {
            if !model.configured {
                ContentUnavailableView {
                    Label("Aucun indexeur branché", systemImage: "magnifyingglass")
                } description: {
                    Text("Renseigne l'adresse de l'API Torznab de ton indexeur (Jackett, Prowlarr…) et ta clé API dans les réglages.")
                } actions: {
                    SettingsButton(tab: .indexer) { Text("Ouvrir les réglages") }
                }
            } else {
                Picker("", selection: $pane) {
                    Text("Recherche").tag(0)
                    Text("Suivis (\(model.follows.count))").tag(1)
                    Text("Journal").tag(2)
                }
                .pickerStyle(.segmented).labelsHidden().frame(width: 360).padding(10)
                if let e = model.error {
                    ProblemNote(e).padding(.horizontal, 12).padding(.bottom, 6)
                        .frame(maxWidth: .infinity, alignment: .leading)
                } else if let w = model.sourceWarnings {
                    // une source en panne : les résultats des autres restent affichés ; une par ligne dans « Détails »
                    ProblemNote.sources(w).font(.callout)
                        .padding(.horizontal, 12).padding(.bottom, 6)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
                SourceActions().padding(.horizontal, 12).padding(.bottom, 6)
                    .frame(maxWidth: .infinity, alignment: .leading)
                switch pane {
                case 0: searchPane
                case 1: followsPane
                default: logPane
                }
            }
        }
        .navigationTitle(model.searchContext.map { "Indexeur · \($0.title)" } ?? "Indexeur")
        .background(Theme.background)
        .onAppear {
            model.start()
            if let m = model.searchContext, model.configured {
                // ouvert depuis une fiche (« Chercher autrement ») : on part de son titre original
                query = m.originalTitle ?? m.title
                kind = m.kind
                model.search(query, kind: kind)
            } else if model.configured, model.results.isEmpty, !model.searching {
                // tableau vide à l'ouverture sinon : on montre les nouveautés
                model.search("", kind: nil)
            }
        }
        .onDisappear { model.searchContext = nil }
    }

    // MARK: recherche

    private var searchPane: some View {
        VStack(spacing: 0) {
            HStack {
                TextField("Titre, ou vide pour les nouveautés", text: $query)
                    .textFieldStyle(.roundedBorder).onSubmit { model.search(query, kind: kind) }
                Picker("", selection: $kind) {
                    Text("Tout").tag(MediaKind?.none)
                    Text("Films").tag(MediaKind?.some(.movie))
                    Text("Séries").tag(MediaKind?.some(.tv))
                }
                .labelsHidden().frame(width: 110)
                Button("Chercher") { model.search(query, kind: kind) }.keyboardShortcut(.defaultAction)
                if model.searching { ProgressView().controlSize(.small) }
            }
            .padding(.horizontal, 12).padding(.bottom, 8)
            ResultsTable(items: model.results, selection: $selection, download: { item in
                model.grabManually(item, to: model.destination(for: ReleaseInfo.parse(item.releaseName).season != nil ? .tv : .movie))
            }, sent: model.sent)
        }
    }

    // MARK: suivis

    private var followsPane: some View {
        List {
            Section {
                ForEach(model.follows) { f in
                    HStack {
                        Image(systemName: f.kind == .tv ? "tv" : "film").foregroundStyle(.secondary).frame(width: 22)
                        VStack(alignment: .leading) {
                            Text(f.title).font(.headline)
                            Text(f.kind == .tv ? "Nouveaux épisodes à partir de la saison \(f.fromSeason)" : "Dès qu'une version correspond à tes préférences")
                                .font(.caption).foregroundStyle(.secondary)
                        }
                        Spacer()
                        Button("Ne plus suivre") { model.unfollow(f.id) }.buttonStyle(.borderless)
                    }
                }
            } header: {
                HStack {
                    Text(model.lastCheck.map { "Dernier passage : \($0.formatted(date: .omitted, time: .shortened))" } ?? "Pas encore de passage")
                    Spacer()
                    Button("Vérifier maintenant") { Task { await model.checkNew() } }.buttonStyle(.borderless)
                }
            } footer: {
                Text("Pour suivre un film ou une série, ouvre sa fiche et touche la cloche (ou le bouton ↓ sur une fiche de ta bibliothèque).").foregroundStyle(.secondary)
            }
        }
    }

    private var logPane: some View {
        List(model.log, id: \.self) { Text($0).font(.system(.body, design: .monospaced)) }
    }
}

/// Tableau de résultats Torznab, réutilisé dans la fiche.
struct ResultsTable: View {
    let items: [TorznabItem]
    @Binding var selection: TorznabItem.ID?
    let download: (TorznabItem) -> Void
    /// Déjà envoyés pendant cette session : coche verte à la place du bouton (pas de doublon par double-clic).
    var sent: Set<String> = []

    var body: some View {
        Table(items, selection: $selection) {
            TableColumn("Nom") { it in
                Text(it.releaseName).lineLimit(1).help(it.siteTitle ?? it.title)
            }
            TableColumn("Langue") { it in Text(ReleaseInfo.parse(it.releaseName).language?.rawValue ?? "?").foregroundStyle(.secondary) }
                .width(70)
            TableColumn("Qualité") { it in Text(ReleaseInfo.parse(it.releaseName).quality ?? "").foregroundStyle(.secondary).lineLimit(1) }
                .width(min: 90, ideal: 150)
            TableColumn("Taille") { it in Text(humanSize(it.size)).monospacedDigit() }.width(75)
            TableColumn("S") { it in Text(it.seeders.map(String.init) ?? "").monospacedDigit().foregroundStyle((it.seeders ?? 0) > 0 ? Color.green : Color.secondary) }
                .width(40)
            TableColumn("Date") { it in Text(it.published?.formatted(date: .abbreviated, time: .omitted) ?? "").foregroundStyle(.secondary) }
                .width(90)
            TableColumn("") { it in
                if sent.contains(it.id) {
                    Image(systemName: "checkmark.circle.fill").foregroundStyle(.green).help("Envoyé au téléchargement")
                } else {
                    Button { download(it) } label: { Image(systemName: "arrow.down.circle") }
                        .buttonStyle(.borderless).help(it.isFreeleech ? "Télécharger (freeleech)" : "Télécharger")
                }
            }
            .width(30)
        }
        .contextMenu(forSelectionType: TorznabItem.ID.self) { ids in
            if let it = items.first(where: { ids.contains($0.id) }) {
                Button("Télécharger") { download(it) }
                if let u = it.detailsURL.flatMap(URL.init(string:)) { Link("Voir la page de cette version", destination: u) }
            }
        } primaryAction: { ids in
            if let it = items.first(where: { ids.contains($0.id) }), !sent.contains(it.id) { download(it) }
        }
    }
}

/// Bouton rond à mettre dans l'en-tête de DetailView, à côté de « Vu / Pas vu » :
/// autres versions sur l'indexeur, et suivi de la série / du film.
struct TrackerButtons: View {
    let media: Media
    @StateObject private var model = TrackerModel.shared
    @State private var showResults = false

    var body: some View {
        if model.configured {
            Menu {
                Button("Versions disponibles…") { showResults = true }
                Divider()
                if model.isFollowed(media) {
                    Button("Ne plus suivre") { model.unfollow(media.key) }
                } else if media.kind == .tv {
                    Button("Suivre les nouveaux épisodes") { model.follow(media, backfill: false) }
                    Button("Récupérer les saisons manquantes et suivre") { model.follow(media, backfill: true) }
                }
            } label: {
                Image(systemName: model.isFollowed(media) ? "bell.fill" : "arrow.down").font(.system(size: 15, weight: .bold))
                    .foregroundStyle(.white).frame(width: 42, height: 42)
                    .background(.ultraThinMaterial, in: Circle()).overlay(Circle().stroke(.white.opacity(0.15)))
            }
            .menuStyle(.button).buttonStyle(.plain).menuIndicator(.hidden).fixedSize()
            .help("Indexeur")
            .sheet(isPresented: $showResults) { TrackerResultsSheet(media: media, isPresented: $showResults) }
        }
    }
}

/// Onglet de réglages « Indexeur ».
struct TrackerSettings: View {
    @StateObject private var model = TrackerModel.shared
    @State private var picking = false

    var body: some View {
        Form {
            Section {
                ForEach(Array(model.indexers.enumerated()), id: \.element.id) { i, ix in
                    IndexerSection(ix: ix, index: i, count: model.indexers.count)
                }
                if model.indexers.isEmpty {
                    Text("Aucune source : ajoute un site public pour chercher et télécharger.").foregroundStyle(.secondary)
                }
                HStack {
                    Button { picking = true } label: { Label("Ajouter un site public…", systemImage: "globe") }
                        .buttonStyle(.borderedProminent)
                    Menu {
                        Button("API Torznab (indexeur privé, Jackett, Prowlarr)") { model.addIndexer(.torznab) }
                        Button("Site par sa définition Prowlarr") { model.addIndexer(.site) }
                    } label: { Label("Autre source", systemImage: "plus") }
                    .fixedSize()
                }
            } header: {
                Text("Sources")
            } footer: {
                Text("Toutes les sources actives sont interrogées ensemble, et leurs résultats réunis. En cas de doublon, la plus haute dans la liste l'emporte ; si l'une est en panne, les autres répondent quand même. Les sites publics ne demandent ni compte ni clé. Les clés API d'un indexeur privé restent sur ce Mac, dans des fichiers que toi seul peux lire.")
                    .foregroundStyle(.secondary).multilineTextAlignment(.leading).frame(maxWidth: .infinity, alignment: .leading)
            }
            AccessSettings()
            Section("Suivi automatique") {
                Toggle("Télécharger tout seul les films et séries suivis", isOn: $model.autoEnabled)
                Stepper("Vérifier toutes les \(model.checkMinutes) min", value: $model.checkMinutes, in: 5...240, step: 5)
            }
            Section("Versions préférées") {
                LabeledContent("Langue et qualité", value: "Réglages › Préférences")
                Stepper("Seeders minimum : \(model.prefs.minSeeders)", value: $model.prefs.minSeeders, in: 0...50)
            }
        }
        .formStyle(.grouped)
        .sheet(isPresented: $picking) { SiteCatalogSheet() }
    }
}

/// Choisir un site public dans la liste de Prowlarr : recherche, puis « Ajouter », qui branche et essaie la source.
struct SiteCatalogSheet: View {
    @ObservedObject private var model = TrackerModel.shared
    @Environment(\.dismiss) private var dismiss
    @State private var query = ""
    @State private var showAll = false
    @State private var showUnsupported = false
    /// Résultat de l'essai, par définition ajoutée ici.
    @State private var results: [String: String] = [:]
    @State private var adding: Set<String> = []

    var body: some View {
        // seuls les sites vérifiés (une vraie recherche a marché) sont proposés ; ceux en cours de vérification
        // apparaissent sans pouvoir être ajoutés ; ceux qui ne marchent pas, seulement sur demande
        let list = SiteCatalog.filter(model.catalog.filter {
            (showAll || $0.isPublic) && (showUnsupported || model.unsupportedReason($0.id) == nil)
        }, query).sorted { model.isVerified($0.id) && !model.isVerified($1.id) }
        VStack(spacing: 0) {
            VStack(alignment: .leading, spacing: 10) {
                Text("Ajouter un site public").font(.title2.bold())
                Text("Des sites sans compte ni clé, décrits par Prowlarr et lus directement par Strapontin. Ajoute-en plusieurs : ils sont interrogés ensemble.")
                    .foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
                HStack {
                    TextField("Rechercher (nom, langue, films, séries, animés…)", text: $query).textFieldStyle(.roundedBorder)
                    Toggle("Sites à compte", isOn: $showAll).toggleStyle(.checkbox).fixedSize()
                }
                Toggle("Montrer aussi les sites qui ne marchent pas (\(model.unsupportedSites.count))", isOn: $showUnsupported)
                    .toggleStyle(.checkbox).font(.caption)
            }
            .padding(20)
            Divider()
            Group {
                if model.catalog.isEmpty {
                    VStack(spacing: 12) {
                        if let e = model.catalogError {
                            Label(e, systemImage: "exclamationmark.triangle").foregroundStyle(.orange)
                            Button("Réessayer") { Task { await model.loadCatalog(force: true) } }
                        } else {
                            ProgressView(value: model.catalogProgress ?? 0).frame(width: 240)
                            Text("Chargement de la liste des sites…").foregroundStyle(.secondary)
                            Text("Une fois par semaine, quelques secondes.").font(.caption).foregroundStyle(.tertiary)
                        }
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else if list.isEmpty {
                    Text("Aucun site ne correspond.").foregroundStyle(.secondary).frame(maxWidth: .infinity, maxHeight: .infinity)
                } else {
                    List(list) { e in row(e) }.listStyle(.inset)
                }
            }
            .frame(minHeight: 380)
            Divider()
            HStack {
                if model.catalogProgress != nil, !model.catalog.isEmpty {
                    ProgressView().controlSize(.small)
                    Text("Mise à jour de la liste…").font(.caption).foregroundStyle(.secondary)
                } else if let sc = model.screening {
                    ProgressView().controlSize(.small)
                    Text("Vérification des sites : \(sc.done) / \(sc.total)").font(.caption).foregroundStyle(.secondary)
                }
                Spacer()
                Button("Terminé") { dismiss() }.keyboardShortcut(.defaultAction)
            }
            .padding(14)
        }
        .frame(width: 520, height: 600)
        .task { await model.loadCatalog() }
    }

    private func row(_ e: SiteCatalog.Entry) -> some View {
        HStack(alignment: .center, spacing: 12) {
            VStack(alignment: .leading, spacing: 3) {
                HStack(spacing: 6) {
                    Text(e.name).font(.headline)
                    Text(Self.language(e.language)).font(.caption.weight(.semibold)).foregroundStyle(.secondary)
                        .padding(.horizontal, 5).padding(.vertical, 1)
                        .background(.secondary.opacity(0.15), in: RoundedRectangle(cornerRadius: 4))
                    if !e.isPublic { Text("compte requis").font(.caption).foregroundStyle(.orange) }
                }
                if !e.description.isEmpty {
                    Text(e.description).font(.callout).foregroundStyle(.secondary).lineLimit(2)
                }
                if let r = results[e.id] {
                    Text(r).font(.caption).foregroundStyle(r.hasPrefix("✓") ? .green : .orange)
                        .lineLimit(4).fixedSize(horizontal: false, vertical: true)
                } else if let r = model.unsupportedReason(e.id) {
                    Text("Ne marche pas : " + r).font(.caption).foregroundStyle(.secondary)
                        .lineLimit(3).fixedSize(horizontal: false, vertical: true)
                } else if e.isPublic, !model.isVerified(e.id) {
                    Text("Vérification en cours…").font(.caption).foregroundStyle(.tertiary)
                }
            }
            Spacer()
            if adding.contains(e.id) {
                ProgressView().controlSize(.small)
            } else if model.hasSite(e.id) {
                Label("Ajouté", systemImage: "checkmark").foregroundStyle(.secondary).labelStyle(.titleAndIcon)
            } else {
                Button("Ajouter") {
                    adding.insert(e.id)
                    Task {
                        results[e.id] = await model.addSite(e)
                        adding.remove(e.id)
                    }
                }
                .disabled(!e.isPublic || !model.isVerified(e.id))
                .help(!e.isPublic ? "Ce site demande un compte : pas encore géré"
                      : model.unsupportedReason(e.id) != nil ? "Strapontin ne sait pas lire ce site"
                      : !model.isVerified(e.id) ? "Vérification en cours : une vraie recherche est faite avant de le proposer"
                      : "Ajouter ce site : une vraie recherche est faite avant, il n'est gardé que s'il peut marcher")
            }
        }
        .padding(.vertical, 4)
    }

    /// « fr-FR » → « Français ».
    static func language(_ code: String) -> String {
        let base = code.split(separator: "-").first.map(String.init) ?? code
        return Locale(identifier: "fr_FR").localizedString(forLanguageCode: base)?.capitalized ?? code
    }
}

/// Une source dans les réglages : adresse, clé, catégories, ordre.
private struct IndexerSection: View {
    /// Site public : définition Prowlarr (par son nom) et adresse actuelle du site.
    @ViewBuilder private var siteFields: some View {
        let def = model.siteDefinition(model.indexers.first { $0.id == ix.id } ?? ix)
        HStack {
            TextField("Définition Prowlarr", text: $definitionName, prompt: Text("nom-du-site"))
                .onAppear { if definitionName.isEmpty { definitionName = ix.definitionId ?? "" } }
                .onSubmit(load)
            Button(def == nil ? "Charger" : "Mettre à jour", action: load).disabled(definitionName.isEmpty || loading)
            if loading { ProgressView().controlSize(.small) }
        }
        if let def {
            Text("\(def.name) : \(def.requiresLogin ? "demande un compte, non géré" : "site public")")
                .font(.caption).foregroundStyle(def.requiresLogin ? .orange : .secondary)
        }
        TextField("Adresse du site", text: binding(\.endpoint, resetsBuild: false),
                  prompt: Text(def?.links.first ?? "https://site.exemple/"))
        Text("Le nom du fichier de définition chez Prowlarr (sans .yml), ou l'adresse d'un fichier de définition. Adresse vide = celle de la définition ; ces sites changent souvent de domaine, mets ici le nouveau.")
            .font(.caption).foregroundStyle(.secondary)
    }

    private func load() {
        let name = definitionName
        loading = true
        Task {
            do {
                let d = try await model.loadDefinition(name, for: ix.id)
                if let r = d.unsupportedReason {
                    test = "Définition « \(d.name) » chargée, mais ce site \(r) : Strapontin ne peut pas l'utiliser."
                } else {
                    // définition chargée : on vérifie tout de suite que le site se lit vraiment
                    test = "…"
                    test = await model.test(current)
                }
            } catch { test = error.localizedDescription }
            loading = false
        }
    }

    let ix: IndexerConfig
    let index: Int
    let count: Int
    @StateObject private var model = TrackerModel.shared
    @State private var test: String?
    @State private var showCategories = false
    @State private var definitionName = ""
    @State private var loading = false

    private func binding<T>(_ path: WritableKeyPath<IndexerConfig, T>, resetsBuild: Bool = true) -> Binding<T> {
        Binding(get: { (model.indexers.first { $0.id == ix.id } ?? ix)[keyPath: path] },
                set: { v in
                    guard let i = model.indexers.firstIndex(where: { $0.id == ix.id }) else { return }
                    model.indexers[i][keyPath: path] = v
                    if resetsBuild { model.indexers[i].fromBuild = false }
                })
    }

    @State private var expanded = false

    private var current: IndexerConfig { model.indexers.first { $0.id == ix.id } ?? ix }

    /// La ligne repliée : interrupteur, nom, genre de source, état du dernier essai.
    private var row: some View {
        HStack(spacing: 10) {
            Toggle("", isOn: binding(\.enabled, resetsBuild: false)).labelsHidden().toggleStyle(.switch).controlSize(.small)
            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 6) {
                    Text(current.name.isEmpty ? "Sans nom" : current.name).fontWeight(.medium)
                    if index == 0 && count > 1 { Text("prioritaire").font(.caption2.weight(.semibold)).foregroundStyle(.secondary) }
                }
                Text(subtitle).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                if let shown, shown != "…" {
                    Text(shown).font(.caption).foregroundStyle(shown.hasPrefix("✓") ? Color.secondary : Color.orange)
                        .lineLimit(4).fixedSize(horizontal: false, vertical: true)
                }
                SourceAccessStatus(ix: current) { runTest() }
            }
            .opacity(current.enabled ? 1 : 0.5)
            Spacer()
            if let shown {
                if shown == "…" { ProgressView().controlSize(.small) } else {
                    Image(systemName: shown.hasPrefix("✓") ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                        .foregroundStyle(shown.hasPrefix("✓") ? .green : .orange).help(shown)
                }
            }
            Menu {
                Button("Tester") { runTest() }
                Divider()
                Button("Monter") { model.moveIndexer(ix.id, by: -1) }.disabled(index == 0)
                Button("Descendre") { model.moveIndexer(ix.id, by: 1) }.disabled(index == count - 1)
                Divider()
                Button("Retirer cette source", role: .destructive) { model.removeIndexer(ix.id) }
            } label: { Image(systemName: "ellipsis.circle") }
            .menuStyle(.borderlessButton).menuIndicator(.hidden).fixedSize()
        }
    }

    /// Ce que la ligne dit de la source : essai en cours ou dernier essai, sinon pourquoi elle est ignorée.
    private var shown: String? {
        if let test { return test }
        if let t = model.lastTests[ix.id] { return t }
        if current.kind == .site, current.enabled, model.siteDefinition(current) == nil { return TrackerModel.noDefinition }
        return nil
    }

    private var subtitle: String {
        let c = current
        let kind = c.kind == .site ? "Site public" : "API Torznab"
        let host = (c.kind == .site && c.endpoint.isEmpty ? model.siteDefinition(c)?.links.first : c.endpoint)
            .flatMap { URL(string: $0)?.host() }
        return [kind, host].compactMap { $0 }.joined(separator: " · ")
    }

    private func runTest() {
        let c = current
        test = "…"
        Task { test = await model.test(c) }
    }

    var body: some View {
        DisclosureGroup(isExpanded: $expanded) { details } label: { row }
            .onAppear { if current.kind == .site ? model.siteDefinition(current) == nil : current.endpoint.isEmpty { expanded = true } }
            // l'état de chaque source se voit d'un coup d'œil à l'ouverture des réglages
            .task(id: ix.id) { if test == nil, current.enabled, model.isReady(current) { runTest() } }
    }

    @ViewBuilder private var details: some View {
        Group {
            TextField("Nom", text: binding(\.name, resetsBuild: false))
            if ix.kind == .site { siteFields } else {
                TextField("Adresse de l'API Torznab", text: binding(\.endpoint), prompt: Text("https://indexeur.exemple/api"))
                SecureField("Clé API", text: Binding(get: { model.key(for: ix.id) }, set: { model.setKey($0, for: ix.id) }))
            }
            DisclosureGroup("Catégories", isExpanded: $showCategories) {
                TextField("Films", text: binding(\.movieCategories, resetsBuild: false), prompt: Text("2000"))
                TextField("Séries", text: binding(\.tvCategories, resetsBuild: false), prompt: Text("5000"))
                Text("Numéros de catégories Newznab, séparés par des virgules. Vide = catégories standard.")
                    .font(.caption).foregroundStyle(.secondary)
            }
            HStack {
                Button("Tester", action: runTest)
                if let shown, shown != "…" { Text(shown).foregroundStyle(.secondary).lineLimit(4) }
            }
            if ix.fromBuild {
                Text("Fournie par la configuration de build (.env). Modifie l'adresse ou la clé pour utiliser tes propres réglages.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
    }
}

/// Ce qui se passe pour l'accès à une source : mise de côté, case à cocher, Cloudflare passé, DNS de secours,
/// définition mise à jour, site qui a déménagé. Chaque état dit quoi faire, avec son bouton.
struct SourceAccessStatus: View {
    let ix: IndexerConfig
    var retest: () -> Void = {}
    @ObservedObject private var model = TrackerModel.shared
    @ObservedObject private var solver = WebSolver.shared

    var body: some View {
        VStack(alignment: .leading, spacing: 3) {
            if let h = model.humanHost(of: ix, waiting: solver.waitingHuman) {
                HStack(spacing: 8) {
                    Label("\(h) demande de cocher « Je suis humain »", systemImage: "hand.tap.fill")
                        .foregroundStyle(.orange)
                    Button("Ouvrir la vérification") { solver.showChallenge(h) { retest() } }.controlSize(.small)
                }
            }
            if let p = model.sidelined[ix.id] {
                HStack(spacing: 8) {
                    // la raison est déjà dite juste au-dessus : ici, seulement ce que ça change
                    Label("Mise de côté jusqu'à \(p.until.formatted(date: .omitted, time: .shortened)) après 3 échecs : les recherches ne l'attendent plus, elle sera revérifiée toute seule",
                          systemImage: "pause.circle.fill")
                        .foregroundStyle(.orange).lineLimit(3).fixedSize(horizontal: false, vertical: true)
                    Button("Réessayer maintenant") { model.retryNow(ix.id) }.controlSize(.small)
                }
            }
            if let h = model.hosts(of: ix).first(where: model.browserHosts.contains) {
                Label("Cloudflare passé par le navigateur intégré (\(h))", systemImage: "checkmark.shield")
                    .foregroundStyle(.secondary)
            }
            if let h = model.hosts(of: ix).first(where: { model.dnsHosts[$0] != nil }) {
                Label("Joint grâce au DNS de secours (\(model.dnsHosts[h] ?? "")) : le DNS de ton Mac ne trouve pas \(h)",
                      systemImage: "network.badge.shield.half.filled")
                    .foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
            if let n = model.definitionNotes[ix.id] {
                Label(n, systemImage: "arrow.triangle.2.circlepath").foregroundStyle(.secondary)
            }
            if let h = model.torznabMoves[ix.id] {
                HStack(spacing: 8) {
                    Label("La définition Prowlarr de ce site donne une nouvelle adresse : \(h)", systemImage: "arrow.right.circle.fill")
                        .foregroundStyle(.orange).fixedSize(horizontal: false, vertical: true)
                    Button("Utiliser cette adresse") { model.applyMove(ix.id); retest() }.controlSize(.small)
                }
            }
        }
        .font(.caption)
    }
}

/// Réglages › Recherche : comment Strapontin passe les protections des sites (rien à régler d'habitude).
struct AccessSettings: View {
    @ObservedObject private var model = TrackerModel.shared
    @State private var check: String?
    @State private var checking = false

    var body: some View {
        Section {
            LabeledContent("Sites protégés par Cloudflare") {
                Text("ouverts par le navigateur intégré (moteur de Safari)").foregroundStyle(.secondary)
            }
            HStack {
                TextField("FlareSolverr (facultatif)", text: $model.flareSolverrAddress, prompt: Text("localhost:8191"))
                Button("Tester") { runCheck() }.disabled(model.flareSolverrAddress.trimmingCharacters(in: .whitespaces).isEmpty || checking)
                if checking { ProgressView().controlSize(.small) }
            }
            if let c = check ?? model.flareSolverrProblem.map({ "✗ " + $0 + " Les sites protégés passent quand même par le navigateur intégré." }) {
                Text(c).font(.caption).foregroundStyle(c.hasPrefix("✓") ? Color.secondary : Color.orange)
                    .fixedSize(horizontal: false, vertical: true)
            }
            LabeledContent("DNS de secours") {
                Text(model.dnsHosts.isEmpty ? "Cloudflare, puis Google : seulement si le DNS du Mac ne trouve pas un site"
                     : "utilisé pour " + model.dnsHosts.keys.sorted().joined(separator: ", "))
                    .foregroundStyle(.secondary).multilineTextAlignment(.trailing)
            }
        } header: {
            Text("Accès aux sites")
        } footer: {
            Text("Rien à installer : un site protégé est ouvert par le moteur de Safari, dans une fenêtre invisible. S'il demande de cocher « Je suis humain », la source le dit avec un bouton « Ouvrir la vérification » : un clic, et c'est retenu. FlareSolverr, si tu en as un, est essayé d'abord. Une source qui échoue 3 fois de suite est mise de côté un moment, puis revérifiée toute seule ; les définitions des sites sont remises à jour chaque semaine, et dès qu'un site ne répond plus.")
                .foregroundStyle(.secondary).multilineTextAlignment(.leading).frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private func runCheck() {
        guard let f = FlareSolverr(address: model.flareSolverrAddress, timeout: 8) else { return }
        checking = true
        check = nil
        Task {
            do {
                let v = try await f.check()
                check = "✓ FlareSolverr \(v) répond : il est essayé en premier pour les sites protégés."
                model.flareSolverrProblem = nil
            } catch {
                check = "✗ " + error.localizedDescription + " Les sites protégés passent quand même par le navigateur intégré."
            }
            checking = false
        }
    }
}

/// Sous un résultat de recherche : les sites qui attendent un clic « Je suis humain » (avec le bouton), et les bonnes
/// nouvelles du moment (source qui répond de nouveau, définition mise à jour).
struct SourceActions: View {
    var retry: (() -> Void)?
    @ObservedObject private var model = TrackerModel.shared
    @ObservedObject private var solver = WebSolver.shared

    var body: some View {
        if !solver.waitingHuman.isEmpty || !model.notices.isEmpty {
            VStack(alignment: .leading, spacing: 6) {
                ForEach(solver.waitingHuman.sorted(), id: \.self) { h in
                    HStack(spacing: 10) {
                        Image(systemName: "hand.tap.fill").foregroundStyle(.orange)
                        Text("\(h) demande de cocher « Je suis humain » avant de répondre.")
                            .fixedSize(horizontal: false, vertical: true)
                        Button("Ouvrir la vérification") { solver.showChallenge(h) { retry?() } }
                            .buttonStyle(.borderedProminent).controlSize(.small)
                    }
                }
                ForEach(model.notices, id: \.self) { n in
                    Label(n, systemImage: "checkmark.circle.fill").foregroundStyle(.green)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .font(.system(size: 12))
        }
    }
}
