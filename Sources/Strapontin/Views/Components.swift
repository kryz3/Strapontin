import AppKit
import StrapontinCore
import SwiftUI

/// Le thème de Strapontin, en un seul endroit : salle obscure et rouge velours des fauteuils.
enum Theme {
    /// Rouge velours : sélection, bouton principal, progression, pastilles. Texte blanc dessus : contraste 7:1.
    static let accent = Color(red: 0.70, green: 0.07, blue: 0.18)          // #B3122E
    /// Le même rouge, éclairci pour du texte ou une icône sur fond sombre (contraste AA ≥ 4.5:1).
    static let accentText = Color(red: 0.95, green: 0.36, blue: 0.43)      // #F25C6E
    /// Noir chaud de salle de cinéma (pas du noir pur).
    static let background = Color(red: 0.067, green: 0.055, blue: 0.063)   // #110E10
    /// Fond des pages : très léger dégradé, plus chaud en haut, comme la lumière de l'écran.
    static let backdrop = LinearGradient(colors: [Color(red: 0.11, green: 0.07, blue: 0.08), background],
                                         startPoint: .top, endPoint: UnitPoint(x: 0.5, y: 0.45))
    static let margin: CGFloat = 48
    static let corner: CGFloat = 12
    /// Laiton : filets du verre, progression, repères (« Loge »). Sur fond sombre : contraste 8:1.
    static let gold = Color(red: 0.788, green: 0.635, blue: 0.290)        // #C9A24A
    /// Ivoire : teinte du verre dépoli et texte doux.
    static let ivory = Color(red: 0.937, green: 0.902, blue: 0.847)       // #EFE6D8
    /// Bordeaux : fond chaud du verre (au lieu d'un gris délavé).
    static let bordeaux = Color(red: 0.165, green: 0.078, blue: 0.094)    // #2A1418
    /// Filet laiton des panneaux de verre.
    static let glassStroke = gold.opacity(0.38)
    /// Titres : Fraunces italique (embarquée, Resources/Fonts), sinon l'italique à empattements du système.
    static func display(_ size: CGFloat) -> Font { DisplayFont.font(size) }
}

/// Fraunces italique, police variable : graisse 400 et taille optique réglée sur la taille affichée.
/// Lue directement depuis le fichier de l'app, sans l'installer dans le système.
enum DisplayFont {
    private static let base: CTFontDescriptor? = {
        guard let url = Bundle.main.url(forResource: "Fraunces-Italic", withExtension: "ttf", subdirectory: "Fonts")
                ?? Bundle.main.url(forResource: "Fraunces-Italic", withExtension: "ttf"),
              let list = CTFontManagerCreateFontDescriptorsFromURL(url as CFURL) as? [CTFontDescriptor] else { return nil }
        return list.first
    }()
    private static var cache: [CGFloat: Font] = [:]

    private static func tag(_ s: String) -> NSNumber {
        NSNumber(value: s.unicodeScalars.reduce(UInt32(0)) { $0 << 8 | $1.value })
    }

    static func font(_ size: CGFloat) -> Font {
        if let f = cache[size] { return f }
        let f: Font
        if let base {
            let axes: [NSNumber: NSNumber] = [tag("wght"): 400, tag("opsz"): NSNumber(value: Double(min(max(size, 9), 144)))]
            let d = CTFontDescriptorCreateCopyWithAttributes(base, [kCTFontVariationAttribute: axes] as CFDictionary)
            f = Font(CTFontCreateWithFontDescriptor(d, size, nil))
        } else {
            f = .system(size: size, weight: .regular, design: .serif).italic()
        }
        cache[size] = f
        return f
    }
}

extension View {
    /// Verre « Loge » : matériau très fin teinté ivoire, filet de laiton, ombre portée douce.
    func logeGlass<S: InsettableShape>(_ shape: S, dark: Double = 0, warm: Double = 0.45) -> some View {
        self.background {
            ZStack {
                shape.fill(.ultraThinMaterial)
                shape.fill(Theme.bordeaux.opacity(warm))
                shape.fill(Theme.ivory.opacity(0.05))
                shape.fill(Color.black.opacity(dark))
            }
        }
        .overlay(shape.strokeBorder(Theme.glassStroke, lineWidth: 1))
    }

    /// Verre clair, façon Liquid Glass : l'image derrière reste visible (réfraction et reflets du système sur macOS 26,
    /// sinon un flou léger), avec juste assez d'ombre pour lire le texte.
    @ViewBuilder
    func logeClearGlass<S: InsettableShape>(_ shape: S, shade: Double = 0.18) -> some View {
        #if compiler(>=6.2)
        if #available(macOS 26, *) {
            self.background(shape.fill(Color.black.opacity(shade)))
                .glassEffect(.clear.tint(Theme.bordeaux.opacity(0.10)), in: shape)
                .overlay(shape.strokeBorder(Theme.glassStroke.opacity(0.7), lineWidth: 1))
        } else {
            logeClearGlassFallback(shape, shade: shade)
        }
        #else
        logeClearGlassFallback(shape, shade: shade)
        #endif
    }

    private func logeClearGlassFallback<S: InsettableShape>(_ shape: S, shade: Double) -> some View {
        self.background {
            ZStack {
                shape.fill(.ultraThinMaterial).opacity(0.55)
                shape.fill(Color.black.opacity(shade))
                // reflet en haut du verre
                shape.fill(LinearGradient(colors: [Theme.ivory.opacity(0.10), .clear], startPoint: .top, endPoint: .center))
            }
        }
        .overlay(shape.strokeBorder(Theme.glassStroke, lineWidth: 1))
    }
}

/// Cache mémoire des images locales (affiches, fonds).
final class ImageCache {
    static let shared = ImageCache()
    private let cache = NSCache<NSString, NSImage>()

    /// Après un retéléchargement : les images absentes ont pu être mémorisées comme « rien ».
    func forget() { cache.removeAllObjects() }

    func image(at url: URL) async -> NSImage? {
        if let img = cache.object(forKey: url.path as NSString) { return img }
        let img = await Task.detached(priority: .utility) { NSImage(contentsOf: url) }.value
        if let img { cache.setObject(img, forKey: url.path as NSString) }
        return img
    }
}

/// Change quand des visuels viennent d'être retéléchargés : les images locales vides se rechargent.
@MainActor
final class ArtworkRevision: ObservableObject {
    static let shared = ArtworkRevision()
    @Published private(set) var value = 0
    func bump() { value += 1 }
}

struct LocalImage: View {
    let url: URL?
    var contentMode: ContentMode = .fill
    @State private var image: NSImage?
    @ObservedObject private var revision = ArtworkRevision.shared

    init(url: URL?, contentMode: ContentMode = .fill) {
        self.url = url
        self.contentMode = contentMode
    }

    var body: some View {
        ZStack {
            if let image {
                Image(nsImage: image).resizable().aspectRatio(contentMode: contentMode).transition(.opacity)
            }
        }
        .task(id: "\(url?.path ?? "")#\(revision.value)") {
            guard let url else { image = nil; return }
            if image != nil, revision.value > 0 { return }
            let img = await ImageCache.shared.image(at: url)
            withAnimation(.easeOut(duration: 0.3)) { image = img }
        }
    }
}

/// Images distantes (TMDb) : gardées décodées en mémoire, et sur disque par le cache HTTP (URLCache agrandi au
/// lancement) ; une seule requête en vol par adresse. Une affiche déjà vue s'affiche sans attendre.
@MainActor
final class RemoteImageLoader {
    static let shared = RemoteImageLoader()
    private let cache = NSCache<NSURL, NSImage>()
    private var inflight: [URL: Task<NSImage?, Never>] = [:]

    init() { cache.countLimit = 400 }

    func cached(_ url: URL) -> NSImage? { cache.object(forKey: url as NSURL) }

    func image(_ url: URL) async -> NSImage? {
        if let img = cached(url) { return img }
        if let t = inflight[url] { return await t.value }
        let t = Task.detached(priority: .userInitiated) { () -> NSImage? in
            // logos IPTV : même User-Agent que pour la playlist (certains serveurs refusent les clients inconnus)
            var req = URLRequest(url: url)
            if url.host?.contains("tmdb.org") != true { req.setValue(LiveOptions.defaultUserAgent, forHTTPHeaderField: "User-Agent") }
            guard let (data, resp) = try? await URLSession.shared.data(for: req),
                  (resp as? HTTPURLResponse)?.statusCode == 200 else { return nil }
            return NSImage(data: data)
        }
        inflight[url] = t
        let img = await t.value
        inflight[url] = nil
        if let img { cache.setObject(img, forKey: url as NSURL) }
        return img
    }

    /// Préchargement (survol d'une affiche, rangée qui apparaît).
    func prefetch(_ url: URL?) { if let url, cached(url) == nil { Task { _ = await image(url) } } }
}

/// Image TMDb distante (affiches, fonds, logos, photos d'épisodes, acteurs).
struct RemoteImage: View {
    let url: URL?
    var contentMode: ContentMode = .fill
    @State private var image: NSImage?

    init(url: URL?, contentMode: ContentMode = .fill) {
        self.url = url
        self.contentMode = contentMode
        _image = State(initialValue: url.flatMap { RemoteImageLoader.shared.cached($0) })
    }

    var body: some View {
        ZStack {
            if let image {
                Image(nsImage: image).resizable().aspectRatio(contentMode: contentMode).transition(.opacity)
            } else {
                Color.clear
            }
        }
        .task(id: url) {
            guard let url else { image = nil; return }
            if let hit = RemoteImageLoader.shared.cached(url) { image = hit; return }
            let img = await RemoteImageLoader.shared.image(url)
            withAnimation(.easeOut(duration: 0.25)) { image = img }
        }
    }
}

/// Logo du titre si TMDb en a un, sinon le titre en gros.
struct TitleLogo: View {
    let item: LibraryItem
    var maxWidth: CGFloat = 420
    var maxHeight: CGFloat = 140
    var fontSize: CGFloat = 46

    var body: some View {
        LogoOrTitle(logoPath: item.media?.logoPath, title: item.title, maxWidth: maxWidth, maxHeight: maxHeight, fontSize: fontSize)
    }
}

/// Le logo, ou le titre écrit s'il n'y en a pas ou s'il ne se charge pas (format non pris en charge, réseau…).
struct LogoOrTitle: View {
    let logoPath: String?
    let title: String
    var maxWidth: CGFloat = 420
    var maxHeight: CGFloat = 140
    var fontSize: CGFloat = 46

    var body: some View {
        if let logo = logoPath {
            LogoImage(url: TMDbClient.imageURL(logo, size: "w500"), fallback: text)
            .frame(maxWidth: maxWidth, maxHeight: maxHeight, alignment: .bottomLeading)
            .shadow(color: .black.opacity(0.5), radius: 12)
        } else {
            text.shadow(color: .black.opacity(0.5), radius: 12)
        }
    }

    private var text: some View {
        Text(title).font(Theme.display(fontSize * 1.15)).lineLimit(2).frame(maxWidth: .infinity, alignment: .leading)
    }
}

struct PosterView: View {
    let item: LibraryItem
    @EnvironmentObject var store: LibraryStore

    var body: some View {
        ZStack {
            LinearGradient(colors: [Color(white: 0.2), Color(white: 0.11)], startPoint: .top, endPoint: .bottom)
            if let m = item.media, m.posterPath != nil {
                LocalImage(url: store.posterURL(m))
            } else {
                VStack(spacing: 10) {
                    Image(systemName: item.kind == .tv ? "tv" : "film")
                        .font(.system(size: 28, weight: .light)).foregroundStyle(.white.opacity(0.35))
                    Text(item.title)
                        .font(.system(size: 13, weight: .semibold)).multilineTextAlignment(.center)
                        .foregroundStyle(.white.opacity(0.75)).padding(.horizontal, 12)
                }
            }
        }
        .aspectRatio(2 / 3, contentMode: .fit)
        .clipShape(RoundedRectangle(cornerRadius: Theme.corner, style: .continuous))
    }
}

/// Affiche verticale avec effet de survol (élévation + reflet), comme sur Apple TV.
struct PosterCard: View {
    let item: LibraryItem
    var fixedWidth: CGFloat?
    @State private var hover = false
    @State private var deleteRequest: DeleteRequest?

    init(item: LibraryItem, fixedWidth: CGFloat? = 168) {
        self.item = item
        self.fixedWidth = fixedWidth
    }

    var body: some View {
        NavigationLink(value: item.id) {
            VStack(alignment: .leading, spacing: 9) {
                PosterView(item: item)
                    .overlay { Sheen(active: hover) }
                    .overlay(alignment: .bottom) { ProgressStrip(item: item) }
                    .overlay { DownloadOverlay(mediaKey: item.id) }
                    .overlay(alignment: .bottomTrailing) {
                        if let m = item.media { StreamBadge(kind: m.kind, tmdbId: m.tmdbId, title: m.title, year: m.year).padding(.bottom, 4) }
                    }
                    .overlay(alignment: .topLeading) { badges }
                    .overlay(alignment: .topTrailing) {
                        if item.allWatched {
                            Image(systemName: "checkmark.circle.fill")
                                .font(.system(size: 18)).foregroundStyle(.white, Color.black.opacity(0.55)).padding(8)
                        }
                    }
                    .shadow(color: .black.opacity(hover ? 0.7 : 0.35), radius: hover ? 22 : 8, y: hover ? 14 : 4)
                    .scaleEffect(hover ? 1.06 : 1)
                    .zIndex(hover ? 1 : 0)
                VStack(alignment: .leading, spacing: 2) {
                    Text(item.title).font(.system(size: 13, weight: .semibold)).lineLimit(1)
                    Text(subtitle).font(.system(size: 11)).foregroundStyle(.secondary).lineLimit(1)
                }
                .opacity(hover ? 1 : 0.85)
            }
            .frame(width: fixedWidth)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { h in withAnimation(.spring(response: 0.35, dampingFraction: 0.75)) { hover = h } }
        .contextMenu { ItemMenu(item: item, deleteRequest: $deleteRequest) }
        .deleteConfirmation($deleteRequest)
    }

    private var subtitle: String {
        var parts: [String] = []
        if let y = item.year { parts.append(String(y)) }
        if item.kind == .tv { parts.append("\(item.files.count) épisode\(item.files.count > 1 ? "s" : "")") }
        else if let g = item.media?.genres.first { parts.append(g) }
        return parts.joined(separator: " · ")
    }

    private var badges: some View {
        HStack(spacing: 4) {
            if item.media == nil { Badge(text: "NON IDENTIFIÉ", color: .red.opacity(0.85)) }
            if item.bestQuality?.hasPrefix("4K") == true { Badge(text: "4K") }
        }
        .padding(8)
    }
}

/// Vignette horizontale (fond 16:9) pour « À suivre », avec la progression.
struct LandscapeCard: View {
    let item: LibraryItem
    @EnvironmentObject var store: LibraryStore
    @State private var hover = false
    @State private var deleteRequest: DeleteRequest?

    init(item: LibraryItem) { self.item = item }

    var body: some View {
        let target = item.resumeTarget ?? item.nextUp
        Button { play(item, resume: item.inProgress) } label: {
            VStack(alignment: .leading, spacing: 9) {
                ZStack(alignment: .bottomLeading) {
                    Color(white: 0.15)
                    if let still = target?.stillPath {
                        RemoteImage(url: TMDbClient.imageURL(still, size: "w780"))
                    } else if let m = item.media, m.backdropPath != nil {
                        LocalImage(url: store.backdropURL(m))
                    }
                    LinearGradient(colors: [.clear, .black.opacity(0.75)], startPoint: .center, endPoint: .bottom)
                    HStack(alignment: .bottom) {
                        TitleLogo(item: item, maxWidth: 150, maxHeight: 44, fontSize: 18)
                        Spacer()
                        Image(systemName: "play.fill")
                            .font(.system(size: 13, weight: .bold)).foregroundStyle(.black)
                            .frame(width: 32, height: 32).background(.white, in: Circle())
                            .opacity(hover ? 1 : 0).scaleEffect(hover ? 1 : 0.6)
                    }
                    .padding(12)
                    .padding(.bottom, 6)
                    if let t = target, t.duration > 0, t.position > 0 {
                        GeometryReader { g in
                            VStack {
                                Spacer()
                                ZStack(alignment: .leading) {
                                    Capsule().fill(.white.opacity(0.3))
                                    Capsule().fill(.white).frame(width: g.size.width * min(1, t.position / t.duration))
                                }
                                .frame(height: 3)
                            }
                        }
                        .padding(.horizontal, 12).padding(.bottom, 7)
                    }
                }
                .aspectRatio(16 / 9, contentMode: .fit)
                .overlay { Sheen(active: hover) }
                .clipShape(RoundedRectangle(cornerRadius: Theme.corner, style: .continuous))
                .shadow(color: .black.opacity(hover ? 0.7 : 0.35), radius: hover ? 22 : 8, y: hover ? 14 : 4)
                .scaleEffect(hover ? 1.05 : 1)

                VStack(alignment: .leading, spacing: 2) {
                    Text(caption(target)).font(.system(size: 13, weight: .semibold)).lineLimit(1)
                    if let t = target, t.duration > 0 {
                        Text(t.position > 0 ? "Reste \(formatTime(t.duration - t.position))" : "Pas encore commencé")
                            .font(.system(size: 11)).foregroundStyle(.secondary)
                    }
                }
            }
            .frame(width: 320)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { h in withAnimation(.spring(response: 0.35, dampingFraction: 0.75)) { hover = h } }
        .contextMenu { ItemMenu(item: item, deleteRequest: $deleteRequest) }
        .deleteConfirmation($deleteRequest)
    }

    private func caption(_ f: MediaFile?) -> String {
        guard let f, let s = f.season, let e = f.episode else { return item.title }
        return "S\(s), É\(e)" + (f.episodeTitle.map { " · \($0)" } ?? "")
    }
}

/// Reflet lumineux qui balaie la vignette au survol.
struct Sheen: View {
    let active: Bool
    var body: some View {
        LinearGradient(colors: [.white.opacity(active ? 0.18 : 0), .clear], startPoint: .topLeading, endPoint: .center)
            .allowsHitTesting(false)
            .clipShape(RoundedRectangle(cornerRadius: Theme.corner, style: .continuous))
    }
}

struct ProgressStrip: View {
    let item: LibraryItem
    var body: some View {
        if item.inProgress, let f = item.resumeTarget, f.duration > 0 {
            GeometryReader { g in
                VStack {
                    Spacer()
                    ZStack(alignment: .leading) {
                        Capsule().fill(.black.opacity(0.5))
                        Capsule().fill(Theme.gold).frame(width: g.size.width * min(1, f.position / f.duration))
                    }
                    .frame(height: 4)
                }
            }
            .padding(.horizontal, 10).padding(.bottom, 10)
        }
    }
}

/// Rangée horizontale avec titre, défilement et flèches au survol.
struct Shelf<Content: View>: View {
    let title: String
    @ViewBuilder var content: () -> Content

    init(title: String, @ViewBuilder content: @escaping () -> Content) {
        self.title = title
        self.content = content
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(title).font(Theme.display(27)).padding(.horizontal, Theme.margin)
            ScrollView(.horizontal, showsIndicators: false) {
                LazyHStack(alignment: .top, spacing: 22) { content() }
                    .padding(.horizontal, Theme.margin)
                    .padding(.vertical, 14)
            }
            .padding(.vertical, -14)
        }
    }
}

struct Badge: View {
    let text: String
    var color: Color = .black.opacity(0.6)
    var body: some View {
        Text(text)
            .font(.system(size: 9.5, weight: .heavy))
            .foregroundStyle(.white)
            .padding(.horizontal, 6).padding(.vertical, 3)
            .background(color, in: RoundedRectangle(cornerRadius: 4, style: .continuous))
    }
}

/// Petit badge technique encadré (4K, HDR, Dolby Atmos…), comme sur les fiches Apple TV.
struct SpecBadge: View {
    let text: String
    var body: some View {
        Text(text)
            .font(.system(size: 10, weight: .bold))
            .foregroundStyle(.white.opacity(0.85))
            .padding(.horizontal, 5).padding(.vertical, 2)
            .overlay(RoundedRectangle(cornerRadius: 3).stroke(.white.opacity(0.6), lineWidth: 1))
    }
}

struct ItemMenu: View {
    let item: LibraryItem
    @Binding var deleteRequest: DeleteRequest?
    @EnvironmentObject var store: LibraryStore
    var body: some View {
        Button("Lire") { play(item, resume: false) }
        if item.inProgress { Button("Reprendre") { play(item, resume: true) } }
        Divider()
        // une série se marque par épisode ou par saison (sur sa fiche), pas en bloc
        if item.kind != .tv {
            Button(item.allWatched ? "Marquer comme non vu" : "Marquer comme vu") {
                store.setWatched(item.files.map(\.path), !item.allWatched)
            }
        }
        if let f = item.files.first {
            Button("Afficher dans le Finder") { NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: f.path)]) }
        }
        Divider()
        Button("Supprimer…", role: .destructive) { deleteRequest = .item(item) }
        if item.kind == .tv, item.files.contains(where: \.watched) {
            Button("Supprimer les épisodes vus…", role: .destructive) { deleteRequest = .watched(item) }
        }
    }
}

func humanSize(_ n: Int64) -> String {
    ByteCountFormatter.string(fromByteCount: n, countStyle: .file)
}

/// Lance la lecture d'une entrée (film, ou épisodes à partir de `start`).
@MainActor
func play(_ item: LibraryItem, from start: MediaFile? = nil, resume: Bool) {
    guard let first = start ?? (resume ? item.resumeTarget : item.nextUp) else { return }
    let files: [MediaFile]
    if item.kind == .tv, let idx = item.files.firstIndex(of: first) {
        files = Array(item.files[idx...])
    } else {
        files = [first]
    }
    let queue = files.enumerated().map { i, f in
        PlayItem(file: f, title: item.title, resume: i == 0 ? resume : true)
    }
    PlayerController.play(queue)
}

/// Logo du titre : l'image si elle se charge, le titre écrit si elle échoue (rien pendant le chargement).
private struct LogoImage<Fallback: View>: View {
    let url: URL?
    let fallback: Fallback
    @State private var image: NSImage?
    @State private var failed = false

    init(url: URL?, fallback: Fallback) {
        self.url = url
        self.fallback = fallback
        _image = State(initialValue: url.flatMap { RemoteImageLoader.shared.cached($0) })
    }

    var body: some View {
        Group {
            if let image { Image(nsImage: image).resizable().aspectRatio(contentMode: .fit) }
            else if failed { fallback }
            else { fallback.hidden() }
        }
        .task(id: url) {
            guard let url, image == nil else { return }
            let img = await RemoteImageLoader.shared.image(url)
            withAnimation(.easeOut(duration: 0.25)) { image = img; failed = img == nil }
        }
    }
}

// MARK: chargement : un seul composant, partout

/// Affiche fantôme qui scintille doucement pendant un chargement (grilles, rangées, fiches).
struct Skeleton: View {
    var corner: CGFloat = Theme.corner
    @State private var phase: CGFloat = -1

    var body: some View {
        RoundedRectangle(cornerRadius: corner, style: .continuous)
            .fill(Color.white.opacity(0.06))
            .overlay {
                GeometryReader { g in
                    LinearGradient(colors: [.clear, .white.opacity(0.07), .clear], startPoint: .leading, endPoint: .trailing)
                        .frame(width: g.size.width * 0.6)
                        .offset(x: phase * g.size.width * 1.6)
                }
                .clipShape(RoundedRectangle(cornerRadius: corner, style: .continuous))
            }
            .onAppear { withAnimation(.linear(duration: 1.3).repeatForever(autoreverses: false)) { phase = 1 } }
            .accessibilityLabel("Chargement")
    }
}

/// Affiche fantôme, avec ses deux lignes de titre.
struct SkeletonPoster: View {
    var width: CGFloat = 160
    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            Skeleton().frame(width: width, height: width * 1.5)
            Skeleton(corner: 4).frame(width: width * 0.75, height: 11)
            Skeleton(corner: 4).frame(width: width * 0.45, height: 10)
        }
    }
}

/// Rangée d'affiches fantômes, avec le vrai titre de la rangée : la page a sa forme définitive dès le départ.
struct SkeletonShelf: View {
    let title: String
    var count = 8
    var body: some View {
        Shelf(title: title) { ForEach(0..<count, id: \.self) { _ in SkeletonPoster() } }
            .allowsHitTesting(false)
    }
}

/// Section d'une page de résultats : titre, puis contenu, squelette, « aucun résultat » ou erreur discrète.
struct SectionMessage: View {
    let title: String
    let message: String
    var icon: String? = nil
    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(title).font(Theme.display(27))
            Label {
                Text(message)
            } icon: {
                if let icon { Image(systemName: icon) }
            }
            .font(.system(size: 13)).foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, Theme.margin)
    }
}

/// Un problème à signaler, jamais coupé : le résumé (première ligne), et « Détails » pour le reste
/// (une source en panne par ligne, la cause complète). Couleurs : orange = ça bloque, gris = le reste marche.
struct ProblemNote: View {
    let summary: String
    var details: String? = nil
    /// true : quelque chose ne marche pas du tout (orange) ; false : avertissement, le reste fonctionne (gris).
    var blocking = true
    var onClose: (() -> Void)? = nil
    /// Copie d'essai : détails ouverts d'emblée, pour les captures (STRAPONTIN_ESSAI_DETAILS).
    @State private var open = EssaiHarness.enabled && ProcessInfo.processInfo.environment["STRAPONTIN_ESSAI_DETAILS"] != nil

    /// Un texte sur plusieurs lignes : la première sert de résumé, les autres de détails.
    init(_ text: String, blocking: Bool = true, onClose: (() -> Void)? = nil) {
        let lines = text.split(separator: "\n", omittingEmptySubsequences: true).map(String.init)
        summary = lines.first ?? text
        details = lines.count > 1 ? lines.dropFirst().joined(separator: "\n") : nil
        self.blocking = blocking
        self.onClose = onClose
    }

    init(summary: String, details: String?, blocking: Bool = true, onClose: (() -> Void)? = nil) {
        self.summary = summary; self.details = details; self.blocking = blocking; self.onClose = onClose
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                Image(systemName: blocking ? "exclamationmark.triangle.fill" : "exclamationmark.circle")
                    .foregroundStyle(blocking ? Color.orange : .secondary)
                Text(summary).foregroundStyle(blocking ? Color.primary : .secondary)
                    .fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
                if details != nil {
                    Button(open ? "Masquer" : "Détails") { withAnimation(.easeOut(duration: 0.15)) { open.toggle() } }
                        .buttonStyle(.link).font(.system(size: 12))
                }
                Spacer(minLength: 0)
                if let onClose {
                    Button(action: onClose) { Image(systemName: "xmark").font(.system(size: 10, weight: .bold)) }
                        .buttonStyle(.plain).foregroundStyle(.secondary).help("Masquer")
                }
            }
            if open, let details {
                Text(details).font(.system(size: 12)).foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true).textSelection(.enabled).padding(.leading, 24)
            }
        }
    }
}

extension ProblemNote {
    /// Sources en panne alors que d'autres ont répondu : résumé « 2 sources n'ont pas répondu », une par ligne en détail.
    static func sources(_ lines: String, blocking: Bool = false) -> ProblemNote {
        ProblemNote(summary: sourcesSummary(lines), details: lines, blocking: blocking)
    }

    /// « AniSource n'a pas répondu · 1337x mise de côté » : celles en panne, et celles qu'on n'attend plus pour l'instant.
    static func sourcesSummary(_ lines: String) -> String {
        var failed: [String] = [], paused: [String] = []
        for l in lines.split(separator: "\n") {
            guard let c = l.range(of: " : ") else { continue }
            let name = String(l[..<c.lowerBound]).trimmingCharacters(in: .whitespaces)
            if l[c.upperBound...].hasPrefix("mise de côté") { paused.append(name) } else { failed.append(name) }
        }
        var parts: [String] = []
        if failed.count == 1 { parts.append("\(failed[0]) n'a pas répondu") }
        if failed.count > 1 { parts.append("\(failed.count) sources n'ont pas répondu (\(failed.joined(separator: ", ")))") }
        if paused.count == 1 { parts.append("\(paused[0]) mise de côté après 3 échecs") }
        if paused.count > 1 { parts.append("\(paused.count) sources mises de côté après 3 échecs (\(paused.joined(separator: ", ")))") }
        return parts.isEmpty ? "Une source n'a pas répondu" : parts.joined(separator: " · ")
    }
}
