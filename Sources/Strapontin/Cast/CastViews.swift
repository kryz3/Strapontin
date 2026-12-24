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
                    if let sub = m.subtitleFile, session.device?.capabilities.subtitles != CastCapabilities.SubtitleSupport.none {
                        Label("Sous-titres envoyés : \(sub.lastPathComponent)", systemImage: "captions.bubble")
                            .font(.system(size: 11)).foregroundStyle(.secondary)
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
