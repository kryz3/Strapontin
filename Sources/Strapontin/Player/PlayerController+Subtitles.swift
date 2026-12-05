import AppKit
import StrapontinCore
import SwiftUI

/// Calage du sous-titre ajouté (téléchargé chez OpenSubtitles ou choisi sur le disque).
struct SubSync: Equatable {
    /// `analysing` : où en est l'écoute (« extrait 2/3 »).
    enum Status: Equatable { case idle, analysing(String?), done(String), failed(String) }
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
    /// `subtitleFps` : cadence annoncée par OpenSubtitles. `auto` : régler tout seul la vitesse (cadence de la vidéo
    /// contre celle du sous-titre, et durée), sans écoute des voix.
    func loadExternalSubtitle(_ url: URL, title: String, subtitleFps: Double? = nil, auto: Bool = false) {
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
        guard auto, syncCues != nil else { return }
        let stream = index < queue.count && queue[index].path.contains("://")
        let file = syncFile
        videoFrameRate(retry: true) { [weak self] videoFps in
            guard let self else { return }
            Task { @MainActor [weak self] in
                // durée annoncée par TMDb (épisode, sinon série ; film) : la vidéo est-elle accélérée à 25 i/s ?
                let runtime = await self?.expectedRuntime()
                guard let self, self.syncFile == file, let cues = self.syncCues else { return }
                self.autoRetime(cues: cues, subtitleFps: subtitleFps, videoFps: videoFps, stream: stream, runtime: runtime)
            }
        }
    }

    /// Règle la vitesse d'un sous-titre qui vient d'être chargé, sans écoute des voix.
    private func autoRetime(cues: [SubtitleCue], subtitleFps: Double?, videoFps: Double?, stream: Bool, runtime: Int?) {
        let v = videoFps.flatMap(SubtitleAligner.standardFps)
        let byFps = SubtitleAligner.candidates(subtitleFps: subtitleFps, videoFps: videoFps)
        // cadences, puis durée : la dernière réplique doit tomber avant la fin de la vidéo
        let candidates = SubtitleAligner.plausible(byFps, cues: cues, videoDuration: model.duration)
        // le sous-titre déborde de la vidéo à vitesse normale : preuve directe, elle passe avant tout
        let overruns = byFps.contains(1) && !candidates.contains(1)
        // vidéo en 25 i/s : sa durée contre celle de TMDb dit si elle a été accélérée (≈ −4 %) ou non
        let pace = v == 25 ? SubtitleAligner.pace(videoDuration: model.duration, runtimeMinutes: runtime) : nil
        let r: Double
        if overruns, let first = candidates.first {
            r = first
        } else if pace == .original {
            // même durée que l'original : images dupliquées, pas d'accélération ; rien à étirer
            return
        } else if pace == .accelerated, let first = candidates.first(where: { $0 < 1 }) {
            r = first   // 23,976 → 25 en premier
        } else {
            // vitesse d'origine exclue par les cadences : la plus probable. Streaming en 25 i/s avec un sous-titre de
            // cadence inconnue et une durée qui ne tranche pas : 23,976 → 25 d'office (choix de pj, 2026-12-05) ;
            // la plupart des sous-titres sont faits pour du 23,976 (BluRay, WEB), les flux européens sont accélérés à 25.
            // Rien d'autre : sur de vrais flux IPTV, la vitesse suffit (l'écoute reste à la main, « Caler sur les voix »).
            let pal = stream && subtitleFps == nil && v == 25
            guard let first = candidates.first, !candidates.contains(1) || (pal && first != 1) else { return }
            r = first
        }
        writeSync(offset: 0, ratio: r)
        var text = "Vitesse ajustée : " + SubtitleAligner.label(ratio: r)
        if let v {
            text += " (vidéo en " + String(format: "%.3f", v).replacingOccurrences(of: ".", with: ",")
                .replacingOccurrences(of: ",000", with: "") + " i/s"
            if pace == .accelerated { text += ", accélérée d'après sa durée" }
            text += ")"
        }
        model.subSync?.status = .done(text)
    }

    /// Durée annoncée par TMDb pour le titre en cours, en minutes : l'épisode, sinon la durée type de la série ; le film.
    private func expectedRuntime() async -> Int? {
        guard let t = currentTitle else { return nil }
        let s = AppSettings.shared
        guard !s.effectiveTMDbKey.isEmpty else { return nil }
        let c = TMDbClient(key: s.effectiveTMDbKey, language: s.tmdbLanguage, omdbKey: s.omdbKey)
        if let e = t.episode, let m = await c.seasonEpisodes(tvId: t.tmdbId, season: e.season)[e.episode]?.runtime { return m }
        if let m = TitleArt.shared.media(t.mediaKey)?.runtime { return m }
        return try? await c.details(t.kind, id: t.tmdbId).runtime
    }

    /// Cadence de la vidéo : celle du conteneur, sinon celle que mpv mesure au décodage (flux sans l'information).
    /// `retry` : pas encore de cadence (flux qui démarre), on redemande une fois quelques secondes plus tard.
    func videoFrameRate(retry: Bool = false, _ done: @escaping (Double?) -> Void) {
        player.get("container-fps") { [weak self] v in
            if let f = v.flatMap(Double.init), f > 1 { done(f); return }
            self?.player.get("estimated-vf-fps") { e in
                if let f = e.flatMap(Double.init), f > 1 { done(f); return }
                guard retry else { done(nil); return }
                DispatchQueue.main.asyncAfter(deadline: .now() + 4) { [weak self] in
                    guard let self else { done(nil); return }
                    self.videoFrameRate(retry: false, done)
                }
            }
        }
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

    /// Calage sur ce qu'on entend : à l'instant où une réplique est dite, 1 = la prochaine réplique s'affiche maintenant
    /// (sous-titres en retard), −1 = celle d'avant (sous-titres en avance). Commande sub-step de mpv, qui règle sub-delay.
    func stepSubtitle(_ n: Int) {
        if model.subSync == nil { model.subSync = SubSync(canRetime: false) }
        player.command(["sub-step", String(n)])
        player.get("sub-delay") { [weak self] v in
            guard let self, let d = v.flatMap(Double.init) else { return }
            self.model.subSync?.delay = d
            let total = self.model.subSync?.total ?? d
            self.model.subDelayShown = total
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { [weak self] in
                if self?.model.subDelayShown == total { withAnimation(.easeOut(duration: 0.2)) { self?.model.subDelayShown = nil } }
            }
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

    /// Analyse le son et cale le sous-titre dessus. `ratios` : les vitesses à essayer (toutes par défaut). Fichier :
    /// tout le film ; streaming : trois extraits de 40 s, pour ne lire qu'une petite partie du flux.
    func autoSyncSubtitle() {
        guard let cues = syncCues else { return }
        autoSyncSubtitle(ratios: SubtitleAligner.plausible(SubtitleAligner.ratios.map(\.ratio), cues: cues, videoDuration: model.duration),
                         videoFps: nil)
    }

    func autoSyncSubtitle(ratios: [Double], videoFps: Double?) {
        guard let cues = syncCues, index < queue.count, model.duration > 60 else {
            model.subSync?.status = .failed("Il faut que la vidéo soit chargée.")
            return
        }
        let path = queue[index].path
        let remote = path.hasPrefix("http://") || path.hasPrefix("https://")
        let aid = model.audioTracks.first(where: \.selected)?.id
        let duration = model.duration
        model.subSync?.status = .analysing(nil)
        syncTask?.cancel()
        syncTask = Task.detached(priority: .utility) { [weak self] in
            let segments = AudioExtractor.energies(path: path, audioTrack: aid,
                                                   userAgent: remote ? LiveOptions.defaultUserAgent : nil,
                                                   duration: duration, windows: remote ? 3 : nil,
                                                   progress: { i, n in
                                                       Task { @MainActor in
                                                           if case .analysing = self?.model.subSync?.status {
                                                               self?.model.subSync?.status = .analysing("extrait \(i)/\(n)")
                                                           }
                                                       }
                                                   },
                                                   cancelled: { Task.isCancelled })
            let result = segments.flatMap {
                SubtitleAligner.align(speech: SubtitleAligner.speech(segments: $0), cues: cues,
                                      maxOffset: SubtitleAligner.maxOffset(videoDuration: duration), ratios: ratios)
            }
            if Task.isCancelled { return }
            await self?.finishAutoSync(result, videoFps: videoFps)
        }
    }

    private func finishAutoSync(_ r: SubtitleAligner.Result?, videoFps: Double? = nil) {
        guard model.subSync != nil else { return }
        guard let r else {
            model.subSync?.status = .failed("Analyse impossible : son illisible, ou flux interrompu.")
            return
        }
        guard r.score > 0 else {
            model.subSync?.status = .failed("Pas de correspondance nette entre les voix et ce sous-titre : essaie-en un autre.")
            return
        }
        // déjà au mieux tel quel (vitesse d'origine, sans décalage) : on ne touche à rien de plus
        guard r.score > r.unchangedScore + 0.005 || r.ratio != (model.subSync?.ratio ?? 1) else {
            model.subSync?.status = .done("Il était déjà calé : rien changé.")
            return
        }
        writeSync(offset: r.offset, ratio: r.ratio)
        setSubDelay(0)
        var text = "Calé : " + SubDelayText.label(r.offset)
        if r.ratio != 1 { text += " · vitesse " + SubtitleAligner.label(ratio: r.ratio) }
        if let v = videoFps.flatMap(SubtitleAligner.standardFps) {
            text += " (vidéo en " + String(format: "%.3f", v).replacingOccurrences(of: ".", with: ",")
                .replacingOccurrences(of: ",000", with: "") + " i/s)"
        }
        model.subSync?.status = .done(text)
    }
}

/// Langue des sous-titres en ligne choisie pour une série ou un film : l'épisode suivant les retrouve tout seul.
enum OnlineSubtitlePref {
    private static let key = "onlineSubtitleLanguage"
    static func get(_ mediaKey: String) -> String? {
        (UserDefaults.standard.dictionary(forKey: key) as? [String: String])?[mediaKey]
    }
    static func set(_ mediaKey: String, _ language: String?) {
        var all = (UserDefaults.standard.dictionary(forKey: key) as? [String: String]) ?? [:]
        all[mediaKey] = language
        UserDefaults.standard.set(all, forKey: key)
    }
    /// « en » (OpenSubtitles) et « eng » (piste mpv) : même langue ?
    static func same(_ code: String, _ track: String?) -> Bool {
        guard let t = track?.lowercased(), !t.isEmpty else { return false }
        let aliases: [String: [String]] = [
            "en": ["en", "eng"], "fr": ["fr", "fre", "fra"], "es": ["es", "spa"], "de": ["de", "ger", "deu"],
            "it": ["it", "ita"], "pt": ["pt", "por"], "pt-br": ["pt", "por", "pob"], "nl": ["nl", "dut", "nld"],
            "ja": ["ja", "jpn"], "ko": ["ko", "kor"], "zh-cn": ["zh", "chi", "zho"], "ar": ["ar", "ara"], "ru": ["ru", "rus"],
        ]
        return (aliases[code.lowercased()] ?? [code.lowercased()]).contains(t)
    }
}

extension PlayerController {
    /// Épisode (ou film) qui démarre : si des sous-titres en ligne avaient été choisis pour ce titre, et que la vidéo n'a
    /// pas de piste dans cette langue, on va chercher les mêmes tout seul (puis calage automatique).
    func restoreOnlineSubtitles(tracks: [Track]) {
        guard let k = currentTitle?.mediaKey, let lang = OnlineSubtitlePref.get(k) else { return }
        if tracks.contains(where: { $0.type == "sub" && !$0.traits.external && OnlineSubtitlePref.same(lang, $0.traits.language) }) { return }
        searchSubtitles(languages: [lang], autoPick: true)
    }

    /// Un choix fait à la main dans le panneau (piste de la vidéo, ou « Désactivés ») remplace les sous-titres en ligne
    /// retenus pour ce titre.
    func forgetOnlineSubtitles() {
        if let k = currentTitle?.mediaKey { OnlineSubtitlePref.set(k, nil) }
    }
}
