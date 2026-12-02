import AppKit
import StrapontinCore
import SwiftUI

/// Calage du sous-titre ajouté (téléchargé chez OpenSubtitles ou choisi sur le disque).
struct SubSync: Equatable {
    enum Status: Equatable { case idle, analysing, done(String), failed(String) }
    /// SRT lu par nos soins : on peut changer sa vitesse et le caler sur les voix. Sinon (ASS, VTT…), décalage seul.
    var canRetime: Bool
    /// Décalage et vitesse écrits dans la copie lue par mpv.
    var offset: Double = 0
    var ratio: Double = 1
    /// Décalage en plus, réglé à la main (option sub-delay de mpv).
    var delay: Double = 0
    var status: Status = .idle
    var total: Double { offset + delay }
}

enum SubDelayText {
    /// « +0,3 s », « −1,2 s », « 0 s ».
    static func label(_ d: Double) -> String {
        let v = (d * 10).rounded() / 10
        if v == 0 { return "0 s" }
        let n = String(format: "%.1f", abs(v)).replacingOccurrences(of: ".", with: ",")
        return (v > 0 ? "+" : "−") + n + " s"
    }
}

extension PlayerController {
    private var syncDir: URL {
        let dir = LibraryStore.shared.cacheDir.appendingPathComponent("sous-titres/calage", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }

    /// Nouveau titre : plus rien à caler, et le décalage de mpv (réglage global) revient à 0.
    func resetSubtitleSync() {
        syncTask?.cancel()
        syncTask = nil
        if let f = syncFile { try? FileManager.default.removeItem(at: f) }
        syncCues = nil
        syncFile = nil
        syncTrack = nil
        model.subSync = nil
        player.set("sub-delay", "0")
    }

    /// Ajoute un sous-titre et le sélectionne. Un SRT est relu et réécrit en UTF-8 dans une copie de travail : on peut
    /// ensuite changer sa vitesse ou le caler sur les voix sans toucher à l'original.
    func loadExternalSubtitle(_ url: URL, title: String) {
        resetSubtitleSync()
        let cues = (try? Data(contentsOf: url)).flatMap(SRT.decode).map(SRT.parse) ?? []
        if cues.count >= 5 {
            let work = syncDir.appendingPathComponent("\(UUID().uuidString.prefix(8)).srt")
            do {
                try Data(SRT.write(cues).utf8).write(to: work)
                syncCues = cues
                syncFile = work
                player.command(["sub-add", work.path, "select", title])
                model.subSync = SubSync(canRetime: true)
            } catch {
                player.command(["sub-add", url.path, "select", title])
                model.subSync = SubSync(canRetime: false)
            }
        } else {
            player.command(["sub-add", url.path, "select", title])
            model.subSync = SubSync(canRetime: false)
        }
        rememberSyncTrack()
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.4) { [weak self] in self?.refreshTracks() }
    }

    /// Le numéro de piste du sous-titre qu'on vient d'ajouter ou de recharger (celui sélectionné).
    private func rememberSyncTrack() {
        player.get("sid") { [weak self] v in self?.syncTrack = v.flatMap(Int.init) }
    }

    // MARK: Décalage à la main

    /// Z / X (⇧ : 1 s) et les boutons du panneau : sous-titres plus tôt (négatif) ou plus tard.
    func nudgeSubDelay(_ d: Double) {
        setSubDelay((model.subSync?.delay ?? 0) + d)
    }

    func setSubDelay(_ d: Double) {
        let v = (d * 10).rounded() / 10
        if model.subSync == nil { model.subSync = SubSync(canRetime: false) }
        model.subSync?.delay = v
        player.set("sub-delay", String(format: "%.3f", v))
        let total = model.subSync?.total ?? v
        model.subDelayShown = total
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { [weak self] in
            if self?.model.subDelayShown == total { withAnimation(.easeOut(duration: 0.2)) { self?.model.subDelayShown = nil } }
        }
        activity()
    }

    /// Remet le sous-titre tel qu'il a été téléchargé.
    func resetSubTiming() {
        syncTask?.cancel()
        if syncCues != nil { writeSync(offset: 0, ratio: 1) }
        setSubDelay(0)
        model.subSync?.status = .idle
    }

    // MARK: Vitesse (écart d'images/s)

    func setSubRatio(_ ratio: Double) {
        guard let s = model.subSync, s.canRetime else { return }
        writeSync(offset: s.offset, ratio: ratio)
    }

    /// Réécrit la copie de travail avec ce décalage et cette vitesse, puis la fait relire par mpv.
    private func writeSync(offset: Double, ratio: Double) {
        guard let cues = syncCues, let file = syncFile else { return }
        do {
            try Data(SRT.write(SRT.retime(cues, offset: offset, ratio: ratio)).utf8).write(to: file)
        } catch { return }
        model.subSync?.offset = offset
        model.subSync?.ratio = ratio
        // sub-reload remplace la piste (nouveau numéro) et la sélectionne
        if let id = syncTrack { player.command(["sub-reload", String(id)]) } else { player.command(["sub-reload"]) }
        rememberSyncTrack()
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.4) { [weak self] in self?.refreshTracks() }
    }

    // MARK: Resynchro sur les voix

    /// Analyse le son et cale le sous-titre dessus (décalage et écart d'images/s). Fichier : tout le film ; streaming :
    /// cinq extraits de 5 minutes, pour ne pas lire tout le flux.
    func autoSyncSubtitle() {
        guard let cues = syncCues, index < queue.count, model.duration > 60 else {
            model.subSync?.status = .failed("Il faut que la vidéo soit chargée.")
            return
        }
        let path = queue[index].path
        let remote = path.hasPrefix("http://") || path.hasPrefix("https://")
        let aid = model.audioTracks.first(where: \.selected)?.id
        let duration = model.duration
        model.subSync?.status = .analysing
        syncTask?.cancel()
        syncTask = Task.detached(priority: .utility) { [weak self] in
            let segments = AudioExtractor.energies(path: path, audioTrack: aid,
                                                   userAgent: remote ? LiveOptions.defaultUserAgent : nil,
                                                   duration: duration, windows: remote ? 5 : nil,
                                                   cancelled: { Task.isCancelled })
            let result = segments.flatMap { SubtitleAligner.align(speech: SubtitleAligner.speech(segments: $0), cues: cues) }
            if Task.isCancelled { return }
            await self?.finishAutoSync(result)
        }
    }

    private func finishAutoSync(_ r: SubtitleAligner.Result?) {
        guard model.subSync != nil else { return }
        guard let r else {
            model.subSync?.status = .failed("Analyse impossible : son illisible, ou flux interrompu.")
            return
        }
        guard r.score > r.unchangedScore + 0.005 else {
            model.subSync?.status = .done("Il était déjà calé au mieux : rien changé.")
            return
        }
        writeSync(offset: r.offset, ratio: r.ratio)
        setSubDelay(0)
        var text = "Calé : " + SubDelayText.label(r.offset)
        if r.ratio != 1 { text += " · vitesse " + SubtitleAligner.label(ratio: r.ratio) }
        model.subSync?.status = .done(text)
    }
}
