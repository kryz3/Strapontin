import StrapontinCore
import SwiftUI

/// La fiche d'une série, qu'on l'ait ou non : une seule page, pour que rien ne saute quand le premier épisode arrive.
/// En-tête, saisons, tous les épisodes avec leur état, saisons complètes, distribution.
struct SeriesFicheView: View {
    let tmdbId: Int
    @ObservedObject private var series: SeriesModel
    @ObservedObject private var tracker = TrackerModel.shared
    @ObservedObject private var downloads = DownloadsModel.shared
    @EnvironmentObject var store: LibraryStore
    @State private var showAllPacks = false
    /// Section « Saison N complète » : repliée par défaut quand la série se regarde en streaming (nil = réglage par défaut).
    @State private var packsOpen: Bool?
    @ObservedObject private var streams: SeriesStreams
    /// Taille de l'index IPTV : la fiche ouverte pendant son chargement (au lancement) recherche la série quand il arrive.
    @State private var vodCount = IPTVStore.shared.vodLookup.count

    init(tmdbId: Int) {
        self.tmdbId = tmdbId
        series = SeriesModel.of(tmdbId)
        streams = SeriesStreams.of(tmdbId)
    }

    /// Regardable en streaming : le téléchargement (et ses erreurs) passe au second plan.
    private var streamable: Bool { streams.ref != nil }

    /// Incrémenté pour faire défiler la page jusqu'aux versions de la saison complète.
    @State private var packsScroll = 0

    var body: some View {
        let item = store.item(id: series.key)
        ScrollViewReader { pageProxy in
        ScrollView {
            if let m = series.media ?? item?.media {
                let season = series.selected ?? 1
                let snap = series.snapshot(season)
                VStack(alignment: .leading, spacing: 44) {
                    hero(m, item, snap)
                    DownloadPanel(entryId: series.key, showFinished: false)
                    episodeList(m, item, snap)
                    if let item { otherFiles(item) }
                    if tracker.configured { packs(m, snap).id("packs") }
                    if let cast = m.cast, !cast.isEmpty { CastRow(cast: cast) }
                    SimilarShelf(kind: .tv, tmdbId: m.tmdbId)
                }
                .padding(.bottom, 60)
            } else if let e = series.loadFailed {
                ContentUnavailableView("Fiche indisponible", systemImage: "exclamationmark.triangle", description: Text(e))
                    .padding(.top, 120)
            } else {
                ProgressView().frame(maxWidth: .infinity).padding(.top, 200)
            }
        }
        .onChange(of: packsScroll) { _, _ in withAnimation { pageProxy.scrollTo("packs", anchor: .top) } }
        }
        .ignoresSafeArea(edges: .top)
        .background(Theme.background)
        .task { await series.load() }
        .onReceive(IPTVStore.shared.$vodLookup.map(\.count).removeDuplicates()) { vodCount = $0 }
        .task(id: "\(series.media?.title ?? "")|\(vodCount)") {
            if let m = series.media ?? item?.media {
                await SeriesStreams.of(tmdbId).load(tmdbId: tmdbId, titles: [m.title, m.originalTitle ?? ""], year: m.year)
            }
        }
        .task(id: series.selected) {
            if let s = series.selected { series.show(season: s) }
        }
    }

    // MARK: en-tête

    private func hero(_ m: Media, _ item: LibraryItem?, _ snap: SeriesModel.Snapshot) -> some View {
        GeometryReader { geo in
            ZStack(alignment: .bottomLeading) {
                Group {
                    if m.backdropPath == nil {
                        LinearGradient(colors: [Color(white: 0.2), Theme.background], startPoint: .top, endPoint: .bottom)
                    } else if item != nil {
                        LocalImage(url: store.backdropURL(m))
                    } else {
                        RemoteImage(url: TMDbClient.imageURL(m.backdropPath, size: "w1280"))
                    }
                }
                .frame(width: geo.size.width, height: geo.size.height).clipped()
                HeroShade()

                VStack(alignment: .leading, spacing: 14) {
                    LogoOrTitle(logoPath: m.logoPath, title: m.title, maxWidth: 480, maxHeight: 160, fontSize: 52)
                    if let item {
                        MetaLine(item: item)
                    } else {
                        HStack(spacing: 8) {
                            Text((["Série", m.year.map(String.init)].compactMap { $0 } + m.genres.prefix(3)).joined(separator: " · "))
                            if let c = m.certification { SpecBadge(text: c) }
                            if let r = m.imdbRating ?? m.rating.map({ String(format: "%.1f", $0) }) { Text("★ \(r)") }
                        }
                        .font(.system(size: 14, weight: .medium)).foregroundStyle(.white.opacity(0.75))
                    }
                    if let t = m.tagline, !t.isEmpty {
                        Text(t).font(.system(size: 14, weight: .medium).italic()).foregroundStyle(.white.opacity(0.7))
                    }
                    if let o = m.overview, !o.isEmpty {
                        Text(o).font(.system(size: 14)).lineSpacing(3).foregroundStyle(.white.opacity(0.85))
                            .lineLimit(4).frame(maxWidth: 560, alignment: .leading)
                    }
                    HStack(spacing: 12) {
                        if let item {
                            LibraryItemButtons(item: item)
                        } else {
                            notOwnedActions(m, snap)
                        }
                    }
                    .padding(.top, 8)
                    TitleChoiceSummary(key: m.key, kind: .tv)
                    if let e = tracker.grabErrors[series.key] {
                        Label("Téléchargement impossible : \(e)", systemImage: "exclamationmark.triangle.fill")
                            .font(.system(size: 13)).foregroundStyle(.orange).lineLimit(2)
                    }
                }
                .padding(.horizontal, Theme.margin)
                .padding(.bottom, 40)
            }
        }
        .frame(height: 620)
    }

    /// L'épisode à lancer sans fichier : celui d'« À suivre » s'il y en a un, sinon le premier disponible en streaming.
    private func playableEpisode(_ m: Media) -> TitleKey? {
        if let e = ContinueWatching.entries(kind: .tv).first(where: { $0.key.mediaKey == m.key }) { return e.key }
        let s = SeriesStreams.of(m.tmdbId)
        guard let r = s.ref, let first = IPTVStore.shared.episodes[r.id]?.filter({ $0.season > 0 }).min(by: { ($0.season, $0.episode) < ($1.season, $1.episode) })
        else { return nil }
        return TitleKey(.tv, m.tmdbId, EpisodeKey(first.season, first.episode))
    }

    @ViewBuilder
    private func notOwnedActions(_ m: Media, _ snap: SeriesModel.Snapshot) -> some View {
        // une série regardable en streaming : Lecture d'abord, comme pour un film (l'épisode à suivre, sinon le premier)
        let next = playableEpisode(m)
        if let k = next {
            PlaySourceButton(key: k, title: m.title, titles: [m.title, m.originalTitle ?? ""], year: m.year)
        } else {
            CatalogLoadingPill()
        }
        MyListButton(media: m)
        if let e = downloads.entry(for: series.key), !e.isDone {
            DownloadPill(progress: e.progress, label: [e.seasonLabel, e.statusLine].filter { !$0.isEmpty }.joined(separator: " · "))
        } else if tracker.pending.contains(series.key) {
            DownloadPill(progress: nil, label: "Envoi au téléchargement…")
        }
        if !tracker.configured, next == nil {
            SettingsButton(tab: .indexer) {
                Label("Configurer les téléchargements", systemImage: "gearshape").font(.system(size: 15, weight: .semibold))
                    .padding(.horizontal, 22).padding(.vertical, 11)
                    .background(.ultraThinMaterial, in: Capsule()).overlay(Capsule().stroke(.white.opacity(0.15)))
            }
            .buttonStyle(.plain)
        } else if tracker.configured, next == nil {
            // rien à lire : télécharger la saison est l'action principale de la fiche ; sinon, elle est dans la barre de saison
            if series.loadingReleases.contains(snap.season), series.releases[snap.season] == nil {
                ProgressView().controlSize(.small)
            }
            SeasonActions(series: series, snap: snap, prominent: true)
        }
    }

    @ViewBuilder
    private func followButton(_ m: Media) -> some View {
        if tracker.isFollowed(m) {
            // suivie : qualité propre à la série, ou arrêter le suivi
            Menu {
                Picker("Qualité des nouveaux épisodes", selection: Binding(get: { tracker.quality(for: m.key) },
                                                                          set: { tracker.setQuality($0, for: m.key) })) {
                    Text("Comme mes préférences (\(MyPrefs.shared.mine.quality.rawValue))").tag(QualityChoice?.none)
                    ForEach(QualityChoice.allCases) { Text($0.rawValue).tag(QualityChoice?.some($0)) }
                }
                TitleChoiceMenu(key: m.key, kind: .tv)
                Divider()
                Button("Ne plus suivre") { tracker.unfollow(m.key) }
            } label: {
                Image(systemName: "bell.fill").font(.system(size: 15, weight: .bold)).foregroundStyle(.white)
                    .frame(width: 42, height: 42).background(.ultraThinMaterial, in: Circle())
                    .overlay(Circle().stroke(.white.opacity(0.15)))
            }
            .menuStyle(.button).buttonStyle(.plain).menuIndicator(.hidden).fixedSize()
            .help("Suivie : les nouveaux épisodes arrivent tout seuls")
        } else {
            Menu {
                Button("Suivre les nouveaux épisodes") { tracker.follow(m, backfill: false) }
                Button("Tout télécharger, puis suivre") { tracker.follow(m, backfill: true) }
                Divider()
                TitleChoiceMenu(key: m.key, kind: .tv)
            } label: {
                Image(systemName: "bell").font(.system(size: 15, weight: .bold)).foregroundStyle(.white)
                    .frame(width: 42, height: 42).background(.ultraThinMaterial, in: Circle())
                    .overlay(Circle().stroke(.white.opacity(0.15)))
            }
            .menuStyle(.button).buttonStyle(.plain).menuIndicator(.hidden).fixedSize().help("Suivre")
        }
    }

    // MARK: épisodes

    /// Épisodes déjà diffusés d'une saison (ceux qu'on peut avoir vus).
    private func aired(_ season: Int) -> [Int] {
        let today = SeriesModel.today()
        let infos = series.episodes[season] ?? [:]
        let own = Set(series.files.filter { $0.season == season }.compactMap(\.episode))
        return Set(infos.keys).union(own).filter { e in
            own.contains(e) || (infos[e]?.airDate).map { !$0.isEmpty && $0 <= today } ?? false
        }.sorted()
    }

    private func seasonName(_ s: Int) -> String { s == 0 ? "les épisodes spéciaux" : "la saison \(s)" }

    /// « Marquer la saison comme vue » : les épisodes déjà sortis de la saison.
    @ViewBuilder private func seasonWatchButton(_ season: Int, _ watched: Set<EpisodeKey>) -> some View {
        let list = aired(season)
        let seen = !list.isEmpty && list.allSatisfy { watched.contains(EpisodeKey(season, $0)) }
        Button(seen ? "Marquer \(seasonName(season)) comme non vue" : "Marquer \(seasonName(season)) comme vue") {
            Watch.setSeasonWatched(tmdbId: series.tmdbId, season: season, episodes: list, !seen)
        }
        .disabled(list.isEmpty)
    }

    /// Un onglet de saison : son nom, et ce qu'on en a vu (trait sous le nom, coche quand elle est finie).
    private func seasonTab(_ s: Int, selected: Bool, _ watched: Set<EpisodeKey>) -> some View {
        let list = aired(s)
        let seen = list.filter { watched.contains(EpisodeKey(s, $0)) }.count
        let done = !list.isEmpty && seen == list.count
        return Button { series.selected = s } label: {
            VStack(alignment: .leading, spacing: 7) {
                HStack(spacing: 6) {
                    Text(s == 0 ? "Épisodes spéciaux" : "Saison \(s)").font(.system(size: 18, weight: .bold))
                    if done { Image(systemName: "checkmark.circle.fill").font(.system(size: 13, weight: .semibold)) }
                }
                .foregroundStyle(selected ? Color.white : Color.white.opacity(0.4))
                GeometryReader { g in
                    ZStack(alignment: .leading) {
                        Capsule().fill(.white.opacity(selected ? 0.16 : 0.08))
                        Capsule().fill(Theme.gold.opacity(selected ? 1 : 0.55))
                            .frame(width: list.isEmpty ? 0 : g.size.width * Double(seen) / Double(list.count))
                    }
                }
                .frame(height: 3)
                .opacity(seen > 0 || selected ? 1 : 0)
            }
            .fixedSize(horizontal: true, vertical: false)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(list.isEmpty ? "" : "\(seen) sur \(list.count) épisodes vus")
    }

    /// Sous les onglets : où on en est dans la saison, et tout ce qu'on peut faire d'elle.
    @ViewBuilder
    private func seasonBar(_ item: LibraryItem?, _ snap: SeriesModel.Snapshot, _ watched: Set<EpisodeKey>) -> some View {
        let list = aired(snap.season)
        let seen = list.filter { watched.contains(EpisodeKey(snap.season, $0)) }.count
        let coming = snap.numbers.count - list.count
        let done = !list.isEmpty && seen == list.count
        // l'en-tête porte déjà « Télécharger la saison » quand c'est la seule chose à faire
        let heroHasActions = item == nil && playableEpisodeKey == nil
        HStack(spacing: 12) {
            if !snap.numbers.isEmpty {
                Text([ "\(snap.numbers.count) épisode\(snap.numbers.count > 1 ? "s" : "")",
                       seen == 0 ? nil : (done ? "tous vus" : "\(seen) vu\(seen > 1 ? "s" : "")"),
                       coming > 0 ? "\(coming) à venir" : nil ].compactMap { $0 }.joined(separator: " · "))
                    .font(.system(size: 13, weight: .medium)).foregroundStyle(.secondary)
                    .fixedSize()
                Button {
                    Watch.setSeasonWatched(tmdbId: series.tmdbId, season: snap.season, episodes: list, !done)
                } label: {
                    SmallPill(title: done ? "Vue" : "Marquer comme vue", icon: done ? "checkmark.circle.fill" : "checkmark.circle", filled: false)
                }
                .buttonStyle(.plain).disabled(list.isEmpty)
                .help(done ? "Saison vue : cliquer pour la marquer comme non vue" : "Marquer les \(list.count) épisodes diffusés comme vus")
            }
            if tracker.configured, !heroHasActions {
                SeasonActions(series: series, snap: snap, prominent: false)
                // des saisons complètes, mais aucune ne suit les préférences : on les montre plutôt que rien
                if !snap.plan.offerPack, !snap.busy, !snap.packs.isEmpty, snap.plan.missing.isEmpty {
                    Button {
                        withAnimation { packsOpen = true }
                        packsScroll += 1
                    } label: { SmallPill(title: "Télécharger la saison…", icon: "arrow.down", filled: false) }
                    .buttonStyle(.plain)
                    .help("\(snap.packs.count) versions trouvées, aucune ne suit tes préférences (langue, qualité, taille) : choisis-en une")
                }
                if let e = series.releaseErrors[snap.season] {
                    HStack(spacing: 6) {
                        Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange)
                        Text("Versions introuvables").foregroundStyle(.secondary)
                        Button("Réessayer") { series.show(season: snap.season) }.buttonStyle(.link)
                    }
                    .font(.system(size: 12)).help(e)
                }
                if series.loadingReleases.contains(snap.season), series.releases[snap.season] == nil {
                    HStack(spacing: 6) {
                        ProgressView().controlSize(.small)
                        Text("Recherche des versions…").font(.system(size: 12)).foregroundStyle(.secondary)
                    }
                }
            }
            Spacer(minLength: 0)
            Menu {
                seasonWatchButton(snap.season, watched)
                if tracker.configured {
                    Divider()
                    Button("Choisir la version de la saison complète…") {
                        withAnimation { packsOpen = true }
                        packsScroll += 1
                    }
                    Button("Relancer la recherche des versions") { series.show(season: snap.season) }
                }
            } label: {
                Image(systemName: "ellipsis").font(.system(size: 14, weight: .bold)).frame(width: 34, height: 34)
                    .background(.white.opacity(0.13), in: Circle())
            }
            .menuStyle(.button).buttonStyle(.plain).menuIndicator(.hidden).fixedSize()
            .help("Autres actions sur \(seasonName(snap.season))")
        }
        .padding(.horizontal, Theme.margin)
    }

    private var playableEpisodeKey: TitleKey? { (series.media).flatMap(playableEpisode) }

    private func episodeList(_ m: Media, _ item: LibraryItem?, _ snap: SeriesModel.Snapshot) -> some View {
        let watched = Watch.watchedEpisodes(tmdbId: series.tmdbId)
        return VStack(alignment: .leading, spacing: 16) {
            ScrollViewReader { proxy in
            ScrollView(.horizontal, showsIndicators: false) {
                HStack(alignment: .top, spacing: 26) {
                    ForEach(series.seasons, id: \.self) { s in
                        seasonTab(s, selected: s == snap.season, watched)
                            .id(s)
                            .contextMenu { seasonWatchButton(s, watched) }
                    }
                }
                .padding(.horizontal, Theme.margin)
            }
            // beaucoup de saisons : celle qu'on regarde reste visible
            .onChange(of: snap.season) { _, s in withAnimation { proxy.scrollTo(s) } }
            .onAppear {
                let s = snap.season
                if series.seasons.count > 8 { DispatchQueue.main.async { proxy.scrollTo(s) } }
            }
            }

            seasonBar(item, snap, watched)
            // en streaming, l'échec de la recherche de téléchargements ne gêne pas : il est dit, discrètement, dans « Saison N complète »
            if !streamable, item == nil, playableEpisodeKey == nil, let e = series.releaseErrors[snap.season] {
                HStack(spacing: 10) {
                    Label("Recherche des versions : \(e)", systemImage: "exclamationmark.triangle.fill").foregroundStyle(.orange).lineLimit(2)
                    Button("Réessayer") { series.show(season: snap.season) }.buttonStyle(.link)
                }
                .font(.system(size: 13)).padding(.horizontal, Theme.margin)
            }

            if snap.numbers.isEmpty {
                HStack(spacing: 10) {
                    if series.episodes[snap.season] == nil || series.loadingEpisodes.contains(snap.season) {
                        ProgressView().controlSize(.small)
                    } else {
                        Text("Pas d'épisodes connus pour cette saison.").foregroundStyle(.secondary)
                        Button("Réessayer") { series.reloadEpisodes(snap.season) }.buttonStyle(.link)
                    }
                }
                .padding(.horizontal, Theme.margin)
            }
            LazyVStack(spacing: 4) {
                ForEach(snap.numbers, id: \.self) { e in
                    EpisodeRow(series: series, media: m, item: item, snap: snap, episode: e)
                }
            }
            .padding(.horizontal, Theme.margin - 12)
        }
    }

    /// Fichiers de la série sans numéro d'épisode : ils restent lisibles.
    @ViewBuilder
    private func otherFiles(_ item: LibraryItem) -> some View {
        let others = item.files.filter { $0.season == nil || $0.episode == nil }
        if !others.isEmpty {
            Shelf(title: "Autres fichiers") { ForEach(others) { EpisodeCard(item: item, file: $0) } }
        }
    }

    // MARK: saisons complètes

    private func packs(_ m: Media, _ snap: SeriesModel.Snapshot) -> some View {
        VStack(alignment: .leading, spacing: 14) {
            let open = packsOpen ?? !streamable
            HStack(alignment: .firstTextBaseline, spacing: 16) {
                let title = snap.season == 0 ? "Spéciaux au complet : versions" : "Saison \(snap.season) complète : versions"
                if streamable || packsOpen != nil {
                    Button { withAnimation { packsOpen = !open } } label: {
                        Label(title, systemImage: open ? "chevron.down" : "chevron.right").font(Theme.display(27))
                    }
                    .buttonStyle(.plain)
                } else {
                    Text(title).font(Theme.display(27))
                }
                if !snap.packs.isEmpty {
                    Text("\(snap.packs.count)").font(.system(size: 17, weight: .semibold)).foregroundStyle(.secondary)
                }
                if series.loadingReleases.contains(snap.season) { ProgressView().controlSize(.small) }
                Spacer()
                NavigationLink(value: "tracker") { Text("Chercher d'autres versions…").font(.system(size: 12)) }
                    .buttonStyle(.link)
                    .simultaneousGesture(TapGesture().onEnded { tracker.searchContext = m })
            }
            if streamable, let e = series.releaseErrors[snap.season] {
                HStack(spacing: 8) {
                    Text("Recherche des versions : \(e)").lineLimit(2)
                    Button("Réessayer") { series.show(season: snap.season) }.buttonStyle(.link)
                }
                .font(.system(size: 12)).foregroundStyle(.secondary)
            }
            if open {
            if series.releases[snap.season] != nil, snap.packs.isEmpty {
                Text("Pas de saison complète à télécharger.").foregroundStyle(.secondary)
            } else if snap.busy, !snap.packs.isEmpty {
                Text("Cette saison télécharge déjà : la reprendre en entier ferait des doublons.")
                    .font(.system(size: 13)).foregroundStyle(.secondary)
            }
            VStack(spacing: 2) {
                ForEach(Array(snap.packs.prefix(showAllPacks ? snap.packs.count : 4).enumerated()), id: \.element.id) { i, r in
                    ReleaseRow(release: r, recommended: i == 0 && r.score != nil, sent: tracker.isSent(r),
                               blocked: snap.busy ? "Cette saison est déjà en téléchargement." : nil,
                               firstOther: RankedRelease.isFirstOther(snap.packs, i)) {
                        tracker.grab(r, media: m)
                    }
                }
            }
            if snap.packs.count > 4 {
                Button(showAllPacks ? "Moins de versions" : "Afficher les \(snap.packs.count) versions") {
                    withAnimation { showAllPacks.toggle() }
                }
                .buttonStyle(.link).font(.system(size: 13, weight: .medium))
            }
            }
        }
        .padding(.horizontal, Theme.margin)
    }
}

/// « Télécharger la saison » et « Télécharger les N épisodes manquants », dans l'ordre qui convient.
struct SeasonActions: View {
    @ObservedObject var series: SeriesModel
    let snap: SeriesModel.Snapshot
    /// true : l'action principale est la grosse pilule blanche de l'en-tête.
    let prominent: Bool

    var body: some View {
        if snap.plan.missingFirst {
            missing(first: true)
            pack(first: false)
        } else {
            pack(first: true)
            missing(first: !snap.plan.offerPack)
        }
    }

    @ViewBuilder private func pack(first: Bool) -> some View {
        if snap.plan.offerPack {
            button(snap.season == 0 ? "Télécharger les spéciaux" : "Télécharger la saison \(snap.season)", first: first,
                   help: snap.packs.first { $0.score != nil }?.item.releaseName ?? "") { series.downloadSeason(snap.season) }
        }
    }

    @ViewBuilder private func missing(first: Bool) -> some View {
        if !snap.plan.missing.isEmpty {
            let n = snap.plan.missing.count
            button(n > 1 ? "Télécharger les \(n) épisodes manquants" : "Télécharger l'épisode \(snap.plan.missing[0])", first: first,
                   help: "Épisodes " + snap.plan.missing.map(String.init).joined(separator: ", ")) { series.downloadMissing(snap.season) }
        }
    }

    @ViewBuilder
    private func button(_ title: String, first: Bool, help: String, action: @escaping () -> Void) -> some View {
        if prominent && first {
            PlayPill(title: title, icon: "arrow.down", action: action).help(help)
        } else {
            Button(action: action) { SmallPill(title: title, icon: "arrow.down", filled: first) }
                .buttonStyle(.plain).help(help)
        }
    }
}

/// Une ligne d'épisode : le clic ouvre sa fiche, le bouton de droite fait l'action de son état.
struct EpisodeRow: View {
    @ObservedObject var series: SeriesModel
    let media: Media
    let item: LibraryItem?
    let snap: SeriesModel.Snapshot
    let episode: Int
    @ObservedObject private var tracker = TrackerModel.shared
    @State private var hover = false

    @ObservedObject private var store = IPTVStore.shared
    private var status: EpisodeStatus { snap.statuses[episode] ?? .unknown }

    private func streamKey(_ v: VODEpisode) -> String { Watch.streamKey(titleKey) }
    private var titleKey: TitleKey { TitleKey(.tv, series.tmdbId, EpisodeKey(snap.season, episode)) }
    private var watchPoint: WatchPoint? { Watch.point(titleKey) }

    private func streamTitle(_ v: VODEpisode) -> String {
        let p = IPTVStore.shared.progress[streamKey(v)]
        return p.map { $0[0] > 30 && $0[0] < $0[1] * 0.95 } ?? false ? "Reprendre en streaming" : "Streaming"
    }

    private func playStream(_ v: VODEpisode) {
        IPTVVOD.play(url: v.url, mediaKey: series.key, title: media.title,
                     subtitle: PlayItem(stream: v.url, title: media.title, key: titleKey).subtitle, progressKey: streamKey(v))
    }
    private var file: MediaFile? { snap.files[episode] }
    private var streamable: Bool { SeriesStreams.of(series.tmdbId).episode(season: snap.season, episode: episode) != nil }
    private var link: String { EpisodeLink.value(series.tmdbId, snap.season, episode) }

    var body: some View {
        HStack(spacing: 18) {
            NavigationLink(value: link) {
                HStack(spacing: 18) {
                    thumbnail
                    text
                    Spacer(minLength: 12)
                }
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            // une seule action principale : lire si on peut, sinon télécharger ; le téléchargement d'un épisode qu'on peut
            // déjà lire est un petit bouton rond à côté
            HStack(spacing: 10) {
                if playable {
                    downloadControl
                    PlaySourceButton(key: titleKey, title: media.title, titles: [media.title, media.originalTitle ?? ""], year: media.year, compact: true)
                } else {
                    trailing
                }
            }
            .frame(width: 250, alignment: .trailing)
        }
        .padding(12)
        .background(RoundedRectangle(cornerRadius: 14, style: .continuous).fill(.white.opacity(hover ? 0.07 : 0)))
        .onHover { h in withAnimation(.easeOut(duration: 0.15)) { hover = h } }
        .contextMenu {
            let sources = Sources.now(titleKey, titles: [media.title, media.originalTitle ?? ""], year: media.year)
            if !sources.isEmpty {
                Section("Lire depuis") {
                    ForEach(sources) { o in
                        Button { Sources.play(o, key: titleKey, title: media.title) } label: { Label(o.label, systemImage: o.icon) }
                    }
                }
            }
            let seen = watchPoint?.watched == true
            Button(seen ? "Marquer comme non vu" : "Marquer comme vu") { Watch.setWatched(titleKey, !seen) }
            if case .available = status, series.recommended(episode, snap) != nil {
                Divider()
                Button("Télécharger cet épisode") { series.downloadEpisode(season: snap.season, episode: episode) }
            }
        }
    }

    /// Lisible maintenant : fichier ou streaming.
    private var playable: Bool {
        if case .owned = status { return true }
        return streamable
    }

    /// À côté de « Lire » : télécharger aussi l'épisode, ou où en est son téléchargement.
    @ViewBuilder private var downloadControl: some View {
        switch status {
        case let .downloading(hash, p, phase, inPack):
            Button {
                let d = DownloadsModel.shared
                phase == .paused || phase == .error ? d.resume([hash]) : d.pause([hash])
            } label: { ProgressRing(progress: p, phase: phase, size: 30) }
                .buttonStyle(.plain)
                .help((phase == .downloading ? "Téléchargement : \(Int(p * 100)) %" : phase.label) + (inPack ? " (avec la saison)" : "")
                      + (phase == .paused || phase == .error ? " · cliquer pour reprendre" : " · cliquer pour mettre en pause"))
        case .sending, .arriving:
            ProgressView().controlSize(.small).help(status == .sending ? "Envoi au téléchargement…" : "Ajout à la bibliothèque…")
        case let .available(n):
            if series.recommended(episode, snap) != nil {
                Button { series.downloadEpisode(season: snap.season, episode: episode) } label: {
                    Image(systemName: "arrow.down").font(.system(size: 13, weight: .bold)).frame(width: 30, height: 30)
                        .background(.white.opacity(hover ? 0.2 : 0.11), in: Circle())
                }
                .buttonStyle(.plain)
                .help("Télécharger cet épisode (version recommandée parmi \(n)) ; clic sur la ligne pour choisir une autre version")
            }
        default:
            EmptyView()
        }
    }

    private var thumbnail: some View {
        let info = series.info(snap.season, episode)
        let still = info?.stillPath ?? file?.stillPath
        return ZStack {
            Color(white: 0.15)
            if let still {
                RemoteImage(url: TMDbClient.imageURL(still, size: "w780"))
            } else if media.backdropPath != nil {
                RemoteImage(url: TMDbClient.imageURL(media.backdropPath, size: "w780")).opacity(0.35)
            }
        }
        .frame(width: 224, height: 126)
        .overlay {
            if case let .downloading(_, p, phase, _) = status {
                ZStack {
                    Color.black.opacity(0.45)
                    VStack(spacing: 6) {
                        ProgressRing(progress: p, phase: phase, size: 40)
                        Text(phase == .downloading ? "\(Int(p * 100)) %" : phase.label)
                            .font(.system(size: 11, weight: .semibold)).monospacedDigit().foregroundStyle(.white)
                    }
                }
            }
        }
        .overlay(alignment: .bottom) {
            // ce qu'on a regardé : trait rouge au ras du bas, comme partout ailleurs
            if let w = watchPoint, w.inProgress { WatchProgressBar(fraction: w.fraction) }
        }
        .overlay(alignment: .topTrailing) {
            if watchPoint?.watched == true {
                Image(systemName: "checkmark.circle.fill").font(.system(size: 17))
                    .foregroundStyle(.white, Color.black.opacity(0.55)).padding(7)
            }
        }
        .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
    }

    private var text: some View {
        let info = series.info(snap.season, episode)
        let meta = EpisodeText.meta(info)
        let overview = info?.overview ?? file?.episodeOverview ?? ""
        return VStack(alignment: .leading, spacing: 5) {
            Text(verbatim: "ÉPISODE \(episode)").font(.system(size: 10, weight: .heavy)).kerning(0.8).foregroundStyle(.secondary)
            Text(EpisodeText.title(info, file: file, episode: episode)).font(.system(size: 15, weight: .semibold)).lineLimit(1)
            if !meta.isEmpty { Text(meta).font(.system(size: 11, weight: .medium)).foregroundStyle(.secondary) }
            if !overview.isEmpty {
                Text(overview).font(.system(size: 12)).lineSpacing(2).foregroundStyle(.secondary).lineLimit(2)
                    .frame(maxWidth: 620, alignment: .leading)
            }
        }
    }

    @ViewBuilder private var trailing: some View {
        switch status {
        case .owned:
            PlaySourceButton(key: titleKey, title: media.title, titles: [media.title, media.originalTitle ?? ""], year: media.year, compact: true)
        case .sending:
            quiet("Envoi…", busy: true)
        case .arriving:
            quiet("Ajout à la bibliothèque…", busy: true)
        case let .downloading(hash, p, phase, inPack):
            HStack(spacing: 10) {
                VStack(alignment: .trailing, spacing: 3) {
                    Text(phase == .downloading ? "\(Int(p * 100)) %" : phase.label)
                        .font(.system(size: 13, weight: .semibold)).monospacedDigit()
                        .foregroundStyle(phase == .error ? Color.red : .white)
                    if inPack { Text("avec la saison").font(.system(size: 11)).foregroundStyle(.secondary) }
                }
                Button {
                    let d = DownloadsModel.shared
                    phase == .paused || phase == .error ? d.resume([hash]) : d.pause([hash])
                } label: { ProgressRing(progress: p, phase: phase) }
                    .buttonStyle(.plain)
                    .help(phase == .paused || phase == .error ? "Reprendre" : "Mettre en pause")
            }
        case let .available(n):
            VStack(alignment: .trailing, spacing: 6) {
                if series.recommended(episode, snap) != nil {
                    Button { series.downloadEpisode(season: snap.season, episode: episode) } label: {
                        SmallPill(title: "Télécharger", icon: "arrow.down", filled: false)
                    }
                    .buttonStyle(.plain).help("La version recommandée")
                }
                NavigationLink(value: link) {
                    Text(series.recommended(episode, snap) == nil ? "Choisir parmi \(n) version\(n > 1 ? "s" : "")"
                                                                  : "\(n) version\(n > 1 ? "s" : "")")
                        .font(.system(size: 11, weight: .medium)).foregroundStyle(.secondary).underline(hover)
                }
                .buttonStyle(.plain).help("Choisir une version")
            }
        case .inSeasonPack:
            quiet("Seulement en saison complète")
        case .upcoming:
            quiet(EpisodeText.date(series.info(snap.season, episode)?.airDate).map { "Diffusion le \($0)" } ?? "Pas encore diffusé")
        case .unavailable:
            quiet("Rien à télécharger")
        case .unknown:
            // regardable en streaming : la recherche de téléchargement (ratée ou en cours) n'a pas à occuper la place
            if streamable {
                quiet("")
            } else if store.configured, store.vodLookup.count == 0 {
                // catalogue IPTV pas encore chargé (lancement) : le bouton de streaming peut encore venir
                quiet("Catalogue en chargement…", busy: true)
            } else if !tracker.configured {
                quiet("")
            } else if series.releaseErrors[snap.season] != nil {
                quiet("Non vérifié")
            } else {
                quiet("", busy: true)
            }
        }
    }

    private func quiet(_ s: String, busy: Bool = false) -> some View {
        HStack(spacing: 8) {
            if busy { ProgressView().controlSize(.small) }
            Text(s).font(.system(size: 12)).foregroundStyle(.secondary).multilineTextAlignment(.trailing)
        }
    }
}

/// Progression de lecture d'une vignette : trait rouge au ras du bas (le téléchargement, lui, est un anneau).
struct WatchProgressBar: View {
    let fraction: Double
    var body: some View {
        GeometryReader { g in
            ZStack(alignment: .leading) {
                Rectangle().fill(.white.opacity(0.28))
                Rectangle().fill(Theme.gold).frame(width: g.size.width * min(1, max(0.03, fraction)))
            }
        }
        .frame(height: 4)
    }
}

struct SmallPill: View {
    let title: String
    let icon: String
    let filled: Bool

    var body: some View {
        Label(title, systemImage: icon).font(.system(size: 13, weight: .semibold)).lineLimit(1).fixedSize()
            .foregroundStyle(Color.white)
            .padding(.horizontal, 16).padding(.vertical, 8)
            .background(filled ? Theme.accent : Color.white.opacity(0.13), in: Capsule())
            .overlay { if filled { Capsule().strokeBorder(Theme.gold, lineWidth: 1) } }
            .contentShape(Capsule())
    }
}

/// Dégradés d'un en-tête : le bas fond dans la page, la gauche porte le texte.
struct HeroShade: View {
    var body: some View {
        ZStack {
            LinearGradient(colors: [.black.opacity(0.65), .clear], startPoint: .leading, endPoint: .init(x: 0.65, y: 0.5))
            LinearGradient(stops: [.init(color: .clear, location: 0.3), .init(color: Theme.background.opacity(0.9), location: 0.88),
                                   .init(color: Theme.background, location: 1)], startPoint: .top, endPoint: .bottom)
        }
        .allowsHitTesting(false)
    }
}

@MainActor
enum EpisodeText {
    private static let input: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyy-MM-dd"
        return f
    }()
    private static let output: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "fr_FR")
        f.dateFormat = "d MMM yyyy"
        return f
    }()

    static func date(_ iso: String?) -> String? {
        iso.flatMap { input.date(from: $0) }.map { output.string(from: $0) }
    }

    static func minutes(_ n: Int?) -> String? {
        n.map { $0 >= 60 ? "\($0 / 60) h \(String(format: "%02d", $0 % 60))" : "\($0) min" }
    }

    static func meta(_ info: EpisodeInfo?) -> String {
        [date(info?.airDate), minutes(info?.runtime)].compactMap { $0 }.joined(separator: " · ")
    }

    static func title(_ info: EpisodeInfo?, file: MediaFile?, episode: Int) -> String {
        for t in [info?.name, file?.episodeTitle] {
            if let t, !t.isEmpty { return t }
        }
        return "Épisode \(episode)"
    }
}
