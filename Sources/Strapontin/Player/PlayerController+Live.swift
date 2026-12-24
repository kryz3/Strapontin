import AppKit
import QuartzCore
import StrapontinCore

/// Lecture des chaînes en direct : options de flux, surveillance et réparation automatique, zapping.
extension PlayerController {
    var isLive: Bool { index < queue.count && queue[index].live != nil }

    /// Ouvre une chaîne (depuis « En direct » ou la recherche) dans le lecteur.
    static func playLive(_ e: IPTVEntry) {
        let store = IPTVStore.shared
        let p = store.playlist(of: e)
        let v = store.preferredVariant(e)
        let item = PlayItem(path: v?.url ?? e.url, title: e.name, subtitle: e.group, start: 0,
                            live: LiveInfo(entry: e, alternates: store.alternates(e), variants: store.variants(of: e), variantID: v?.id,
                                           userAgent: p?.userAgent ?? "", referer: p?.referer ?? ""))
        if let tv = CastController.shared.takePending() { CastController.shared.castItems([item], to: tv); return }
        Task { await store.loadShortEPG(e); current?.updateLiveDisplay() }
        if let c = current, c.isLive { c.switchChannel(item); return }
        play([item])
    }

    /// Options du lecteur pour ce qu'on ouvre : réglages du direct, ou retour aux réglages normaux.
    func prepareStream(_ item: PlayItem) {
        if let live = item.live {
            for (k, v) in LiveOptions.mpv(userAgent: live.userAgent, referer: live.referer) { player.set(k, v) }
            liveURL = item.path
            alternateIndex = 0
            watchdog = LiveWatchdog()
            watchdog.hasLowerBitrate = item.path.lowercased().contains(".m3u8") || lowerVariant(than: live.variantID, in: live) != nil
            watchdog.hasAlternate = !live.alternates.isEmpty
            watchdog.opened(at: CACurrentMediaTime())
            liveEnded = false
            liveFailedFlag = false
            liveFailureReason = nil
            liveDiagnosing = false
            liveAtEnd = false
            IPTVStore.shared.played(live.entry)
            updateLiveDisplay()
        } else {
            for (k, v) in [("stream-lavf-o", ""), ("cache", "auto"), ("demuxer-readahead-secs", "1"), ("hls-bitrate", "max"),
                           ("referrer", ""), ("user-agent", LiveOptions.defaultUserAgent)] { player.set(k, v) }
            model.live = nil
        }
    }

    /// Échec avant que la fenêtre du lecteur existe : dit dans la bibliothèque (sinon personne ne le voit).
    func surfaceFailureIfHidden() {
        guard window == nil, !closing else { return }
        if let live = model.live, live.failed {
            PlaybackNotice.shared.failed("\(live.name) ne répond pas", live.failureReason
                                            ?? "Plusieurs reconnexions ont échoué. La chaîne est peut-être coupée chez le fournisseur.",
                                         retry: { [weak self] in self?.retryLive() }, zap: { [weak self] in self?.zap(1) },
                                         cancel: { [weak self] in self?.close() })
        } else if let f = model.playFailure, f.reason != "Recherche de la cause…" {
            PlaybackNotice.shared.failed("Lecture impossible : \(f.title)", f.reason,
                                         retry: f.canRetry ? { [weak self] in self?.retryPlayback() } : nil,
                                         cancel: { [weak self] in self?.close() })
        }
    }

    func updateLiveDisplay() {
        defer { surfaceFailureIfHidden() }
        guard index < queue.count, let live = queue[index].live else { model.live = nil; return }
        let e = live.entry
        let nn = IPTVStore.shared.nowNext(e)
        var d = LiveDisplay(name: e.name, logo: e.logo, number: e.number, group: e.group, now: nn.now, next: nn.next,
                            favorite: IPTVStore.shared.isFavorite(e))
        d.reconnecting = watchdog.isRecovering
        d.failed = model.live?.failed ?? false
        d.failureReason = liveFailureReason
        d.qualities = live.variants.count > 1 ? live.variants : []
        d.currentQuality = live.variantID
        d.notice = liveNotice
        if model.live != d { model.live = d }
    }

    /// Deux fois par seconde : la surveillance du flux.
    func liveTick() {
        guard !closing else { return }
        player.get("demuxer-cache-duration") { [weak self] cache in
            guard let self, self.isLive, !(self.model.live?.failed ?? false) else { return }
            let o = LiveWatchdog.Observation(time: CACurrentMediaTime(), position: self.loaded ? self.model.position : nil,
                                             userPaused: self.model.paused && !self.liveAtEnd,
                                             cacheSeconds: cache.flatMap(Double.init),
                                             ended: self.liveEnded || self.liveAtEnd, failed: self.liveFailedFlag)
            self.liveEnded = false
            self.liveFailedFlag = false
            if o.failed { self.diagnoseLiveFailure() }
            let wasRecovering = self.watchdog.isRecovering
            // copie d'essai « avant » : mesure sans la surveillance (mpv seul)
            let off = EssaiHarness.enabled && ProcessInfo.processInfo.environment["STRAPONTIN_ESSAI_SANS_SURVEILLANCE"] != nil
            if !off, let a = self.watchdog.observe(o) { self.recover(a) }
            if wasRecovering, !self.watchdog.isRecovering, let s = self.watchdog.lastRecovery {
                self.logIncident(String(format: "réparé en %.1f s", s))
                if EssaiHarness.enabled { print(String(format: "ESSAI direct réparé en %.1f s", s)); fflush(stdout) }
            }
            self.updateLiveDisplay()
        }
    }

    /// Le flux a échoué : on demande au serveur pourquoi (une fois par panne). Abonnement expiré, compte suspendu,
    /// accès refusé : inutile de réessayer en boucle, on s'arrête et on le dit.
    private func diagnoseLiveFailure() {
        guard !liveDiagnosing, index < queue.count, let live = queue[index].live else { return }
        liveDiagnosing = true
        let url = liveURL, channel = live.entry.id
        Task { [weak self] in
            let why = await IPTVStore.diagnoseStream(url, userAgent: live.userAgent, referer: live.referer)
            guard let self else { return }
            self.liveDiagnosing = false
            // entre-temps : autre chaîne, ou le flux est reparti
            guard let why, self.index < self.queue.count, self.queue[self.index].live?.entry.id == channel,
                  self.watchdog.isRecovering || self.model.live?.failed == true else { return }
            self.liveDiagnosing = true   // plus de vérification tant qu'on n'a pas réessayé
            self.liveFailureReason = why
            if EssaiHarness.enabled { print("ESSAI direct arrêt :", why); fflush(stdout) }
            self.logIncident("arrêt : refus du serveur")
            self.model.live?.failed = true
            self.updateLiveDisplay()
        }
    }

    private func recover(_ a: LiveWatchdog.Action) {
        if EssaiHarness.enabled { print("ESSAI direct action \(a)"); fflush(stdout) }
        logIncident("\(a)")
        // rien reçu depuis l'ouverture : la reconnexion coupe la tentative en cours avant que mpv signale une erreur
        // (serveur muet : 8 s sans réponse), donc on demande nous-mêmes au serveur ce qui se passe
        if !loaded { diagnoseLiveFailure() }
        switch a {
        case .seekToLive:
            player.command(["seek", "100", "absolute-percent"])
        case .reload:
            reopen(liveURL)
        case .lowerBitrate:
            // une variante plus légère de la chaîne s'il y en a, sinon le débit le plus bas du flux HLS
            if let live = queue[index].live, let lower = lowerVariant(than: queue[index].live?.variantID, in: live) {
                queue[index].live?.variantID = lower.id
                showNotice("Qualité réduite : \(lower.label)")
                reopen(lower.url)
            } else {
                player.set("hls-bitrate", "min")
                reopen(liveURL)
            }
        case .alternateSource:
            guard let alts = queue[index].live?.alternates, !alts.isEmpty else { reopen(liveURL); return }
            alternateIndex = (alternateIndex + 1) % (alts.count + 1)
            reopen(alternateIndex == 0 ? queue[index].path : alts[alternateIndex - 1])
        case .giveUp:
            model.live?.failed = true
        }
    }

    /// Rouvre le flux sans rien demander : position, son et image repartent ensemble (pas de désynchronisation).
    private func reopen(_ url: String) {
        loaded = false
        liveAtEnd = false
        liveURL = url
        player.command(["loadfile", url, "replace"])
        player.set("pause", "no")
        watchdog.opened(at: CACurrentMediaTime())
    }

    /// Variante de qualité inférieure (hors secours) à celle qu'on lit.
    func lowerVariant(than id: String?, in live: LiveInfo) -> ChannelVariant? {
        let v = live.variants.filter { !$0.backup }
        guard let cur = v.first(where: { $0.id == id }) else { return nil }
        return v.first { $0.quality < cur.quality }
    }

    /// Changer de qualité sans quitter le lecteur ; retenu pour cette chaîne.
    func selectQuality(_ variantID: String) {
        guard index < queue.count, let live = queue[index].live, let v = live.variants.first(where: { $0.id == variantID }),
              variantID != live.variantID else { return }
        IPTVStore.shared.chooseQuality(variantID, for: live.entry)
        queue[index].live?.variantID = variantID
        queue[index].path = v.url
        watchdog.reset()
        model.live?.failed = false
        player.set("hls-bitrate", "max")
        showNotice(v.label)
        reopen(v.url)
        updateLiveDisplay()
    }

    func showNotice(_ text: String) {
        liveNotice = text
        updateLiveDisplay()
        noticeTimer?.invalidate()
        noticeTimer = Timer.scheduledTimer(withTimeInterval: 3, repeats: false) { [weak self] _ in
            MainActor.assumeIsolated { self?.liveNotice = nil; self?.updateLiveDisplay() }
        }
    }

    /// Hors direct : la lecture a échoué. Un flux réseau a droit à un réessai discret ; ensuite (ou tout de suite
    /// pour un fichier), on cherche la cause et on l'affiche avec Réessayer / Autre source.
    func playbackFailed() {
        guard index < queue.count, !closing else { return }
        let item = queue[index]
        let position = loaded ? model.position : item.start
        openFailures += 1
        let remote = item.path.hasPrefix("http")
        if remote, openFailures == 1 {
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { [weak self] in
                guard let self, self.index < self.queue.count, self.queue[self.index].path == item.path else { return }
                self.queue[self.index].start = position
                self.loadCurrent()
            }
            return
        }
        model.playFailure = PlayFailure(title: item.title, reason: "Recherche de la cause…", canRetry: true)
        Task { [weak self] in
            let why = await Self.failureReason(item.path)
            guard let self, self.index < self.queue.count, self.queue[self.index].path == item.path else { return }
            self.queue[self.index].start = position
            self.model.playFailure = PlayFailure(title: item.title, reason: why.text, canRetry: why.retry)
            self.surfaceFailureIfHidden()
        }
    }

    /// La cause d'un échec de lecture, en clair ; `retry` : réessayer a-t-il un sens.
    static func failureReason(_ path: String) async -> (text: String, retry: Bool) {
        if !path.contains("://") || path.hasPrefix("file://") {
            let p = path.hasPrefix("file://") ? (URL(string: path)?.path ?? path) : path
            let name = (p as NSString).lastPathComponent
            guard FileManager.default.fileExists(atPath: p) else {
                let dir = (p as NSString).deletingLastPathComponent
                return FileManager.default.fileExists(atPath: dir)
                    ? ("Fichier introuvable : « \(name) » a été déplacé, renommé ou supprimé.", false)
                    : ("Le dossier de « \(name) » n'est plus accessible (disque externe débranché ?).", true)
            }
            guard FileManager.default.isReadableFile(atPath: p) else {
                return ("Strapontin n'a pas le droit de lire « \(name) » (droits du fichier).", false)
            }
            return ("« \(name) » ne peut pas être lu : fichier incomplet, abîmé ou dans un format non pris en charge.", false)
        }
        // streaming : le serveur dit-il pourquoi (compte expiré, accès refusé) ?
        if let why = await IPTVStore.diagnoseStream(path, userAgent: "", referer: "") { return (why, false) }
        return ("Le serveur de streaming ne répond pas ou a coupé la lecture. Réessaie, ou choisis une autre source.", true)
    }

    /// « Réessayer » après « Lecture impossible » : même titre, même position.
    func retryPlayback() {
        guard index < queue.count else { return }
        openFailures = 1   // pas de second réessai discret : l'utilisateur attend une réponse
        model.playFailure = nil
        loadCurrent()
    }

    func retryLive() {
        liveFailureReason = nil
        liveDiagnosing = false
        watchdog.reset()
        model.live?.failed = false
        player.set("hls-bitrate", "max")
        reopen(queue[index].path)
    }

    // MARK: zapping

    private func switchChannel(_ item: PlayItem) {
        if let cur = queue[index].live?.entry, cur.id != item.live?.entry.id { previousChannel = cur }
        queue = [item]
        index = 0
        loadCurrent()
        activity()
    }

    /// Chaîne suivante (+1) ou précédente (−1) : favoris d'abord s'il y en a, sinon toutes les chaînes par numéro.
    func zap(_ delta: Int) {
        guard let cur = queue[index].live?.entry else { return }
        let store = IPTVStore.shared
        let list = store.favoriteChannels.contains { $0.id == cur.id } ? store.favoriteChannels
            : store.channels.filter { store.inCountry($0) || $0.id == cur.id }.sorted { ($0.number ?? Int.max, $0.name) < ($1.number ?? Int.max, $1.name) }
        guard !list.isEmpty else { return }
        let i = list.firstIndex { $0.id == cur.id } ?? 0
        Self.playLive(list[(i + delta + list.count) % list.count])
    }

    func zapBack() { if let p = previousChannel { Self.playLive(p) } }

    func toggleFavoriteChannel() {
        guard let e = queue[index].live?.entry else { return }
        IPTVStore.shared.toggleFavorite(e)
        updateLiveDisplay()
    }

    /// Saisie d'un numéro : la chaîne s'ouvre 1,5 s après le dernier chiffre.
    func typeDigit(_ d: Character) {
        let typed = (model.typedNumber ?? "") + String(d)
        model.typedNumber = String(typed.suffix(4))
        numberTimer?.invalidate()
        numberTimer = Timer.scheduledTimer(withTimeInterval: 1.5, repeats: false) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, let n = Int(self.model.typedNumber ?? "") else { return }
                self.model.typedNumber = nil
                if let e = IPTVStore.shared.channels.first(where: { $0.number == n }) { Self.playLive(e) }
            }
        }
        activity()
    }

    /// Journal local des incidents : chaîne et action, jamais l'adresse ni les identifiants.
    private func logIncident(_ what: String) {
        guard let name = queue[index].live?.entry.name else { return }
        let url = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("Strapontin/iptv-incidents.log")
        let line = "\(ISO8601DateFormatter().string(from: Date())) · \(name) · \(what)\n"
        if let h = try? FileHandle(forWritingTo: url) {
            h.seekToEndOfFile(); h.write(Data(line.utf8)); try? h.close()
        } else {
            FileManager.default.createFile(atPath: url.path, contents: Data(line.utf8), attributes: [.posixPermissions: 0o600])
        }
    }
}

// MARK: - Versions d'un film ou d'un épisode en streaming

extension PlayerController {
    /// Les sources du titre en cours : fichier(s) téléchargé(s) et versions en streaming. Passer de l'une à l'autre
    /// reprend au même endroit — le secours quand une source bugge. Une seule : affichée pour information.
    func loadVersions() async {
        guard index < queue.count, queue[index].live == nil, let t = currentTitle else { return }
        let path = queue[index].path
        let title = SeriesModel.of(t.tmdbId).media?.title ?? queue[index].title
        let list = await Sources.all(t, titles: [title], year: nil)
        guard index < queue.count, queue[index].path == path else { return }   // on a changé de titre entre-temps
        sourceOptions = list
        model.versions = list.map { VersionOption(id: $0.id, label: $0.label, detail: $0.label) }
        model.currentVersion = list.first { o in
            switch o.kind { case .file(let p): p == path; case .stream(let u): u == path }
        }?.id
    }

    func selectVersion(_ id: String) {
        guard index < queue.count, let o = sourceOptions.first(where: { $0.id == id }), let t = currentTitle else { return }
        let position = model.position
        Sources.remember(o, key: t, among: sourceOptions)   // retenu pour ce titre (une série : tous ses épisodes)
        var item: PlayItem
        switch o.kind {
        case .file(let p):
            guard p != queue[index].path, let f = LibraryStore.shared.files.first(where: { $0.path == p }) else { return }
            item = PlayItem(file: f, title: queue[index].title, resume: false)
        case .stream(let u):
            guard u != queue[index].path else { return }
            item = PlayItem(stream: u, title: queue[index].title, key: t)
        }
        // même titre, même position : seule la source change
        saveProgress(finished: false)
        item.start = position
        queue[index] = item
        model.currentVersion = id
        loadCurrent()
    }

    func addSubtitleFile() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = ["srt", "ass", "ssa", "vtt", "sub"].compactMap { .init(filenameExtension: $0) }
        panel.allowsMultipleSelection = false
        guard panel.runModal() == .OK, let url = panel.url else { return }
        loadExternalSubtitle(url, title: url.deletingPathExtension().lastPathComponent, auto: true)
    }
}

// MARK: - Sous-titres en ligne (OpenSubtitles)

enum OnlineSubs: Equatable {
    case idle
    case searching
    case results([SubtitleResult])
    case message(String)
    /// La vidéo a déjà sa piste dans la langue voulue : elle est choisie (libellé), on ne va pas en ligne.
    case embedded(String)
}

extension PlayerController {
    /// Cherche les sous-titres du titre en cours (film, ou série + saison + épisode TMDb), quelle que soit la source.
    /// « Sous-titres en ligne » : un seul, le meilleur, dans la langue retenue pour ce titre, sinon la première des
    /// Réglages ; chargé tout de suite. Un seul téléchargement par clic.
    func searchSubtitles() {
        let lang = wantedOnlineLanguage
        // pistes de la vidéo d'abord : déjà calées, et rien à télécharger (le quota d'OpenSubtitles est compté)
        let tracks = model.subTracks
        if let t = embeddedSubtitle(lang, in: tracks) {
            if !t.selected { select(t, type: "sub") }
            model.onlineSubs = .embedded(t.label)
            return
        }
        searchSubtitles(languages: [lang], autoPick: true)
    }

    /// « Chercher quand même en ligne » : la piste de la vidéo ne convient pas.
    func searchSubtitlesOnline() {
        searchSubtitles(languages: [wantedOnlineLanguage], autoPick: true)
    }

    /// Choix de la langue dans le menu : retenue pour ce titre (épisodes suivants compris), puis recherche.
    func searchSubtitles(language: String) {
        if let k = currentTitle?.mediaKey { OnlineSubtitlePref.set(k, language) }
        searchSubtitles(languages: [language], autoPick: true)
    }

    var onlineSubtitleLanguage: String { wantedOnlineLanguage }

    /// La langue des sous-titres en ligne : celle retenue pour ce titre, sinon la première des Réglages.
    var wantedOnlineLanguage: String {
        if let k = currentTitle?.mediaKey, let saved = OnlineSubtitlePref.get(k) { return saved }
        return AppSettings.shared.onlineSubLangs.split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces).lowercased() }
            .first { !$0.isEmpty } ?? "fr"
    }

    /// `languages` : à la place des langues des Réglages (épisode suivant : la langue choisie pour la série).
    /// `autoPick` : charger tout de suite le meilleur (épisode suivant). Sinon rien n'est téléchargé avant un clic :
    /// chaque téléchargement compte dans le quota du jour d'OpenSubtitles.
    func searchSubtitles(languages: [String]?, autoPick: Bool = false) {
        let s = AppSettings.shared
        let key = s.effectiveOpenSubtitlesKey
        guard !key.isEmpty else {
            model.onlineSubs = .message("Ajoute une clé OpenSubtitles dans Réglages › Lecture (gratuite sur opensubtitles.com).")
            return
        }
        let langs = languages ?? s.onlineSubLangs.split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces).lowercased() }.filter { !$0.isEmpty }
        let title = currentTitle
        let item = index < queue.count ? queue[index] : nil
        let query = item?.title ?? ""
        // le nom de la release (fichier et dossier du torrent) : pour préférer les sous-titres de la même version
        let (names, localFile, remote): ([String], URL?, URL?) = {
            guard let p = item?.path else { return ([], nil, nil) }
            // flux réseau : pas d'empreinte (deux requêtes de plus pour un fichier ré-encodé qui ne correspond presque jamais)
            if p.hasPrefix("http://") || p.hasPrefix("https://") { return ([], nil, nil) }
            guard FileManager.default.fileExists(atPath: p) else { return ([], nil, nil) }
            let u = URL(fileURLWithPath: p)
            return ([u.lastPathComponent, u.deletingLastPathComponent().lastPathComponent], u, nil)
        }()
        model.onlineSubs = .searching
        Task {
            guard let client = await OpenSubtitlesAccount.shared.client() else {
                model.onlineSubs = .message("Ajoute une clé OpenSubtitles dans Réglages › Lecture (gratuite sur opensubtitles.com).")
                return
            }
            do {
                // la cadence de la vidéo (25 i/s pour beaucoup de flux IPTV européens) : on préfère les sous-titres faits
                // pour la même, et sinon la vitesse sera corrigée toute seule
                let videoFps: Double? = await withCheckedContinuation { c in videoFrameRate { c.resume(returning: $0) } }
                // l'empreinte du fichier (début + fin), pour trouver les sous-titres faits pour exactement ce fichier
                let hash: String?
                if let u = localFile {
                    hash = await Task.detached(priority: .userInitiated) { OpenSubtitlesHash.hash(fileAt: u) }.value
                } else if let u = remote {
                    hash = await OpenSubtitlesHash.hash(remote: u, headers: ["User-Agent": LiveOptions.defaultUserAgent])
                } else {
                    hash = nil
                }
                var hashed: [SubtitleResult] = []
                if let h = hash { hashed = (try? await client.search(moviehash: h, languages: langs)) ?? [] }
                let main: [SubtitleResult]
                if let t = title, let e = t.episode {
                    main = try await client.search(parentTmdbId: t.tmdbId, season: e.season, episode: e.episode, languages: langs)
                } else if let t = title {
                    main = try await client.search(tmdbId: t.tmdbId, languages: langs)
                } else {
                    main = try await client.search(query: query, languages: langs)
                }
                let r = OpenSubtitlesClient.merge(main, hashed: hashed, languages: langs, videoNames: names, videoFps: videoFps)
                model.onlineSubs = r.isEmpty ? .message("Aucun sous-titre trouvé en \(langs.joined(separator: ", ")).") : .results(Array(r.prefix(1)))
                // épisode suivant : le meilleur est chargé tout de suite ; sinon on attend un clic
                if autoPick, let best = r.first { pickOnlineSubtitle(best.id, result: best) }
            } catch {
                if case OpenSubtitlesClient.Failure.http(401) = error { OpenSubtitlesAccount.shared.tokenRejected() }
                model.onlineSubs = .message("Recherche impossible : \(error.localizedDescription)")
                if autoPick { showSubNotice("Sous-titres en ligne : recherche impossible (\(error.localizedDescription))") }
            }
        }
    }

    /// Télécharge le sous-titre choisi (gardé en cache) et l'affiche tout de suite.
    func pickOnlineSubtitle(_ fileId: Int) {
        var picked: SubtitleResult?
        if case .results(let list) = model.onlineSubs { picked = list.first { $0.id == fileId } }
        pickOnlineSubtitle(fileId, result: picked)
    }

    /// Télécharge le sous-titre (gardé en cache), l'affiche, puis le cale tout seul (vitesse, puis décalage).
    func pickOnlineSubtitle(_ fileId: Int, result picked: SubtitleResult?) {
        let name = picked.map { "\($0.language.uppercased()) · \($0.release)" } ?? "En ligne"
        let fps = picked?.fps
        let results = model.onlineSubs
        let dir = LibraryStore.shared.cacheDir.appendingPathComponent("sous-titres", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        Task {
            do {
                let cached = (try? FileManager.default.contentsOfDirectory(at: dir, includingPropertiesForKeys: nil))?
                    .first { $0.lastPathComponent.hasPrefix("\(fileId)-") }
                let url: URL
                if let cached { url = cached } else {
                    guard let client = await OpenSubtitlesAccount.shared.client() else { throw OpenSubtitlesClient.Failure.http(401) }
                    let r = try await client.download(fileId: fileId)
                    url = dir.appendingPathComponent("\(fileId)-\((r.fileName as NSString).lastPathComponent)")
                    try r.data.write(to: url)
                    OpenSubtitlesAccount.shared.note(remaining: r.remaining, resetAt: r.resetAt)
                    // bientôt plus rien : on prévient avant que ça bloque
                    if let n = r.remaining, n <= 2 { showSubNotice(OpenSubtitlesAccount.shared.remainingText ?? "") }
                }
                loadExternalSubtitle(url, title: name, subtitleFps: fps, auto: true)
                // retenu pour la série (ou le film) : l'épisode suivant aura ses sous-titres dans cette langue
                if let k = currentTitle?.mediaKey, let lang = picked?.language { OnlineSubtitlePref.set(k, lang) }
                // la liste reste ouverte, celui chargé coché : on peut en essayer un autre en un clic
                if case .results = results { model.onlineSubs = results } else { model.onlineSubs = .idle }
                model.loadedOnlineSub = fileId
            } catch {
                let account = OpenSubtitlesAccount.shared
                var text: String
                if case OpenSubtitlesClient.Failure.quota(let reset) = error {
                    account.note(remaining: 0, resetAt: reset)
                    text = (error.localizedDescription.prefix(1).uppercased() + error.localizedDescription.dropFirst())
                    if !account.connected { text += ". Avec un compte OpenSubtitles gratuit (Réglages › Lecture) : 20 par jour au lieu de 5." }
                } else {
                    if case OpenSubtitlesClient.Failure.http(401) = error { account.tokenRejected() }
                    text = "Sous-titres en ligne : téléchargement impossible (\(error.localizedDescription))"
                }
                model.onlineSubs = .message(text)
                showSubNotice(text)
            }
        }
    }
}
