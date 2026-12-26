import StrapontinCore
import SwiftUI

/// Liste des télés, dans le lecteur (bouton « Caster ») : recherche, état de chacune, et envoi.
struct CastPicker: View {
    /// Appelé avec la télé choisie.
    var choose: (CastDevice) -> Void
    @ObservedObject private var cast = CastController.shared

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text("Regarder sur la télé").font(.system(size: 14, weight: .semibold))
                Spacer()
                if cast.scanning { ProgressView().controlSize(.small) }
                else { Button { Task { await cast.scan() } } label: { Image(systemName: "arrow.clockwise") }.buttonStyle(.borderless).help("Chercher à nouveau") }
            }
            if cast.devices.isEmpty && cast.scanning {
                Text("Recherche des télés sur le réseau…").font(.system(size: 12)).foregroundStyle(.secondary)
            }
            ForEach(cast.devices) { d in
                HStack(spacing: 10) {
                    Image(systemName: "tv").font(.system(size: 18)).frame(width: 26)
                    VStack(alignment: .leading, spacing: 2) {
                        Text(d.name).font(.system(size: 13, weight: .medium)).fixedSize(horizontal: false, vertical: true)
                        Text([d.manufacturer, d.model].compactMap { $0 }.joined(separator: " · ")).font(.system(size: 11)).foregroundStyle(.secondary)
                        // l'état, dit d'après ce qu'on a vraiment mesuré
                        HStack(spacing: 4) {
                            let checking = cast.scanning && !cast.confirmed.contains(d.id)
                            if checking || (d.standby && cast.awaiting.contains(d.id)) {
                                ProgressView().controlSize(.mini)
                            } else {
                                Circle().fill(d.standby ? Color.gray : Color.green).frame(width: 7, height: 7)
                            }
                            Text(checking ? "vérification…" : d.standby ? (cast.awaiting.contains(d.id) ? "vue sur le réseau, pas encore prête : nouvel essai toutes les 5 s"
                                              : d.mac == nil ? "ne répond pas : éteinte, ou pas sur ce wifi" : "ne répond pas : allumage à distance possible")
                                           : "allumée, prête")
                                .font(.system(size: 11)).foregroundStyle(.primary)
                        }
                    }
                    Spacer(minLength: 8)
                    if !d.standby {
                        Button("Envoyer") { choose(d) }
                            .buttonStyle(.borderedProminent).controlSize(.regular).fixedSize()
                    } else if d.mac != nil {
                        Button("Allumer et envoyer") { choose(d) }.controlSize(.regular).fixedSize()
                            .help("La télé est allumée par le réseau, puis la vidéo lui est envoyée")
                    }
                }
                .padding(.vertical, 2)
            }
            if let w = cast.waking {
                Label("Allumage de \(w)…", systemImage: "power").font(.system(size: 12)).foregroundStyle(.secondary)
            }
            if cast.localNetworkBlocked {
                Button("Ouvrir le réglage Réseau local") {
                    NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_LocalNetwork")!)
                }
                .buttonStyle(.borderedProminent)
            }
            if let p = cast.scanProblem {
                Label { Text(p).foregroundStyle(.primary) } icon: { Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange) }
                    .font(.system(size: 12)).fixedSize(horizontal: false, vertical: true)
            }
            Text("Télés compatibles DLNA (Samsung, LG, Sony, Philips…) sur le même wifi que le Mac.")
                .font(.system(size: 11)).foregroundStyle(.tertiary).fixedSize(horizontal: false, vertical: true)
        }
        .padding(14)
        .frame(width: 430)
        .task { await cast.watchWhileOpen() }   // à chaque ouverture, puis toutes les 8 s tant qu'il est ouvert
    }
}

/// La télécommande : ce que la télé lit vraiment, et tout ce qu'il faut pour la piloter. Raccourcis clavier :
/// espace (lecture/pause), ← → (10 s), ⇧← ⇧→ (30 s), ↑ ↓ (volume), M (muet), N / P (suivant / précédent), Échap (arrêter).
struct CastRemoteView: View {
    @ObservedObject private var cast = CastController.shared
    @ObservedObject private var session = CastController.shared.session
    @State private var dragging: Double?
    @State private var showKeys = false

    var body: some View {
        VStack(spacing: 16) {
            header
            Divider().opacity(0.3)
            if let m = session.media {
                VStack(spacing: 4) {
                    Text(m.title).font(.system(size: 18, weight: .bold)).multilineTextAlignment(.center).lineLimit(2)
                    if let s = m.subtitle { Text(s).font(.system(size: 13)).foregroundStyle(.secondary) }
                    if let p = session.plan {
                        Text(p.reason).font(.system(size: 11)).foregroundStyle(.tertiary)
                    }
                }
            } else {
                Text("Rien en cours sur la télé").foregroundStyle(.secondary)
                // un envoi qui n'a pas pu partir : dit ici, jamais en silence
                if let p = cast.scanProblem {
                    Label { Text(p).foregroundStyle(.primary) } icon: { Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange) }
                        .font(.system(size: 13)).fixedSize(horizontal: false, vertical: true)
                    if cast.localNetworkBlocked {
                        Button("Ouvrir le réglage Réseau local") {
                            NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_LocalNetwork")!)
                        }.buttonStyle(.borderedProminent)
                    }
                }
            }
            status
            progress
            transport
            volume
            if session.media != nil { tracksPanel }
            if !cast.episodeList.isEmpty { episodesPanel }
            samsungKeys
            Spacer(minLength: 0)
        }
        .padding(20)
        .frame(width: 420)
        .frame(maxHeight: .infinity, alignment: .top)
        .background(Color(nsColor: .windowBackgroundColor))
        .background(shortcuts)
    }

    private var header: some View {
        HStack(spacing: 10) {
            Image(systemName: "tv.fill").font(.system(size: 22))
            VStack(alignment: .leading, spacing: 2) {
                Text(session.device?.name ?? "Aucune télé").font(.system(size: 14, weight: .semibold))
                Text(phaseText).font(.system(size: 12)).foregroundStyle(phaseColor)
            }
            Spacer()
            if session.isActive {
                Button(role: .destructive) { Task { await session.stop() } } label: { Label("Arrêter", systemImage: "stop.fill") }
                    .help("Arrêter la lecture sur la télé (Échap)")
            } else if session.device != nil {
                Button("Fermer") { Task { await session.stop(); cast.closeRemote() } }
            }
        }
    }

    private var phaseText: String {
        if let w = cast.waking { return "Allumage de \(w)…" }
        switch session.phase {
        case .idle: return "En attente"
        case .preparing(let s): return s
        case .playing: return "Lecture sur la télé"
        case .paused: return "En pause"
        case .buffering: return session.fetched ? "La télé charge la vidéo…" : "En attente de la télé…"
        case .ended: return "Terminé"
        case .reconnecting: return "La télé ne répond plus : nouvel essai…"
        case .failed: return "Problème"
        }
    }

    private var phaseColor: Color {
        switch session.phase {
        case .playing: return .green
        case .failed, .reconnecting: return .orange
        default: return .secondary
        }
    }

    @ViewBuilder private var status: some View {
        if case .failed(let e) = session.phase {
            VStack(alignment: .leading, spacing: 8) {
                Label { Text(e.localizedDescription).foregroundStyle(.primary) } icon: {
                    Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange)
                }
                    .font(.system(size: 13)).fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
                HStack {
                    Button("Réessayer") { Task { await session.retry() } }.buttonStyle(.borderedProminent)
                    if e == .localNetworkDenied {
                        Button("Ouvrir les réglages") {
                            NSWorkspace.shared.open(URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_LocalNetwork")!)
                        }
                    }
                    if case .deviceUnreachable = e, let d = session.device, d.mac != nil {
                        Button("Allumer la télé") { cast.wake(d) }
                    }
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(12)
            .background(Color.orange.opacity(0.12), in: RoundedRectangle(cornerRadius: 10))
        }
        switch cast.remoteState {
        case .waitingApproval:
            Label("Réponds « Autoriser » sur l'écran de la télé pour utiliser ses touches.", systemImage: "hand.raised.fill")
                .font(.system(size: 12)).foregroundStyle(.primary).fixedSize(horizontal: false, vertical: true)
        case .denied:
            Text(CastError.authorizationDenied(session.device?.name ?? "La télé").localizedDescription)
                .font(.system(size: 12)).foregroundStyle(.primary).fixedSize(horizontal: false, vertical: true)
        default: EmptyView()
        }
    }

    private var progress: some View {
        let d = session.duration ?? 0
        let live = session.media?.isLive ?? false
        return VStack(spacing: 4) {
            if live {
                HStack { Circle().fill(.red).frame(width: 8, height: 8); Text("EN DIRECT").font(.system(size: 11, weight: .bold)); Spacer() }
            } else {
                Slider(value: Binding(get: { dragging ?? session.position }, set: { dragging = $0 }), in: 0...max(d, 1)) { editing in
                    if !editing, let t = dragging { Task { await session.seek(to: t) }; dragging = nil }
                }
                .disabled(!session.canSeek || d <= 0)
                HStack {
                    Text(Self.clock(dragging ?? session.position))
                    Spacer()
                    Text(d > 0 ? "−" + Self.clock(max(0, d - (dragging ?? session.position))) : "")
                }
                .font(.system(size: 11).monospacedDigit()).foregroundStyle(.secondary)
            }
        }
    }

    private var transport: some View {
        let n = cast.hasNeighbours
        return HStack(spacing: 18) {
            Button { Task { await session.step(-1) } } label: { Image(systemName: n.live ? "chevron.up" : "backward.end.fill") }
                .disabled(!n.previous).help(n.live ? "Chaîne précédente (P)" : "Épisode précédent (P)")
            if !(session.media?.isLive ?? false) {
                Button { Task { await session.skip(-30) } } label: { Image(systemName: "gobackward.30") }.help("−30 s (⇧←)")
                Button { Task { await session.skip(-10) } } label: { Image(systemName: "gobackward.10") }.help("−10 s (←)")
            }
            Button { Task { await session.togglePause() } } label: {
                Image(systemName: session.phase == .playing ? "pause.fill" : "play.fill").font(.system(size: 26))
            }
            .buttonStyle(.borderedProminent).controlSize(.large).help("Lecture / pause (espace)")
            if !(session.media?.isLive ?? false) {
                Button { Task { await session.skip(10) } } label: { Image(systemName: "goforward.10") }.help("+10 s (→)")
                Button { Task { await session.skip(30) } } label: { Image(systemName: "goforward.30") }.help("+30 s (⇧→)")
            }
            Button { Task { await session.step(1) } } label: { Image(systemName: n.live ? "chevron.down" : "forward.end.fill") }
                .disabled(!n.next).help(n.live ? "Chaîne suivante (N)" : "Épisode suivant (N)")
        }
        .font(.system(size: 18))
        .disabled(!session.isActive)
    }

    private var volume: some View {
        HStack(spacing: 10) {
            Button { Task { await session.toggleMute() } } label: {
                Image(systemName: session.muted ? "speaker.slash.fill" : "speaker.wave.2.fill")
            }
            .help("Couper le son (M)")
            if session.device?.capabilities.hasVolume == true {
                Slider(value: Binding(get: { Double(session.volume ?? 20) }, set: { v in Task { await session.setVolume(Int(v)) } }), in: 0...100)
                Text("\(session.volume ?? 0)").font(.system(size: 11).monospacedDigit()).frame(width: 28)
            } else {
                Text("Volume réglé sur la télé").font(.system(size: 12)).foregroundStyle(.secondary)
            }
        }
        .disabled(session.device == nil)
    }

    @ViewBuilder private var samsungKeys: some View {
        if session.device?.capabilities.remoteKeys == true {
            DisclosureGroup(isExpanded: $showKeys) {
                VStack(spacing: 8) {
                    Grid(horizontalSpacing: 8, verticalSpacing: 8) {
                        GridRow { Color.clear.frame(width: 1); key(.up, "chevron.up"); Color.clear.frame(width: 1) }
                        GridRow { key(.left, "chevron.left"); key(.enter, "circle.fill"); key(.right, "chevron.right") }
                        GridRow { Color.clear.frame(width: 1); key(.down, "chevron.down"); Color.clear.frame(width: 1) }
                    }
                    HStack(spacing: 8) {
                        key(.back, "arrow.uturn.backward"); key(.home, "house.fill"); key(.source, "rectangle.on.rectangle")
                        key(.volumeDown, "speaker.minus"); key(.volumeUp, "speaker.plus"); key(.power, "power")
                    }
                    Text("Touches de la télécommande Samsung — pas encore essayées sur une vraie télé.")
                        .font(.system(size: 10)).foregroundStyle(.tertiary).fixedSize(horizontal: false, vertical: true)
                }
                .padding(.top, 6)
            } label: { Label("Télécommande de la télé", systemImage: "appletvremote.gen4.fill").font(.system(size: 12, weight: .semibold)) }
        }
    }

    private func key(_ k: RemoteKey, _ icon: String) -> some View {
        Button { cast.press(k) } label: { Image(systemName: icon).frame(width: 30, height: 22) }
    }

    /// Raccourcis clavier de la fenêtre.
    // MARK: sous-titres, son, épisodes (comme dans le lecteur du Mac ; ce que la télé ne sait pas faire est dit, pas caché)

    @State private var showOnline = false
    @State private var showEpisodes = false

    private var subtitleLabel: String {
        switch session.subtitleChoice {
        case .none: return "Aucun"
        case .file(let u): return u.lastPathComponent
        case .downloaded(let r): return r
        case .embedded(let i): return session.tracks.first { $0.index == i }?.label ?? "Piste \(i)"
        }
    }

    private var tracksPanel: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 8) {
                Image(systemName: "captions.bubble").frame(width: 18)
                Menu {
                    Button("Aucun") { Task { await session.setSubtitles(.none) } }
                    let subs = session.tracks.filter { $0.kind == .subtitle }
                    if !subs.isEmpty {
                        Section("Dans la vidéo") {
                            ForEach(subs) { t in
                                // en image (Blu-ray, DVD) : le Mac les lit et les change en texte (une fois, gardé ensuite)
                                Button(t.label + (t.isText ? "" : " — lus et changés en texte par le Mac")) {
                                    Task { await session.setSubtitles(.embedded(t.index)) }
                                }
                            }
                        }
                    }
                    let side = cast.sidecarSubtitles
                    if !side.isEmpty {
                        Section("À côté du fichier") {
                            ForEach(side, id: \.self) { u in Button(u.lastPathComponent) { Task { await session.setSubtitles(.file(u)) } } }
                        }
                    }
                    Divider()
                    Button("Chercher en ligne…") { showOnline = true; Task { await cast.searchOnlineSubtitles() } }
                    Button("Choisir un fichier…") {
                        let panel = NSOpenPanel()
                        panel.allowedContentTypes = [.init(filenameExtension: "srt")!]
                        if panel.runModal() == .OK, let u = panel.url { Task { await session.setSubtitles(.file(u)) } }
                    }
                } label: { Text("Sous-titres : \(subtitleLabel)").lineLimit(1) }
                .disabled(session.subtitlesUnavailable != nil)
                if session.subtitleChoice != .none {
                    Button { Task { await session.shiftSubtitles(by: -0.5) } } label: { Text("Z") }.help("Sous-titres 0,5 s plus tôt")
                    Button { Task { await session.shiftSubtitles(by: 0.5) } } label: { Text("X") }.help("Sous-titres 0,5 s plus tard")
                    if session.subtitleShift != 0 {
                        Text(String(format: "%+.1f s", session.subtitleShift)).font(.system(size: 11).monospacedDigit()).foregroundStyle(.secondary)
                    }
                }
            }
            // que des sous-titres en image : on regarde tout de suite s'il en existe en texte en ligne (plus rapide)
            if session.subtitleChoice == .none, !imageOnly.isEmpty, !cast.onlineResults.isEmpty {
                Button {
                    showOnline = true
                } label: {
                    Label("\(cast.onlineResults.count) sous-titres en texte trouvés en ligne, envoyables tout de suite", systemImage: "sparkles")
                        .font(.system(size: 11))
                }
                .buttonStyle(.link)
            }
            if let w = session.subtitleWork {
                HStack(spacing: 8) {
                    ProgressView(value: w).frame(width: 120)
                    Text("Lecture des sous-titres en image… \(Int(w * 100)) %").font(.system(size: 11)).foregroundStyle(.secondary)
                }
                Text("Une fois prêts, la télé les reçoit et la vidéo reprend au même endroit. Plus rapide : « Chercher en ligne… ».")
                    .font(.system(size: 11)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            } else if let why = session.subtitlesUnavailable {
                Text("Sous-titres indisponibles : \(why).").font(.system(size: 11)).foregroundStyle(.secondary)
            } else if session.subtitleChoice != .none {
                Text("La télé les reçoit avec la vidéo, qui reprend au même endroit à chaque changement.")
                    .font(.system(size: 11)).foregroundStyle(.secondary)
            }
            HStack(spacing: 8) {
                Image(systemName: "speaker.wave.2").frame(width: 18)
                let audios = session.tracks.filter { $0.kind == .audio }
                Menu {
                    ForEach(audios) { t in
                        Button((t.index == session.media?.format?.audioIndex ? "✓ " : "") + t.label) { Task { await session.setAudioTrack(t.index) } }
                    }
                } label: {
                    Text("Son : " + (audios.first { $0.index == session.media?.format?.audioIndex }?.label ?? audios.first(where: \.isDefault)?.label ?? "piste par défaut")).lineLimit(1)
                }
                .disabled(audios.count < 2 || session.media?.isLive == true)
            }
            if session.media?.isLive == true {
                Text("Son : une chaîne en direct garde sa piste son.").font(.system(size: 11)).foregroundStyle(.secondary)
            } else if session.tracks.filter({ $0.kind == .audio }).count < 2, !session.tracks.isEmpty {
                Text("Son : une seule piste dans cette vidéo.").font(.system(size: 11)).foregroundStyle(.secondary)
            }
        }
        .font(.system(size: 13))
        .frame(maxWidth: .infinity, alignment: .leading)
        .popover(isPresented: $showOnline, arrowEdge: .bottom) { onlinePicker }
        .onChange(of: session.tracks) { _, t in
            let subs = t.filter { $0.kind == .subtitle }
            if !subs.isEmpty, subs.allSatisfy({ !$0.isText }), cast.onlineResults.isEmpty, !cast.onlineSearching {
                Task { await cast.searchOnlineSubtitles() }
            }
        }
    }

    /// Pistes de sous-titres toutes en image (Blu-ray) : vide s'il y a du texte.
    private var imageOnly: [MediaTrack] {
        let subs = session.tracks.filter { $0.kind == .subtitle }
        return subs.allSatisfy { !$0.isText } ? subs : []
    }

    private var onlinePicker: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Sous-titres en ligne").font(.headline)
            if cast.onlineSearching { ProgressView().controlSize(.small) }
            if let p = cast.onlineProblem { Text(p).font(.system(size: 12)).fixedSize(horizontal: false, vertical: true) }
            ScrollView {
                VStack(alignment: .leading, spacing: 4) {
                    ForEach(cast.onlineResults) { r in
                        Button {
                            showOnline = false
                            Task { await cast.pickOnline(r) }
                        } label: {
                            HStack {
                                Text(r.language.uppercased()).font(.system(size: 11, weight: .bold)).frame(width: 26)
                                Text(r.release).lineLimit(1)
                                Spacer()
                                if r.hashMatch { Image(systemName: "checkmark.seal").help("Fait pour ce fichier précis") }
                            }.contentShape(Rectangle())
                        }.buttonStyle(.plain)
                    }
                }
            }.frame(maxHeight: 260)
        }
        .padding(14)
        .frame(width: 380)
    }

    private var episodesPanel: some View {
        DisclosureGroup(isExpanded: $showEpisodes) {
            VStack(alignment: .leading, spacing: 2) {
                ForEach(cast.episodeList, id: \.index) { e in
                    Button { cast.jumpToEpisode(e.index) } label: {
                        HStack {
                            Image(systemName: e.current ? "play.fill" : "circle").font(.system(size: 9)).frame(width: 14)
                            Text(e.subtitle.map { "\($0) · \(e.title)" } ?? e.title).lineLimit(1)
                            Spacer()
                        }.contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .fontWeight(e.current ? .semibold : .regular)
                    .disabled(e.current)
                }
            }.padding(.top, 4)
        } label: {
            Label("Épisodes (\(cast.episodeList.count))", systemImage: "list.bullet")
        }
        .font(.system(size: 13))
    }

    private var shortcuts: some View {
        Group {
            Button("") { Task { await session.togglePause() } }.keyboardShortcut(.space, modifiers: [])
            Button("") { Task { await session.skip(-10) } }.keyboardShortcut(.leftArrow, modifiers: [])
            Button("") { Task { await session.skip(10) } }.keyboardShortcut(.rightArrow, modifiers: [])
            Button("") { Task { await session.skip(-30) } }.keyboardShortcut(.leftArrow, modifiers: .shift)
            Button("") { Task { await session.skip(30) } }.keyboardShortcut(.rightArrow, modifiers: .shift)
            Button("") { Task { await session.setVolume((session.volume ?? 20) + 5) } }.keyboardShortcut(.upArrow, modifiers: [])
            Button("") { Task { await session.setVolume((session.volume ?? 20) - 5) } }.keyboardShortcut(.downArrow, modifiers: [])
            Button("") { Task { await session.toggleMute() } }.keyboardShortcut("m", modifiers: [])
            Button("") { Task { await session.step(1) } }.keyboardShortcut("n", modifiers: [])
            Button("") { Task { await session.step(-1) } }.keyboardShortcut("p", modifiers: [])
            Button("") { Task { await session.stop() } }.keyboardShortcut(.escape, modifiers: [])
        }
        .opacity(0).frame(width: 0, height: 0).accessibilityHidden(true)
    }

    static func clock(_ s: Double) -> String {
        let t = Int(max(0, s))
        return t >= 3600 ? String(format: "%d:%02d:%02d", t / 3600, (t / 60) % 60, t % 60) : String(format: "%d:%02d", t / 60, t % 60)
    }
}

/// Bandeau en bas de la fenêtre principale tant que la télé lit quelque chose : ce qui passe, lecture/pause,
/// ouvrir la télécommande.
struct CastMiniBar: View {
    @ObservedObject private var cast = CastController.shared
    @ObservedObject private var session = CastController.shared.session

    var body: some View {
        if session.isActive || isFailed, let d = session.device {
            HStack(spacing: 12) {
                Image(systemName: "tv.fill").foregroundStyle(isFailed ? .orange : .green)
                VStack(alignment: .leading, spacing: 1) {
                    Text(session.media?.title ?? "").font(.system(size: 12, weight: .semibold)).lineLimit(1)
                    Text(isFailed ? "Problème sur \(d.name)" : "Sur \(d.name)").font(.system(size: 11)).foregroundStyle(.secondary)
                }
                Button { Task { await session.togglePause() } } label: {
                    Image(systemName: session.phase == .playing ? "pause.fill" : "play.fill")
                }.buttonStyle(.borderless).disabled(isFailed)
                Button("Télécommande") { cast.openRemote() }.controlSize(.small)
            }
            .padding(.horizontal, 14).padding(.vertical, 8)
            .background(.regularMaterial, in: Capsule())
        }
    }

    private var isFailed: Bool { if case .failed = session.phase { return true }; return false }
}

/// « Regarder sur la télé » à côté d'un bouton Lire : la dernière télé choisie d'abord, puis les autres.
/// `play` est le geste de « Lire » ; la lecture part sur la télé au lieu du Mac.
struct CastToTVMenu: View {
    let play: () -> Void
    var compact = false
    @ObservedObject private var cast = CastController.shared

    var body: some View {
        Menu {
            CastToTVItems(play: play)
        } label: {
            Image(systemName: "tv").font(.system(size: compact ? 13 : 16, weight: .semibold))
        }
        .menuIndicator(.hidden)
        .fixedSize()
        .help(cast.lastDevice.map { "Regarder sur \($0.name)" } ?? "Regarder sur la télé")
        .task { await cast.watchWhileOpen() }   // à chaque ouverture, puis toutes les 8 s tant qu'il est ouvert
    }
}

/// Les entrées du menu (réutilisées dans les menus contextuels des chaînes).
struct CastToTVItems: View {
    let play: () -> Void
    @ObservedObject private var cast = CastController.shared

    var body: some View {
        if let last = cast.lastDevice {
            Button("Sur \(last.name)\(last.standby ? " (l'allumer)" : "")") { cast.playOnTV(last, play) }
            Divider()
        }
        ForEach(cast.devices.filter { $0.id != cast.lastDevice?.id }) { d in
            Button("\(d.name)\(d.standby ? " (l'allumer)" : "")") { cast.playOnTV(d, play) }
        }
        if cast.devices.isEmpty { Text(cast.scanning ? "Recherche des télés…" : "Aucune télé trouvée") }
        Divider()
        Button("Chercher les télés") { Task { await cast.scan() } }
    }
}
