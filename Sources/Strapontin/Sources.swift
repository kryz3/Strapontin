import StrapontinCore
import SwiftUI

/// D'où peut venir la vidéo d'un titre : un fichier téléchargé, ou une version en streaming. Toujours dans cet
/// ordre (la meilleure d'abord) ; la reprise est celle du titre, quelle que soit la source choisie.
struct SourceOption: Identifiable, Hashable {
    enum Kind: Hashable { case file(String), stream(String) }
    var kind: Kind
    /// « Fichier téléchargé · Film.2024.MULTi.1080p.WEB.x264-GRP.mkv », « Streaming · VOSTFR ».
    var label: String
    var id: String { switch kind { case .file(let p): "f:" + p; case .stream(let u): "s:" + u } }
    var isFile: Bool { if case .file = kind { return true }; return false }
    /// Le mot du bouton : « Fichier » ou « Streaming ».
    var short: String { isFile ? "Fichier" : "Streaming" }
    var icon: String { isFile ? "internaldrive" : "play.tv" }
}

@MainActor
enum Sources {
    /// « Full HD · MULTI » d'après un nom de fichier ou de version (rien si on ne sait pas).
    static func detail(_ name: String) -> String {
        let d = IPTVVOD.sourceLabel(name)
        return d == "Standard" ? "" : d
    }

    /// Les sources connues tout de suite (sans réseau) : fichiers, versions en streaming déjà chargées.
    static func now(_ k: TitleKey, titles: [String], year: Int?) -> [SourceOption] {
        // le vrai nom du fichier, tel quel : on sait ce qu'on lit (pas un « Full HD » deviné)
        var out: [SourceOption] = Watch.files(k).map { f in
            SourceOption(kind: .file(f.path), label: "Fichier téléchargé · " + f.fileName)
        }
        switch k.kind {
        case .movie:
            for r in IPTVVOD.find(.movie, tmdbId: k.tmdbId, titles: titles, year: year) {
                if let u = IPTVStore.shared.url(of: r) { out.append(SourceOption(kind: .stream(u), label: streamLabel(r.name))) }
            }
        case .tv:
            guard let e = k.episode else { break }
            let s = SeriesStreams.of(k.tmdbId)
            for r in s.refs {
                if let ep = IPTVStore.shared.episodes[r.id]?.first(where: { $0.season == e.season && $0.episode == e.episode }) {
                    out.append(SourceOption(kind: .stream(ep.url), label: streamLabel(r.name)))
                }
            }
        }
        return arrange(dedupe(out), key: k)
    }

    /// Fichier d'abord (s'il est téléchargé), sauf si on a choisi le streaming pour ce titre ; les versions en
    /// streaming dans l'ordre de Mes préférences (langue, puis qualité), celle choisie pour ce titre en tête.
    static func arrange(_ list: [SourceOption], key k: TitleKey) -> [SourceOption] {
        let prefs = MyPrefs.shared
        let c = prefs.choice(k.mediaKey)
        let files = list.filter(\.isFile)
        let streams = StreamRank.order(list.filter { !$0.isFile }, name: \.label, label: { versionLabel($0.label) },
                                       language: prefs.language(k.mediaKey), quality: prefs.quality(k.mediaKey),
                                       pinned: c?.streamVersion)
        return c?.source == .stream ? streams + files : files + streams
    }

    /// « Full HD · VOSTFR » : ce qui distingue une version en streaming (sans le numéro ajouté aux doublons).
    static func versionLabel(_ label: String) -> String {
        var l = label.replacingOccurrences(of: "Streaming", with: "").trimmingCharacters(in: .whitespaces)
        if l.hasPrefix("·") { l = String(l.dropFirst()).trimmingCharacters(in: .whitespaces) }
        if let r = l.range(of: #" \(\d+\)$"#, options: .regularExpression) { l.removeSubrange(r) }
        return l
    }

    /// Un choix fait à la main (menu « Lire depuis », colonne Source du lecteur) est retenu pour le titre.
    static func remember(_ o: SourceOption, key k: TitleKey, among list: [SourceOption]) {
        guard list.count > 1 else { return }
        let hasFile = list.contains(where: \.isFile)
        MyPrefs.shared.update(k.mediaKey) { c in
            if o.isFile {
                c.source = nil; c.streamVersion = nil
            } else {
                // le streaming quand un fichier existe : on le retient ; sinon seule la version compte
                c.source = hasFile ? .stream : c.source
                c.streamVersion = versionLabel(o.label).isEmpty ? nil : versionLabel(o.label)
            }
        }
    }

    /// Toutes les sources, en chargeant au besoin les épisodes de chaque version de la série.
    static func all(_ k: TitleKey, titles: [String], year: Int?) async -> [SourceOption] {
        if k.kind == .tv, let e = k.episode {
            let s = SeriesStreams.of(k.tmdbId)
            await s.load(tmdbId: k.tmdbId, titles: titles, year: year)
            for r in s.refs { _ = await s.episode(season: e.season, episode: e.episode, in: r) }
        }
        return now(k, titles: titles, year: year)
    }

    static func streamLabel(_ name: String) -> String {
        let d = detail(name)
        return "Streaming" + (d.isEmpty ? "" : " · \(d)")
    }

    private static func dedupe(_ list: [SourceOption]) -> [SourceOption] {
        var seen = Set<String>()
        // deux versions au même libellé : le nom du fournisseur ne dit rien à l'utilisateur, on numérote
        var count: [String: Int] = [:]
        return list.filter { seen.insert($0.id).inserted }.map { o in
            count[o.label, default: 0] += 1
            var o = o
            if count[o.label]! > 1 { o.label += " (\(count[o.label]!))" }
            return o
        }
    }

    /// Lire ce titre depuis cette source, à la position du titre.
    static func play(_ o: SourceOption, key k: TitleKey, title: String) {
        switch o.kind {
        case .file(let path):
            guard let item = LibraryStore.shared.items.first(where: { $0.files.contains { $0.path == path } }),
                  let f = item.files.first(where: { $0.path == path }) else { return }
            StrapontinApp_play(item, f)
        case .stream(let url):
            IPTVVOD.play(url: url, mediaKey: k.mediaKey, title: title,
                         subtitle: k.episode == nil ? nil : PlayItem(stream: url, title: title, key: k).subtitle,
                         progressKey: Watch.streamKey(k))
        }
    }
}

/// Lecture d'un fichier de la bibliothèque à la position du titre (fonction globale `play` des vues).
@MainActor
private func StrapontinApp_play(_ item: LibraryItem, _ f: MediaFile) { play(item, from: f, resume: true) }

/// Le bouton « Lire » d'une fiche ou d'un épisode : la meilleure source d'un clic (le libellé dit laquelle), les
/// autres dans le menu à côté. Reprise au même endroit quelle que soit la source.
struct PlaySourceButton: View {
    let key: TitleKey
    let title: String
    var titles: [String] = []
    var year: Int?
    /// Petit bouton (liste d'épisodes) plutôt que la grande pastille des fiches.
    var compact = false
    @ObservedObject private var store = IPTVStore.shared
    @ObservedObject private var prefs = MyPrefs.shared
    @State private var options: [SourceOption] = []

    var body: some View {
        let list = options.isEmpty ? Sources.now(key, titles: titles.isEmpty ? [title] : titles, year: year)
            : Sources.arrange(options, key: key)   // un choix fait entre-temps pour ce titre
        if let best = list.first {
            let p = Watch.point(key)
            let verb = p?.inProgress == true ? "Reprendre" : (p?.watched == true ? "Revoir" : "Lire")
            HStack(spacing: compact ? 4 : 8) {
                if compact {
                    Button { Sources.play(best, key: key, title: title) } label: {
                        SmallPill(title: "\(verb) · \(best.short)", icon: p?.watched == true ? "arrow.counterclockwise" : "play.fill", filled: true)
                    }
                    .buttonStyle(.plain)
                } else {
                    PlayPill(title: "\(verb) · \(best.short)") { Sources.play(best, key: key, title: title) }
                        .help(best.label)
                }
                CastToTVMenu(play: { Sources.play(best, key: key, title: title) }, compact: compact)
                    .menuStyle(.button).buttonStyle(CircleButtonStyle())
                if list.count > 1 {
                    Menu {
                        Section("Lire depuis") {
                            ForEach(list) { o in
                                Button {
                                    Sources.remember(o, key: key, among: list)
                                    Sources.play(o, key: key, title: title)
                                } label: { Label(o.label, systemImage: o.icon) }
                            }
                        }
                    } label: {
                        Image(systemName: "chevron.down").font(.system(size: compact ? 10 : 13, weight: .bold))
                    }
                    .menuStyle(.button).menuIndicator(.hidden)
                    .buttonStyle(CircleButtonStyle())
                    .fixedSize()
                    .help("Choisir la source (\(list.count))")
                }
            }
            .task(id: key.id) { options = await Sources.all(key, titles: titles.isEmpty ? [title] : titles, year: year) }
        }
    }
}

/// « Catalogue en chargement… » tant que l'index des films et séries IPTV n'est pas chargé :
/// le bouton de lecture en streaming peut encore apparaître, on le dit plutôt que de laisser un trou.
struct CatalogLoadingPill: View {
    @ObservedObject private var store = IPTVStore.shared

    var body: some View {
        if store.configured, store.vodLookup.count == 0 {
            HStack(spacing: 8) {
                ProgressView().controlSize(.mini).tint(.white)
                Text("Catalogue en chargement…" + (store.vodProgress.map { " \(Int($0 * 100)) %" } ?? ""))
                    .font(.system(size: 13, weight: .medium).monospacedDigit())
            }
            .foregroundStyle(.white.opacity(0.75))
            .padding(.horizontal, 14).padding(.vertical, 8)
            .background(.ultraThinMaterial, in: Capsule())
            .help("Le catalogue des films et séries en streaming se charge : le bouton de lecture apparaîtra s'il y a ce titre.")
        }
    }
}
