import StrapontinCore
import SwiftUI

@MainActor
protocol PlayerActions: AnyObject {
    func togglePause()
    func seek(by s: Double)
    func seek(to s: Double)
    func setVolume(_ v: Double)
    func toggleMute()
    func toggleFullScreen()
    func playNext()
    func playPrevious()
    /// Lire un épisode précis de la série (panneau Épisodes).
    func playEpisode(_ file: MediaFile)
    /// Un épisode en streaming (panneau Épisodes), quand on ne l'a pas en fichier.
    func playStreamEpisode(_ key: EpisodeKey)
    func toggleEpisodes()
    func toggleMini()
    func zap(_ delta: Int)
    func zapBack()
    func toggleFavoriteChannel()
    func retryLive()
    func retryPlayback()
    func close()
    /// Envoyer ce qu'on regarde à une télé (le lecteur du Mac se ferme).
    func castTo(_ device: CastDevice)
    /// Direct : changer de qualité (variante de la chaîne).
    func selectQuality(_ variantID: String)
    /// Film ou épisode en streaming : changer de version (VF, VOSTFR, 4K…) à la même position.
    func selectVersion(_ id: String)
    /// Ajouter un fichier de sous-titres (.srt, .ass, .vtt) à ce qu'on regarde.
    func addSubtitleFile()
    /// Sous-titres en ligne (OpenSubtitles) : chercher, puis choisir.
    func searchSubtitles()
    func searchSubtitlesOnline()
    /// Sous-titres en ligne dans cette langue (retenue pour ce titre).
    func searchSubtitles(language: String)
    /// La langue des sous-titres en ligne pour ce titre (« fr », « en »…).
    var onlineSubtitleLanguage: String { get }
    func pickOnlineSubtitle(_ fileId: Int)
    /// Calage du sous-titre : décalage à la main, vitesse (écart d'images/s), resynchro sur les voix.
    func nudgeSubDelay(_ d: Double)
    func stepSubtitle(_ n: Int)
    func setSubRatio(_ ratio: Double)
    func autoSyncSubtitle()
    func resetSubTiming()
    func select(_ track: Track?, type: String)
    func toggleInfo()
    func setSpeed(_ s: Double)
    func restartFromBeginning()
    func toggleHelp()
    func refreshTracks()
    func closePlayer()
    func playNextNow()
    func dismissNext()
    func skipMarker()
    func hoverTimeline(_ t: Double?)
    func thumbnail(at t: Double) -> NSImage?
}

func formatTime(_ s: Double) -> String {
    guard s.isFinite, s >= 0 else { return "--:--" }
    let t = Int(s)
    return t >= 3600 ? String(format: "%d:%02d:%02d", t / 3600, t % 3600 / 60, t % 60)
                     : String(format: "%d:%02d", t / 60, t % 60)
}

/// Contrôles de lecture façon Apple TV : titre en bas à gauche, barre fine, gros boutons centrés,
/// panneau « Audio et sous-titres ».
struct PlayerControlsView: View {
    @ObservedObject var model: PlayerModel
    let actions: PlayerActions
    @State private var showTracks = false
    /// Panneau « Regarder sur la télé » ouvert : les contrôles restent affichés (sinon il se fermait avec eux).
    @State private var showCast = false

    var body: some View {
        ZStack {
            Color.clear
                .contentShape(Rectangle())
                .onTapGesture(count: 2) { actions.toggleFullScreen() }
                .onTapGesture { actions.togglePause() }

            if model.controlsVisible || showTracks || showCast {
                LinearGradient(stops: [.init(color: .black.opacity(0.55), location: 0), .init(color: .clear, location: 0.22),
                                       .init(color: .clear, location: 0.55), .init(color: .black.opacity(0.8), location: 1)],
                               startPoint: .top, endPoint: .bottom)
                    // toute la fenêtre, zone de la barre de titre comprise : pas de bande d'une autre couleur en haut
                    .ignoresSafeArea()
                    .allowsHitTesting(false)
                    .transition(.opacity)

                VStack(spacing: 0) {
                    topBar
                    Spacer()
                    bottom
                }
                .transition(.opacity)
            }

            VStack(alignment: .trailing, spacing: 12) {
                if let offer = model.skip, model.next == nil {
                    SkipButton(offer: offer, action: actions.skipMarker).transition(.opacity)
                }
                if let card = model.next {
                    NextEpisodeCard(card: card, actions: actions)
                        .transition(.move(edge: .trailing).combined(with: .opacity))
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .bottomTrailing)
            .padding(.trailing, 44)
            // au-dessus de la barre de temps quand les contrôles sont là
            .padding(.bottom, model.controlsVisible || showTracks || showCast ? 178 : 40)
            .animation(.easeInOut(duration: 0.25), value: model.next == nil)
            .animation(.easeInOut(duration: 0.25), value: model.skip)
            .opacity(model.scrubbing || model.episodesOpen ? 0 : 1)
            .allowsHitTesting(!model.scrubbing && !model.episodesOpen)
            .animation(.easeOut(duration: 0.15), value: model.scrubbing)

            // panneau Épisodes : par-dessus la vidéo, qui continue derrière, assombrie
            if model.episodesOpen, let id = model.seriesId {
                Color.black.opacity(0.45).contentShape(Rectangle())
                    .onTapGesture { actions.toggleEpisodes() }
                    .transition(.opacity)
                EpisodesPanel(series: SeriesModel.of(id), current: model.currentEpisode, actions: actions)
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .trailing)
                    .transition(.move(edge: .trailing).combined(with: .opacity))
            }

            // notifications du haut : une seule pile au centre, l'une sous l'autre, jamais l'une sur l'autre
            VStack(spacing: 8) {
                if let r = model.resumedAt {
                    HStack(spacing: 12) {
                        Text("Reprise à \(formatTime(r))").font(.system(size: 13, weight: .semibold))
                        Button("Depuis le début") { actions.restartFromBeginning() }
                            .buttonStyle(.plain).font(.system(size: 13, weight: .bold)).foregroundStyle(Theme.accentText)
                    }
                    .foregroundStyle(.white)
                    .padding(.horizontal, 16).padding(.vertical, 9)
                    .background(.ultraThinMaterial, in: Capsule())
                    .transition(.opacity)
                }
                if let live = model.live, live.reconnecting, !live.failed {
                    Label("Reconnexion…", systemImage: "arrow.triangle.2.circlepath")
                        .font(.system(size: 12, weight: .semibold)).foregroundStyle(.white)
                        .padding(.horizontal, 14).padding(.vertical, 8)
                        .background(.ultraThinMaterial, in: Capsule())
                        .transition(.opacity).allowsHitTesting(false)
                } else if !(model.live?.reconnecting ?? false), let n = model.live?.notice {
                    Label(n, systemImage: "dial.medium")
                        .font(.system(size: 12, weight: .semibold)).foregroundStyle(.white)
                        .padding(.horizontal, 14).padding(.vertical, 8)
                        .background(.ultraThinMaterial, in: Capsule())
                        .transition(.opacity).allowsHitTesting(false)
                }
                if let v = model.volumeShown {
                    Label(v == 0 ? "Son coupé" : "\(Int(v)) %", systemImage: VolumeControl.icon(volume: v, muted: false))
                        .font(.system(size: 13, weight: .semibold).monospacedDigit()).foregroundStyle(.white)
                        .padding(.horizontal, 14).padding(.vertical, 8)
                        .background(.ultraThinMaterial, in: Capsule())
                        .transition(.opacity).allowsHitTesting(false)
                }
                if let d = model.subDelayShown {
                    Label("Sous-titres : " + SubDelayText.label(d), systemImage: "captions.bubble")
                        .font(.system(size: 13, weight: .semibold).monospacedDigit()).foregroundStyle(.white)
                        .padding(.horizontal, 14).padding(.vertical, 8)
                        .background(.ultraThinMaterial, in: Capsule())
                        .transition(.opacity).allowsHitTesting(false)
                }
                if let n = model.subNotice {
                    Label(n, systemImage: "captions.bubble")
                        .font(.system(size: 13, weight: .semibold)).foregroundStyle(.white)
                        .multilineTextAlignment(.center).frame(maxWidth: 560)
                        .padding(.horizontal, 16).padding(.vertical, 9)
                        .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 14))
                        .transition(.opacity).allowsHitTesting(false)
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top).padding(.top, 20)
            .animation(.easeInOut(duration: 0.2), value: model.resumedAt == nil)
            .animation(.easeInOut(duration: 0.2), value: model.volumeShown == nil)
            .animation(.easeInOut(duration: 0.2), value: model.subDelayShown == nil)
            .animation(.easeInOut(duration: 0.2), value: model.subNotice)
            .animation(.easeInOut(duration: 0.2), value: model.live?.notice)
            .animation(.easeInOut(duration: 0.2), value: model.live?.reconnecting)
            if model.showHelp { ShortcutsHelp(live: model.live != nil) { actions.toggleHelp() } }
            if let n = model.typedNumber {
                Text(n).font(.system(size: 54, weight: .bold).monospacedDigit()).foregroundStyle(.white)
                    .padding(.horizontal, 24).padding(.vertical, 8)
                    .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 16))
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topTrailing).padding(30)
                    .allowsHitTesting(false)
            }
            if let f = model.playFailure {
                VStack(spacing: 14) {
                    Image(systemName: "exclamationmark.triangle").font(.system(size: 38, weight: .light))
                    Text("Lecture impossible").font(.system(size: 20, weight: .bold))
                    Text(f.reason).font(.system(size: 13)).foregroundStyle(.white.opacity(0.8))
                        .multilineTextAlignment(.center).frame(maxWidth: 420).fixedSize(horizontal: false, vertical: true)
                    HStack(spacing: 12) {
                        if f.canRetry { Button("Réessayer", action: actions.retryPlayback).buttonStyle(GlassCapsule()) }
                        // les autres sources du titre (fichier téléchargé, autre version en streaming)
                        let others = model.versions.filter { $0.id != model.currentVersion }
                        if !others.isEmpty {
                            Menu("Autre source") {
                                ForEach(others) { o in Button(o.label) { actions.selectVersion(o.id) } }
                            }
                            .menuStyle(.borderlessButton).fixedSize().buttonStyle(GlassCapsule())
                        }
                        Button("Fermer", action: actions.close).buttonStyle(GlassCapsule())
                    }
                }
                .foregroundStyle(.white)
                .padding(30)
                .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 20))
            }
            if let live = model.live, live.failed {
                VStack(spacing: 14) {
                    Image(systemName: "antenna.radiowaves.left.and.right.slash").font(.system(size: 40, weight: .light))
                    Text(live.failureReason.map { $0.hasPrefix("Le serveur IPTV") || $0.hasPrefix("Pas de connexion") }
                         ?? true ? "\(live.name) ne répond pas" : "\(live.name) : lecture refusée")
                        .font(.system(size: 20, weight: .bold))
                    Text(live.failureReason ?? "Plusieurs reconnexions ont échoué. La chaîne est peut-être coupée chez le fournisseur.")
                        .font(.system(size: 13)).foregroundStyle(.white.opacity(0.7)).multilineTextAlignment(.center).frame(maxWidth: 360)
                    HStack(spacing: 12) {
                        Button("Réessayer", action: actions.retryLive).buttonStyle(GlassCapsule())
                        Button("Chaîne suivante") { actions.zap(1) }.buttonStyle(GlassCapsule())
                    }
                }
                .foregroundStyle(.white)
                .padding(30)
                .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 20))
            }

            if let info = model.info {
                Text(info)
                    .font(.system(size: 12, weight: .medium, design: .monospaced))
                    .foregroundStyle(.white)
                    .padding(12)
                    .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 10))
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                    .padding(.top, 74).padding(.leading, 28)
                    .allowsHitTesting(false)
            }
        }
        .preferredColorScheme(.dark)
        .animation(.easeInOut(duration: 0.25), value: model.controlsVisible)
        .animation(.spring(response: 0.35, dampingFraction: 0.9), value: model.episodesOpen)
    }

    private var topBar: some View {
        HStack(spacing: 12) {
            // fermer le lecteur, toujours visible avec les contrôles (plein écran compris)
            Button(action: actions.closePlayer) { Image(systemName: "xmark").font(.system(size: 14, weight: .bold)) }
                .buttonStyle(GlassCircle(size: 36))
                .help("Fermer (Échap)")
            Spacer()
            Button(action: actions.toggleInfo) { Image(systemName: "info").font(.system(size: 14, weight: .bold)) }
                .buttonStyle(GlassCircle(size: 36))
                .help("Infos techniques (I)")
        }
        .padding(.horizontal, 24)
        .padding(.top, 14)
    }

    @ViewBuilder private var bottom: some View {
        if let live = model.live { liveBottom(live) } else { fileBottom }
    }

    /// Direct : la chaîne, ce qui passe maintenant et ensuite, le zapping.
    private func liveBottom(_ live: LiveDisplay) -> some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack(alignment: .center, spacing: 14) {
                if live.logo != nil {
                    ChannelLogo(logo: live.logo, name: live.name, collapsedSize: CGSize(width: 64, height: 40))
                }
                VStack(alignment: .leading, spacing: 3) {
                    HStack(spacing: 8) {
                        Text("EN DIRECT").font(.system(size: 10, weight: .heavy)).padding(.horizontal, 6).padding(.vertical, 2)
                            .background(Theme.accent, in: RoundedRectangle(cornerRadius: 4)).foregroundStyle(.white)
                        if let n = live.number { Text("\(n)").font(.system(size: 12, weight: .bold).monospacedDigit()).foregroundStyle(.white.opacity(0.7)) }
                        Text(live.group.uppercased()).font(.system(size: 10, weight: .heavy)).kerning(0.6).foregroundStyle(.white.opacity(0.6))
                    }
                    Text(live.name).font(Theme.display(30)).foregroundStyle(.white)
                }
            }
            if let now = live.now {
                VStack(alignment: .leading, spacing: 6) {
                    HStack {
                        Text(now.title).font(.system(size: 14, weight: .semibold)).lineLimit(1)
                        Spacer()
                        Text(now.start.formatted(date: .omitted, time: .shortened) + " – " + now.stop.formatted(date: .omitted, time: .shortened))
                            .font(.system(size: 12).monospacedDigit()).foregroundStyle(.white.opacity(0.7))
                    }
                    ProgressView(value: min(1, max(0, Date().timeIntervalSince(now.start) / now.stop.timeIntervalSince(now.start))))
                        .tint(Theme.accent)
                    if let next = live.next {
                        Text("Ensuite : \(next.title) · \(next.start.formatted(date: .omitted, time: .shortened))")
                            .font(.system(size: 12)).foregroundStyle(.white.opacity(0.7)).lineLimit(1)
                    }
                }
                .foregroundStyle(.white)
            }
            ZStack {
                HStack(spacing: 30) {
                    transport("chevron.up", size: 20) { actions.zap(-1) }.help("Chaîne précédente (↑)")
                    Button(action: actions.togglePause) {
                        Image(systemName: model.paused ? "play.fill" : "pause.fill").font(.system(size: 28, weight: .bold))
                    }
                    .buttonStyle(VelvetCircle(size: 70))
                    transport("chevron.down", size: 20) { actions.zap(1) }.help("Chaîne suivante (↓)")
                }
                HStack(spacing: 14) {
                    Button(action: actions.toggleFavoriteChannel) {
                        Image(systemName: live.favorite ? "star.fill" : "star").font(.system(size: 14, weight: .bold))
                            .foregroundStyle(live.favorite ? Color.yellow : Color.white)
                    }
                    .buttonStyle(GlassCircle(size: 38))
                    .help(live.favorite ? "Retirer des favoris (*)" : "Ajouter aux favoris (*)")
                    Button(action: actions.zapBack) { Image(systemName: "arrow.uturn.backward").font(.system(size: 14, weight: .bold)) }
                        .buttonStyle(GlassCircle(size: 38)).help("Chaîne d'avant (⌫)")
                    Spacer()
                    Button { actions.refreshTracks(); showTracks.toggle() } label: {
                        Image(systemName: "captions.bubble.fill").font(.system(size: 15, weight: .semibold))
                    }
                    .buttonStyle(GlassCircle(size: 38))
                    .help(live.qualities.isEmpty ? "Audio et sous-titres" : "Qualité, audio et sous-titres")
                    .popover(isPresented: $showTracks, arrowEdge: .top) {
                        TracksPanel(audio: model.audioTracks, subs: model.subTracks, qualities: live.qualities,
                                    currentQuality: live.currentQuality, selectQuality: actions.selectQuality) { t, type in actions.select(t, type: type) }
                    }
                    CastButton(actions: actions, open: $showCast)
                    VolumeControl(volume: model.volume, muted: model.muted, set: actions.setVolume, mute: actions.toggleMute)
                    Button(action: actions.toggleMini) {
                        Image(systemName: model.mini ? "pip.exit" : "pip.enter").font(.system(size: 14, weight: .bold))
                    }
                    .buttonStyle(GlassCircle(size: 38))
                    .help(model.mini ? "Agrandir (⇧P)" : "Mini-lecteur, toujours devant (⇧P)")
                    Button(action: actions.toggleFullScreen) {
                        Image(systemName: model.isFullScreen ? "arrow.down.right.and.arrow.up.left" : "arrow.up.left.and.arrow.down.right")
                            .font(.system(size: 14, weight: .bold))
                    }
                    .buttonStyle(GlassCircle(size: 38))
                }
            }
        }
        .padding(.horizontal, 44)
        .padding(.bottom, 30)
    }

    private var fileBottom: some View {
        VStack(alignment: .leading, spacing: 14) {
            if !model.mini {
            VStack(alignment: .leading, spacing: 3) {
                if let s = model.subtitle {
                    Text(s.uppercased()).font(.system(size: 11, weight: .heavy)).kerning(1.2).foregroundStyle(Theme.gold)
                }
                Text(model.title).font(Theme.display(34)).foregroundStyle(.white)
            }
            .opacity(model.scrubbing ? 0 : 1)
            .animation(.easeOut(duration: 0.15), value: model.scrubbing)
            }

            Scrubber(position: model.position, duration: model.duration, chapters: model.chapters,
                     forcedHover: model.forcedHover, thumbnail: actions.thumbnail(at:), onHoverTime: actions.hoverTimeline,
                     onSeek: { actions.seek(to: $0) })
                .zIndex(1)

            HStack {
                Text(formatTime(model.position))
                Spacer()
                Text("-" + formatTime(max(0, model.duration - model.position)))
            }
            .font(.system(size: 12, weight: .semibold).monospacedDigit())
            .foregroundStyle(.white.opacity(0.75))
            .padding(.top, -6)

            if model.mini {
                // mini-lecteur : l'essentiel seulement
                HStack(spacing: 16) {
                    transport("gobackward.10", size: 16) { actions.seek(by: -10) }
                    Button(action: actions.togglePause) {
                        Image(systemName: model.paused ? "play.fill" : "pause.fill").font(.system(size: 18, weight: .bold))
                    }
                    .buttonStyle(GlassCircle(size: 42))
                    transport("goforward.10", size: 16) { actions.seek(by: 10) }
                    Spacer()
                    Button(action: actions.toggleMini) { Image(systemName: "pip.exit").font(.system(size: 13, weight: .bold)) }
                        .buttonStyle(GlassCircle(size: 34)).help("Agrandir (⇧P)")
                }
            } else {
            ZStack {
                HStack(spacing: 30) {
                    transport("gobackward.10", size: 22) { actions.seek(by: -10) }
                    Button(action: actions.togglePause) {
                        Image(systemName: model.paused ? "play.fill" : "pause.fill").font(.system(size: 28, weight: .bold))
                    }
                    .buttonStyle(VelvetCircle(size: 70))
                    transport("goforward.10", size: 22) { actions.seek(by: 10) }
                }

                HStack(spacing: 14) {
                    if model.seriesId != nil {
                        Button(action: actions.playPrevious) {
                            Image(systemName: "backward.end.fill").font(.system(size: 14, weight: .bold))
                        }
                        .buttonStyle(GlassCircle(size: 38))
                        .disabled(!model.hasPrevious)
                        .opacity(model.hasPrevious ? 1 : 0.4)
                        .help(model.hasPrevious ? "Épisode précédent (⇧N)" : "Premier épisode")
                        Button(action: actions.toggleEpisodes) {
                            Label("Épisodes", systemImage: "rectangle.stack.fill").font(.system(size: 12, weight: .semibold))
                                .padding(.horizontal, 12).padding(.vertical, 8)
                        }
                        .buttonStyle(GlassCapsule())
                        .help("Tous les épisodes de la saison (E)")
                    }
                    if model.hasNext {
                        Button(action: actions.playNext) {
                            Label("Épisode suivant", systemImage: "forward.end.fill").font(.system(size: 12, weight: .semibold))
                                .padding(.horizontal, 12).padding(.vertical, 8)
                        }
                        .buttonStyle(GlassCapsule())
                        .help("Épisode suivant (N)")
                    }
                    Spacer()
                    Button { actions.refreshTracks(); showTracks.toggle() } label: {
                        Image(systemName: "captions.bubble.fill").font(.system(size: 15, weight: .semibold))
                    }
                    .buttonStyle(GlassCircle(size: 38))
                    .help("Audio, sous-titres et source")
                    .popover(isPresented: $showTracks, arrowEdge: .top) {
                        TracksPanel(audio: model.audioTracks, subs: model.subTracks, versions: model.versions,
                                    currentVersion: model.currentVersion, selectVersion: actions.selectVersion,
                                    addSubtitles: actions.addSubtitleFile, online: model.onlineSubs,
                                    searchOnline: actions.searchSubtitles, pickOnline: actions.pickOnlineSubtitle,
                                    sync: model.subSync, loadedOnline: model.loadedOnlineSub, syncActions: actions) { t, type in actions.select(t, type: type) }
                    }
                    Menu {
                        ForEach([0.75, 1, 1.25, 1.5, 2.0], id: \.self) { v in
                            Button((model.speed == v ? "✓ " : "") + SpeedText.label(v)) { actions.setSpeed(v) }
                        }
                        Divider()
                        Text("[ et ] : plus lent, plus vite · = : normal")
                    } label: {
                        Text(SpeedText.label(model.speed)).font(.system(size: 12, weight: .bold).monospacedDigit())
                            .foregroundStyle(.white).frame(width: 38, height: 38)
                            .background(Circle().fill(.white.opacity(model.speed == 1 ? 0.18 : 0.35)))
                    }
                    .menuStyle(.button).buttonStyle(.plain).menuIndicator(.hidden).fixedSize()
                    .help("Vitesse de lecture")
                    CastButton(actions: actions, open: $showCast)
                    VolumeControl(volume: model.volume, muted: model.muted, set: actions.setVolume, mute: actions.toggleMute)
                    Button(action: actions.toggleMini) {
                        Image(systemName: model.mini ? "pip.exit" : "pip.enter").font(.system(size: 14, weight: .bold))
                    }
                    .buttonStyle(GlassCircle(size: 38))
                    .help(model.mini ? "Agrandir (⇧P)" : "Mini-lecteur, toujours devant (⇧P)")
                    Button(action: actions.toggleFullScreen) {
                        Image(systemName: model.isFullScreen ? "arrow.down.right.and.arrow.up.left" : "arrow.up.left.and.arrow.down.right")
                            .font(.system(size: 14, weight: .bold))
                    }
                    .buttonStyle(GlassCircle(size: 38))
                }
            }
            }
        }
        .padding(.horizontal, model.mini ? 16 : 44)
        .padding(.bottom, model.mini ? 12 : 30)
    }

    private func transport(_ name: String, size: CGFloat, action: @escaping () -> Void) -> some View {
        Button(action: action) { Image(systemName: name).font(.system(size: size, weight: .semibold)) }
            .buttonStyle(GlassCircle(size: 48, filled: false))
    }
}

/// Panneau deux colonnes : pistes audio | sous-titres.
struct TracksPanel: View {
    let audio: [Track]
    let subs: [Track]
    /// Direct : les qualités de la chaîne (4K, Full HD, HD, SD, secours).
    var qualities: [ChannelVariant] = []
    var currentQuality: String?
    var selectQuality: (String) -> Void = { _ in }
    /// Streaming à la demande : les versions du titre (une seule : affichée pour information).
    var versions: [VersionOption] = []
    var currentVersion: String?
    var selectVersion: (String) -> Void = { _ in }
    var addSubtitles: (() -> Void)?
    var online: OnlineSubs = .idle
    var searchOnline: (() -> Void)?
    var pickOnline: (Int) -> Void = { _ in }
    /// Calage du sous-titre (films et épisodes, pas le direct).
    var sync: SubSync?
    var loadedOnline: Int?
    weak var syncActions: PlayerActions?
    let select: (Track?, String) -> Void

    init(audio: [Track], subs: [Track], qualities: [ChannelVariant] = [], currentQuality: String? = nil,
         selectQuality: @escaping (String) -> Void = { _ in }, versions: [VersionOption] = [], currentVersion: String? = nil,
         selectVersion: @escaping (String) -> Void = { _ in }, addSubtitles: (() -> Void)? = nil,
         online: OnlineSubs = .idle, searchOnline: (() -> Void)? = nil, pickOnline: @escaping (Int) -> Void = { _ in },
         sync: SubSync? = nil, loadedOnline: Int? = nil, syncActions: PlayerActions? = nil,
         select: @escaping (Track?, String) -> Void) {
        self.online = online; self.searchOnline = searchOnline; self.pickOnline = pickOnline
        self.sync = sync; self.loadedOnline = loadedOnline; self.syncActions = syncActions
        self.audio = audio; self.subs = subs; self.qualities = qualities; self.currentQuality = currentQuality
        self.selectQuality = selectQuality; self.versions = versions; self.currentVersion = currentVersion
        self.selectVersion = selectVersion; self.addSubtitles = addSubtitles; self.select = select
    }

    var body: some View {
        HStack(alignment: .top, spacing: 0) {
            if !qualities.isEmpty {
                VStack(alignment: .leading, spacing: 2) {
                    Text("QUALITÉ").font(.system(size: 11, weight: .heavy)).foregroundStyle(.secondary)
                        .padding(.horizontal, 10).padding(.bottom, 6)
                    ForEach(qualities) { q in
                        row(q.label, selected: q.id == currentQuality) { selectQuality(q.id) }
                            .help(q.rawName)
                    }
                }
                .padding(14)
                .frame(maxWidth: .infinity, alignment: .leading)
                Divider()
            }
            if !versions.isEmpty {
                VStack(alignment: .leading, spacing: 2) {
                    Text("SOURCE").font(.system(size: 11, weight: .heavy)).foregroundStyle(.secondary)
                        .padding(.horizontal, 10).padding(.bottom, 6)
                    if versions.count == 1 {
                        Text(versions[0].label).font(.system(size: 13)).padding(.horizontal, 10).padding(.vertical, 7)
                        Text("Pas d'autre source pour ce titre.").font(.system(size: 11)).foregroundStyle(.secondary)
                            .padding(.horizontal, 10).fixedSize(horizontal: false, vertical: true)
                    } else {
                        ForEach(versions) { v in
                            row(v.label, selected: v.id == currentVersion) { selectVersion(v.id) }.help(v.detail)
                        }
                    }
                }
                .padding(14)
                .frame(maxWidth: .infinity, alignment: .leading)
                Divider()
            }
            column("Audio", audio, type: "audio", allowNone: false)
            Divider()
            column("Sous-titres", subs, type: "sub", allowNone: true)
        }
        .frame(width: qualities.isEmpty && versions.isEmpty ? 520 : 720)
        .frame(minHeight: 160)
    }

    private func column(_ title: String, _ tracks: [Track], type: String, allowNone: Bool) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(title.uppercased()).font(.system(size: 11, weight: .heavy)).foregroundStyle(.secondary)
                .padding(.horizontal, 10).padding(.bottom, 6)
            ScrollView {
                VStack(alignment: .leading, spacing: 2) {
                    if allowNone { row("Désactivés", selected: !tracks.contains(where: \.selected)) { select(nil, type) } }
                    ForEach(tracks) { t in row(t.label, selected: t.selected) { select(t, type) } }
                    if type == "sub", let a = syncActions, tracks.contains(where: \.selected) { syncSection(a) }
                    if tracks.isEmpty && !allowNone { Text("Aucune piste").foregroundStyle(.secondary).padding(10) }
                    if type == "sub", let add = addSubtitles {
                        if tracks.isEmpty {
                            Text("Ce flux n'a pas de sous-titres.").font(.system(size: 11)).foregroundStyle(.secondary).padding(.horizontal, 10)
                        }
                        Button("Ajouter un fichier…", action: add).buttonStyle(.link).font(.system(size: 12)).padding(.horizontal, 10).padding(.top, 6)
                    }
                    if type == "sub", let search = searchOnline { onlineSection(search) }
                }
            }
        }
        .padding(14)
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    /// Calage : décalage (− / +), vitesse si le sous-titre vient d'une vidéo à une autre cadence, calage sur les voix.
    @ViewBuilder private func syncSection(_ a: PlayerActions) -> some View {
        let s = sync ?? SubSync(canRetime: false)
        Text("CALAGE").font(.system(size: 10, weight: .heavy)).foregroundStyle(.secondary).padding(.horizontal, 10).padding(.top, 8)
        HStack(spacing: 6) {
            Button { a.nudgeSubDelay(-0.1) } label: { Image(systemName: "minus") }.help("Plus tôt de 0,1 s (Z ; ⇧Z : 1 s)")
            Text(SubDelayText.label(s.total)).font(.system(size: 12, weight: .semibold).monospacedDigit()).frame(minWidth: 52)
            Button { a.nudgeSubDelay(0.1) } label: { Image(systemName: "plus") }.help("Plus tard de 0,1 s (X ; ⇧X : 1 s)")
            Spacer()
            if s.total != 0 || s.ratio != 1 {
                Button("Remettre") { a.resetSubTiming() }.buttonStyle(.link).font(.system(size: 11))
            }
        }
        .buttonStyle(.borderless).padding(.horizontal, 10)
        HStack(spacing: 10) {
            Button("◀ Réplique d'avant") { a.stepSubtitle(-1) }
                .help("Sous-titres en avance : au moment où la réplique est dite, affiche celle d'avant maintenant (⇧C)")
            Button("Réplique suivante ▶") { a.stepSubtitle(1) }
                .help("Sous-titres en retard : au moment où la réplique est dite, affiche la suivante maintenant (C)")
        }
        .buttonStyle(.link).font(.system(size: 11)).padding(.horizontal, 10)
        if s.canRetime {
            Menu {
                ForEach(SubtitleAligner.ratios.indices, id: \.self) { i in
                    let r = SubtitleAligner.ratios[i]
                    Button((abs(r.ratio - s.ratio) < 1e-6 ? "✓ " : "") + r.label) { a.setSubRatio(r.ratio) }
                }
            } label: {
                Text("Vitesse : " + SubtitleAligner.label(ratio: s.ratio)).font(.system(size: 12))
            }
            .menuStyle(.borderlessButton).fixedSize().padding(.horizontal, 10)
            .help("Si l'écart grandit au fil du film : le sous-titre a été fait pour une vidéo à une autre cadence")
            switch s.status {
            case .analysing(let step):
                HStack(spacing: 6) {
                    ProgressView().controlSize(.small)
                    Text("Écoute des voix…" + (step.map { " " + $0 } ?? "")).font(.system(size: 12))
                }
                    .padding(.horizontal, 10).padding(.top, 2)
            case .done(let m), .failed(let m):
                Text(m).font(.system(size: 11)).foregroundStyle(.secondary).padding(.horizontal, 10)
                    .fixedSize(horizontal: false, vertical: true)
                Button("Recaler sur les voix", action: a.autoSyncSubtitle).buttonStyle(.link).font(.system(size: 12)).padding(.horizontal, 10)
            case .idle:
                Button("Caler sur les voix", action: a.autoSyncSubtitle).buttonStyle(.link).font(.system(size: 12)).padding(.horizontal, 10)
                    .help("Écoute le son et cale le sous-titre dessus, écart d'images/s compris")
            }
        }
    }

    /// « Chercher en ligne » : les sous-titres du titre chez OpenSubtitles, langue préférée d'abord.
    /// Les langues proposées : celles des Réglages d'abord, puis les plus courantes.
    static let onlineLanguages: [(String, String)] = [
        ("fr", "Français"), ("en", "Anglais"), ("es", "Espagnol"), ("de", "Allemand"), ("it", "Italien"),
        ("pt", "Portugais"), ("pt-br", "Portugais (Brésil)"), ("nl", "Néerlandais"), ("ar", "Arabe"),
        ("ru", "Russe"), ("ja", "Japonais"), ("ko", "Coréen"), ("zh-cn", "Chinois"),
    ]
    static func languageName(_ code: String) -> String {
        onlineLanguages.first { $0.0 == code.lowercased() }?.1 ?? code.uppercased()
    }

    @ViewBuilder private func onlineLanguagePicker(_ a: PlayerActions) -> some View {
        let current = a.onlineSubtitleLanguage
        HStack(spacing: 6) {
            Text("Langue").font(.system(size: 12)).foregroundStyle(.secondary)
            Menu {
                ForEach(Self.onlineLanguages, id: \.0) { code, name in
                    Button { a.searchSubtitles(language: code) } label: {
                        if code == current { Label(name, systemImage: "checkmark") } else { Text(name) }
                    }
                }
            } label: {
                Text(Self.languageName(current)).font(.system(size: 12, weight: .semibold))
            }
            .menuStyle(.borderlessButton).fixedSize()
            Spacer()
        }
        .padding(.horizontal, 10).padding(.top, 6)
        .help("Change la langue des sous-titres cherchés en ligne pour ce titre (gardée pour les épisodes suivants).")
    }

    @ViewBuilder private func onlineSection(_ search: @escaping () -> Void) -> some View {
        if let a = syncActions, online != .searching { onlineLanguagePicker(a) }
        switch online {
        case .idle:
            Button("Sous-titres en ligne", action: search).buttonStyle(.link).font(.system(size: 12)).padding(.horizontal, 10).padding(.top, 4)
        case .searching:
            HStack(spacing: 6) { ProgressView().controlSize(.small); Text("Recherche du meilleur sous-titre…").font(.system(size: 12)) }.padding(10)
        case .message(let m):
            Text(m).font(.system(size: 11)).foregroundStyle(.secondary).padding(.horizontal, 10).padding(.top, 6)
                .fixedSize(horizontal: false, vertical: true)
            Button("Réessayer", action: search).buttonStyle(.link).font(.system(size: 12)).padding(.horizontal, 10)
        case .embedded(let label):
            Text("Sous-titres de la vidéo choisis (\(label)) : déjà calés, rien à télécharger.")
                .font(.system(size: 11)).foregroundStyle(.secondary).padding(.horizontal, 10).padding(.top, 6)
                .fixedSize(horizontal: false, vertical: true)
            if let a = syncActions {
                Button("Chercher quand même en ligne", action: a.searchSubtitlesOnline).buttonStyle(.link).font(.system(size: 12))
                    .padding(.horizontal, 10)
            }
        case .results(let list):
            Text("EN LIGNE").font(.system(size: 10, weight: .heavy)).foregroundStyle(.secondary).padding(.horizontal, 10).padding(.top, 8)
            ForEach(list) { r in
                row(Self.onlineLabel(r), selected: r.id == loadedOnline) { pickOnline(r.id) }
                    .help(Self.onlineHelp(r))
            }
            if let left = OpenSubtitlesAccount.shared.remainingText {
                Text(left).font(.system(size: 11)).foregroundStyle(.secondary).padding(.horizontal, 10)
            }
        }
    }

    /// « FR · Ce fichier · Film.2024.1080p… · SME » (découpé : sinon le compilateur peine à typer l'expression).
    private static func onlineLabel(_ r: SubtitleResult) -> String {
        var parts = [r.language.uppercased()]
        if r.hashMatch { parts.append("Ce fichier") }
        parts.append(r.release)
        if r.hearingImpaired { parts.append("SME") }
        if r.machineTranslated { parts.append("traduction auto") }
        return parts.joined(separator: " · ")
    }

    private static func onlineHelp(_ r: SubtitleResult) -> String {
        var parts = [r.release, "\(r.downloads) téléchargements"]
        if r.hashMatch { parts.append("envoyé pour exactement ce fichier") }
        if let f = r.fps {
            let fps = String(format: "%.3f", f).replacingOccurrences(of: ".", with: ",")
            parts.append("fait pour \(fps) i/s")
        }
        return parts.joined(separator: " — ")
    }

    private func row(_ label: String, selected: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack(spacing: 8) {
                Image(systemName: "checkmark").font(.system(size: 11, weight: .bold)).opacity(selected ? 1 : 0)
                Text(label).font(.system(size: 13, weight: selected ? .semibold : .regular)).lineLimit(1)
                Spacer()
            }
            .padding(.horizontal, 10).padding(.vertical, 7)
            .background(selected ? Color.white.opacity(0.1) : Color.clear, in: RoundedRectangle(cornerRadius: 7))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }
}

/// Le son, comme dans QuickTime : l'icône (clic : couper / remettre) et un petit curseur toujours visible à côté.
/// Rien ne se déroule ni ne bouge ; la molette sur le curseur et ↑ ↓ règlent aussi le volume.
struct VolumeControl: View {
    let volume: Double
    var muted = false
    let set: (Double) -> Void
    let mute: () -> Void

    /// L'icône de l'état réel : coupé (ou à 0), puis une, deux ou trois ondes selon le volume.
    static func icon(volume: Double, muted: Bool) -> String { VolumeIcon.name(volume: volume, muted: muted) }

    var body: some View {
        HStack(spacing: 8) {
            Button(action: mute) {
                Image(systemName: Self.icon(volume: volume, muted: muted))
                    .font(.system(size: 13, weight: .semibold))
                    .frame(width: 18)
                    .contentTransition(.symbolEffect(.replace))
            }
            .buttonStyle(GlassCircle(size: 38))
            .help(muted ? "Remettre le son (M)" : "Couper le son (M)")
            VolumeBar(value: min(volume, 100), set: set)
                .frame(width: 84)
                .opacity(muted ? 0.35 : 1)
                .overlay(ScrollCatcher { delta in set(min(150, max(0, volume + delta * 2))) })
                .help("Volume : \(Int(volume)) % (↑ ↓, molette)")
        }
        .fixedSize()
    }
}

/// Curseur de volume « Loge » : rail clair, partie remplie en laiton, bouton ivoire (le Slider mini du système
/// se réduisait à un point blanc sur la vidéo).
private struct VolumeBar: View {
    let value: Double
    let set: (Double) -> Void

    var body: some View {
        GeometryReader { g in
            let w = max(1, g.size.width)
            let x = w * CGFloat(min(100, max(0, value)) / 100)
            ZStack(alignment: .leading) {
                Capsule().fill(.white.opacity(0.28)).frame(height: 4)
                Capsule().fill(Theme.gold).frame(width: x, height: 4)
                Circle().fill(Theme.ivory).frame(width: 12, height: 12)
                    .shadow(color: .black.opacity(0.4), radius: 2)
                    .offset(x: min(max(0, x - 6), w - 12))
            }
            .frame(maxHeight: .infinity)
            .contentShape(Rectangle())
            .gesture(DragGesture(minimumDistance: 0).onChanged { v in
                set(Double(min(max(0, v.location.x / w), 1)) * 100)
            })
        }
        .frame(height: 20)
        .accessibilityElement()
        .accessibilityLabel("Volume")
        .accessibilityValue("\(Int(value)) %")
        .accessibilityAdjustableAction { dir in
            switch dir {
            case .increment: set(min(100, value + 5))
            case .decrement: set(max(0, value - 5))
            @unknown default: break
            }
        }
    }
}

/// La molette (ou deux doigts sur le trackpad) au-dessus d'une vue, sans gêner les clics.
private struct ScrollCatcher: NSViewRepresentable {
    let onScroll: (Double) -> Void
    final class V: NSView {
        var onScroll: (Double) -> Void = { _ in }
        override func scrollWheel(with e: NSEvent) {
            let d = e.hasPreciseScrollingDeltas ? e.scrollingDeltaY / 4 : e.scrollingDeltaY
            if d != 0 { onScroll(Double(d)) }
        }
        override func hitTest(_ point: NSPoint) -> NSView? {
            // seulement pour la molette : les clics et glissés vont au curseur
            NSApp.currentEvent?.type == .scrollWheel ? super.hitTest(point) : nil
        }
    }
    func makeNSView(context: Context) -> V { let v = V(); v.onScroll = onScroll; return v }
    func updateNSView(_ v: V, context: Context) { v.onScroll = onScroll }
}

struct GlassCircle: ButtonStyle {
    var size: CGFloat = 40
    var filled = true
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .foregroundStyle(.white)
            .frame(width: size, height: size)
            .background { if filled { ZStack { Circle().fill(.ultraThinMaterial); Circle().fill(Theme.bordeaux.opacity(0.5)); Circle().fill(Theme.ivory.opacity(0.05)) } } }
            .overlay { if filled { Circle().strokeBorder(Theme.glassStroke) } }
            .scaleEffect(configuration.isPressed ? 0.9 : 1)
            .contentShape(Circle())
    }
}

/// Bouton lecture/pause : velours rouge cerclé de laiton, avec un léger halo.
struct VelvetCircle: ButtonStyle {
    var size: CGFloat = 70
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .foregroundStyle(.white)
            .frame(width: size, height: size)
            .background(Circle().fill(Theme.accent))
            .overlay(Circle().strokeBorder(Theme.gold, lineWidth: 1.5))
            .shadow(color: Theme.accent.opacity(0.5), radius: 18)
            .scaleEffect(configuration.isPressed ? 0.92 : 1)
            .contentShape(Circle())
    }
}

struct GlassCapsule: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .foregroundStyle(.white)
            .logeGlass(Capsule())
            .scaleEffect(configuration.isPressed ? 0.95 : 1)
    }
}

/// Barre de lecture fine qui s'épaissit au survol ; l'aperçu du temps suit la souris.
struct Scrubber: View {
    let position: Double
    let duration: Double
    let chapters: [Chapter]
    /// Copie d'essai : survol simulé.
    let forcedHover: Double?
    let thumbnail: (Double) -> NSImage?
    let onHoverTime: (Double?) -> Void
    let onSeek: (Double) -> Void
    @State private var dragValue: Double?
    @State private var hoverX: CGFloat?

    var body: some View {
        GeometryReader { geo in
            let w = max(1, geo.size.width)
            let value = dragValue ?? position
            let frac = duration > 0 ? min(1, max(0, value / duration)) : 0
            let previewX: CGFloat? = dragValue != nil ? w * frac
                : hoverX ?? forcedHover.map { duration > 0 ? w * $0 / duration : 0 }
            let previewTime = previewX.map { Double($0 / w) * duration }
            let active = previewX != nil
            ZStack(alignment: .leading) {
                Capsule().fill(.white.opacity(0.25))
                Capsule().fill(Theme.gold).frame(width: w * frac)
            }
            .frame(height: active ? 8 : 4)
            .overlay(alignment: .bottomLeading) {
                if let x = previewX, let t = previewTime, duration > 0 {
                    let pw = TimelinePreview.width
                    TimelinePreview(time: t, image: thumbnail(t), chapter: chapterTitle(at: t))
                        .fixedSize(horizontal: false, vertical: true)
                        .frame(width: pw)
                        .offset(x: min(max(0, x - pw / 2), max(0, w - pw)), y: -20)
                }
            }
            .onChange(of: previewTime) { _, t in onHoverTime(t) }
            .frame(maxHeight: .infinity)
            .contentShape(Rectangle())
            .onContinuousHover { phase in
                if case .active(let p) = phase { hoverX = min(max(0, p.x), w) } else { hoverX = nil }
            }
            .gesture(DragGesture(minimumDistance: 0)
                .onChanged { g in dragValue = max(0, min(duration, Double(g.location.x / w) * duration)) }
                .onEnded { _ in
                    if let d = dragValue { onSeek(d) }
                    dragValue = nil
                })
            .animation(.easeOut(duration: 0.15), value: active)
        }
        .frame(height: 18)
        .onDisappear { onHoverTime(nil) }
    }

    private func chapterTitle(at t: Double) -> String? {
        guard let title = chapters.last(where: { $0.start <= t })?.title.trimmingCharacters(in: .whitespaces), !title.isEmpty,
              title.range(of: #"^[\d:.,]+$"#, options: .regularExpression) == nil else { return nil }
        return title
    }
}

/// Une version d'un titre en streaming (« Full HD · VF »), avec le nom du fournisseur en détail.
struct VersionOption: Identifiable, Hashable {
    var id: String
    var label: String
    var detail: String
}

enum SpeedText {
    /// « 1× », « 1,25× », « 0,75× ».
    static func label(_ v: Double) -> String { String(format: "%g×", v).replacingOccurrences(of: ".", with: ",") }
}

/// Touche ? : les raccourcis du lecteur, sur une carte qu'Échap ou un clic referme.
struct ShortcutsHelp: View {
    let live: Bool
    let close: () -> Void

    private var rows: [(String, String)] {
        var r: [(String, String)] = [("Espace", "Lecture / pause"), ("← →", "Reculer / avancer de 5 s (⇧ : 1 min)")]
        if live {
            r += [("↑ ↓", "Chaîne précédente / suivante"), ("0–9", "Aller à une chaîne"), ("⌫", "Chaîne d'avant"), ("*", "Favori")]
        } else {
            r += [("↑ ↓", "Volume"), ("[ ] =", "Plus lent, plus vite, vitesse normale"), ("N / ⇧N", "Épisode suivant / précédent"),
                  ("E", "Tous les épisodes"), ("Entrée", "Passer l'intro, lancer l'épisode suivant"),
                  ("Z / X", "Sous-titres plus tôt / plus tard de 0,1 s (⇧ : 1 s)"),
                  ("C / ⇧C", "Caler sur la réplique qu'on entend : la suivante / celle d'avant")]
        }
        r += [("M", "Couper / remettre le son"), ("A / S", "Piste audio / sous-titres suivants"), ("F", "Plein écran"),
              ("⇧P", "Mini-lecteur"), ("I", "Informations"), ("Échap", "Fermer")]
        return r
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Raccourcis").font(.system(size: 18, weight: .bold))
            Grid(alignment: .leading, horizontalSpacing: 18, verticalSpacing: 7) {
                ForEach(rows, id: \.0) { k, v in
                    GridRow {
                        Text(k).font(.system(size: 13, weight: .semibold).monospaced()).foregroundStyle(.white)
                        Text(v).font(.system(size: 13)).foregroundStyle(.white.opacity(0.8))
                    }
                }
            }
        }
        .padding(24)
        .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 18, style: .continuous))
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .contentShape(Rectangle())
        .onTapGesture(perform: close)
    }
}

/// Bouton « Regarder sur la télé » du lecteur : la liste des télés, puis l'envoi.
struct CastButton: View {
    let actions: PlayerActions
    @Binding var open: Bool
    var body: some View {
        Button { open.toggle() } label: { Image(systemName: "tv").font(.system(size: 14, weight: .bold)) }
            .buttonStyle(GlassCircle(size: 38))
            .help("Regarder sur la télé")
            .popover(isPresented: $open, arrowEdge: .top) {
                CastPicker { d in open = false; actions.castTo(d) }
            }
    }
}
