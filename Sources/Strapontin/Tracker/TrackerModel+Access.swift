import Foundation
import StrapontinCore

/// Fiabilité des sources : passe-Cloudflare (navigateur intégré, FlareSolverr), DNS de secours, mises de côté,
/// définitions mises à jour toutes seules. Chaque état se voit sur la ligne de la source et dans les bandeaux.
@MainActor
extension TrackerModel {
    /// Branche le passe-Cloudflare (FlareSolverr d'abord s'il est réglé, puis le navigateur intégré) et les nouvelles
    /// du DNS de secours. Rappelé quand l'adresse de FlareSolverr change.
    func configureAccess() {
        var solvers: [ChallengeSolver] = []
        if let f = FlareSolverr(address: flareSolverrAddress) { solvers.append(f) }
        solvers.append(WebSolver.shared)
        SiteAccess.solver = ChainedSolver(solvers) { problem in
            Task { @MainActor in
                let m = TrackerModel.shared
                if m.flareSolverrProblem != problem { m.flareSolverrProblem = problem }
            }
        }
        if FlareSolverr(address: flareSolverrAddress) == nil { flareSolverrProblem = nil }
        SiteAccess.onSolved = { host in
            Task { @MainActor in TrackerModel.shared.browserHosts.insert(host) }
        }
        if EssaiHarness.enabled, let b = ProcessInfo.processInfo.environment["STRAPONTIN_ESSAI_DNS_BLOQUE"] {
            SecureDNS.simulatedBlocked = Set(b.split(separator: ",").map(String.init))
        }
                SecureDNS.onUsed = { host, by in
            Task { @MainActor in TrackerModel.shared.dnsHosts[host] = by }
        }
    }

    /// Mises de côté et retours, revérification des sources en pause, définitions de la semaine.
    func startReliability() {
        // les sites de la liste écartés pour Cloudflare passent maintenant par le navigateur intégré : on les revérifie
        if !d.bool(forKey: "screenedWithBrowser") {
            forgetUnsupported { $0.contains("Cloudflare") || $0.contains("anti-robot") }
            d.set(true, forKey: "screenedWithBrowser")
        }
        Task {
            await health.observe { event in
                Task { @MainActor in TrackerModel.shared.handle(event) }
            }
        }
        recheckLoop?.cancel()
        recheckLoop = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 20_000_000_000)
            await self?.refreshDefinitions(force: false)
            while !Task.isCancelled {
                await self?.recheckSidelined()
                try? await Task.sleep(nanoseconds: 120_000_000_000)
            }
        }
    }

    private func handle(_ e: SourceHealth.Event) {
        switch e {
        case .sidelined(let id, let until, let reason):
            sidelined[id] = (until, reason)
        case .recovered(let id):
            sidelined[id] = nil
            if let name = indexers.first(where: { $0.id == id })?.name { notify("✓ \(name) répond de nouveau : elle est remise dans les recherches.") }
        }
    }

    func notify(_ text: String) {
        notices.removeAll { $0 == text }
        notices.append(text)
        Task {
            try? await Task.sleep(nanoseconds: 30_000_000_000)
            notices.removeAll { $0 == text }
        }
    }

    /// Une source en pause dont l'heure est passée : une recherche d'essai, sans attendre la prochaine recherche.
    func recheckSidelined() async {
        for (id, s) in sidelined where s.until <= Date() {
            guard let ix = indexers.first(where: { $0.id == id }), isReady(ix), let src = makeSource(ix) else {
                sidelined[id] = nil; continue
            }
            do {
                _ = try await src.search(ix.kind == .site ? Self.trialTitle : "", categories: [], limit: 5, offset: 0)
                await health.succeeded(id)
            } catch {
                await health.failed(id, reason: error.localizedDescription)
            }
        }
        // l'heure de retour affichée suit l'état réel
        let live = await health.sidelined()
        for id in sidelined.keys where live[id] == nil && sidelined[id]!.until > Date() { sidelined[id] = nil }
    }

    /// « Réessayer maintenant » sur une source mise de côté.
    func retryNow(_ id: String) {
        Task {
            await health.reset(id)
            sidelined[id] = nil
            if let ix = indexers.first(where: { $0.id == id }) { _ = await trial(ix) }
        }
    }

    /// Après une recherche : ce que disent les échecs (définition à mettre à jour, site qui a déménagé).
    func react(to failed: [(id: String, error: Error)]) async {
        for (id, error) in failed {
            guard let ix = indexers.first(where: { $0.id == id }) else { continue }
            if let e = error as? SiteIndexerError, case .needsHuman = e { continue }
            if error is IndexerPool.Sidelined { continue }
            // au plus une vérification toutes les 6 h par source
            if let last = definitionChecks[id], -last.timeIntervalSinceNow < 6 * 3600 { continue }
            definitionChecks[id] = Date()
            switch ix.kind {
            case .site: await refreshDefinition(of: ix)
            case .torznab: await checkMove(of: ix, error: error)
            }
        }
    }

    // MARK: définitions

    /// Une fois par semaine (ou `force`), chaque site reprend la dernière définition de Prowlarr : un site qui change de
    /// domaine se répare tout seul, comme dans Prowlarr.
    func refreshDefinitions(force: Bool) async {
        let last = d.object(forKey: "definitionsRefreshed") as? Date ?? .distantPast
        guard force || -last.timeIntervalSinceNow > 7 * 86400 else { return }
        for ix in indexers where ix.kind == .site && ix.definitionId?.isEmpty == false { await refreshDefinition(of: ix) }
        d.set(Date(), forKey: "definitionsRefreshed")
    }

    /// Recharge la définition d'un site ; si elle a changé, la garde et dit quoi (nouvelles adresses).
    @discardableResult
    func refreshDefinition(of ix: IndexerConfig) async -> Bool {
        guard let name = ix.definitionId, !name.isEmpty, let old = siteDefinition(ix),
              let (yaml, def) = try? await SiteDefinition.fetch(name), yaml != ix.definition,
              let i = indexers.firstIndex(where: { $0.id == ix.id }) else { return false }
        indexers[i].definition = yaml
        let added = def.links.filter { !old.links.contains($0) }.compactMap { URL(string: $0)?.host }
        let f = DateFormatter(); f.locale = Locale(identifier: "fr_FR"); f.dateFormat = "d MMMM"
        let what = added.isEmpty ? "" : " : nouvelles adresses " + added.joined(separator: ", ")
        definitionNotes[ix.id] = "Définition mise à jour le \(f.string(from: Date()))\(what)"
        notify("Définition de \(ix.name) mise à jour depuis Prowlarr\(what).")
        return true
    }

    /// Source Torznab injoignable : la définition Prowlarr du même site a-t-elle une autre adresse ? Si oui, on la propose.
    func checkMove(of ix: IndexerConfig, error: Error) async {
        guard let url = URL(string: ix.endpoint), let host = url.host else { return }
        let labels = host.split(separator: ".").map(String.init)
        guard labels.count >= 2 else { return }
        let site = labels[labels.count - 2]
        let domain = labels.suffix(2).joined(separator: ".")
        for id in [site, site + "-api"] {
            guard let def = try? await SiteDefinition.fetch(id).definition else { continue }
            let hosts = def.links.compactMap { URL(string: $0)?.host }
            // la définition est bien celle de ce site (son ancien domaine y est, ou son nom), et propose un autre domaine
            guard let other = hosts.first(where: { !$0.hasSuffix(domain) }) else { return }
            torznabMoves[ix.id] = other
            return
        }
    }

    /// « Utiliser cette adresse » : l'API garde son chemin, sur le nouveau domaine.
    func applyMove(_ id: String) {
        guard let newHost = torznabMoves[id], let i = indexers.firstIndex(where: { $0.id == id }),
              var c = URLComponents(string: indexers[i].endpoint) else { return }
        c.host = newHost
        if let s = c.string { indexers[i].endpoint = s; indexers[i].fromBuild = false }
        torznabMoves[id] = nil
    }

    // MARK: ce qu'on affiche par source

    /// Les hôtes d'une source (son adresse, ou celles de sa définition).
    func hosts(of ix: IndexerConfig) -> [String] {
        var out: [String] = []
        if let h = URL(string: ix.endpoint.contains("://") ? ix.endpoint : "https://" + ix.endpoint)?.host, !ix.endpoint.isEmpty { out.append(h) }
        if ix.kind == .site, let def = siteDefinition(ix) { out += def.links.compactMap { URL(string: $0)?.host } }
        return out
    }

    /// Hôte de la source qui attend une case « Je suis humain », s'il y en a un.
    func humanHost(of ix: IndexerConfig, waiting: Set<String>) -> String? { hosts(of: ix).first { waiting.contains($0) } }
}
