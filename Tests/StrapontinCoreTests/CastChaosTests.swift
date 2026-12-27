import Combine
import XCTest
@testable import StrapontinCore

/// Des dizaines de séances automatiques contre des fausses Samsung « hostiles » (lentes, « pas maintenant » au hasard,
/// avances refusées en 500, connexions coupées, arrêts passagers au chargement) : aucun message faux, aucune séance
/// bloquée, aucune vidéo retirée pendant que la télé la lit.
@MainActor
final class CastChaosTests: XCTestCase {
    struct Outcome { var name: String; var finalPhase: String; var falseRefusal: Bool; var failures: [String]; var stuck: Bool }

    func run(index: Int, dir: URL) async throws -> (Outcome, [String]) {
        let tv = FakeSamsungTV()
        tv.hostile = true
        tv.trackDuration = 2400
        try tv.start()
        defer { tv.stop() }
        let found = Box<CastDevice>()
        await SSDPDiscoverer(target: ("127.0.0.1", tv.ssdpPort)).scan(timeout: 1.2) { found.set($0) }
        guard let device = found.value else { return (Outcome(name: "#\(index)", finalPhase: "télé introuvable", falseRefusal: false, failures: [], stuck: true), []) }
        let s = CastSession(pipeline: StubPipeline(endless: true))
        // journal de la séance (horodaté), montré seulement si la télé a vu une vidéo retirée : pour trouver la cause
        let journal = Box<[String]>()
        let t0 = Date()
        s.onNote = { line in journal.set((journal.value ?? []) + [String(format: "%7.2f ", Date().timeIntervalSince1970.truncatingRemainder(dividingBy: 1000)) + line]) }
        var phases: [CastSession.Phase] = []
        let sub = s.$phase.sink { phases.append($0) }
        defer { sub.cancel() }
        func movie(_ n: Int) throws -> CastMedia {
            let u = dir.appendingPathComponent("chaos-\(index)-\(n).mkv")
            if !FileManager.default.fileExists(atPath: u.path) { try Data(repeating: 0x42, count: 3_000_000).write(to: u) }
            return CastMedia(source: .file(u), title: "Épisode \(n)",
                             format: MediaFormat(container: "matroska", videoCodec: "h264", audioCodec: index % 3 == 0 ? "dts" : "eac3", duration: 2400))
        }
        var episode = 1
        s.neighbour = { _, d in episode += d; return try? movie(episode) }
        var m = try movie(1)
        m.startAt = index % 2 == 0 ? 600 : 0
        await s.start(m, on: device)
        var rng = SystemRandomNumberGenerator()
        for _ in 0..<7 {
            try await Task.sleep(nanoseconds: UInt64.random(in: 300_000_000...1_200_000_000, using: &rng))
            switch Int.random(in: 0..<8, using: &rng) {
            case 0: await s.seek(to: Double.random(in: 0..<2300, using: &rng))
            case 1: await s.skip(30)
            case 2: await s.skip(-10)
            case 3: await s.togglePause()
            case 4: await s.setVolume(Int.random(in: -10...120, using: &rng))
            case 5: await s.step(1)
            case 6: if case .failed = s.phase { await s.retry() }
            default: await s.skip(600)
            }
        }
        // au calme : la séance doit retrouver la lecture (ou dire un problème vrai, puis repartir sur « Réessayer »)
        let end = Date().addingTimeInterval(40)
        var retried = false
        while Date() < end {
            if s.phase == .playing { break }
            if s.phase == .paused { await s.togglePause() }
            if case .failed = s.phase, !retried { retried = true; await s.retry() }
            try await Task.sleep(nanoseconds: 300_000_000)
        }
        let failures = phases.compactMap { p -> String? in if case .failed(let e) = p { return e.localizedDescription }; return nil }
        let falseRefusal = phases.contains { if case .failed(.formatRefused) = $0 { return tv.realRefusals == 0 }; return false }
        let detail = " | télé=\(tv.state) uriÀNous=\(tv.currentURI.map { u in s.plan.map { _ in u.contains("/cast/") } ?? false } ?? false) route=\(String(describing: s.plan?.route)) lue=\(s.fetched) débit=\(Int(s.throughput ?? -1)) lecteurs=\(tv.readers)"
        let out = Outcome(name: "#\(index)", finalPhase: "\(s.phase)" + detail, falseRefusal: falseRefusal, failures: failures, stuck: s.phase != .playing)
        await s.stop()
        if !tv.violations.isEmpty {
            print("CHAOS journal #\(index) :\n" + (journal.value ?? []).suffix(40).joined(separator: "\n"))
            print("CHAOS ordres #\(index) :", tv.actionLog.suffix(30).joined(separator: " "))
        }
        return (out, tv.violations)
    }

    func testDozensOfSessionsAgainstHostileSamsungs() async throws {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("chaos-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let rounds = Int(ProcessInfo.processInfo.environment["STRAPONTIN_CHAOS_ROUNDS"] ?? "") ?? 4
        var outcomes: [Outcome] = []
        var violations: [String] = []
        for r in 0..<rounds {
            // 8 séances à la fois, chacune avec sa télé
            let batch = try await withThrowingTaskGroup(of: (Outcome, [String]).self) { g in
                for i in 0..<8 { g.addTask { try await self.run(index: r * 8 + i, dir: dir) } }
                var all: [(Outcome, [String])] = []
                for try await x in g { all.append(x) }
                return all
            }
            outcomes += batch.map(\.0)
            violations += batch.flatMap(\.1)
        }
        let stuck = outcomes.filter(\.stuck)
        let falseRefusals = outcomes.filter(\.falseRefusal)
        let failureLines = outcomes.flatMap(\.failures)
        print("CHAOS séances=\(outcomes.count) bloquées=\(stuck.count) fauxRefus=\(falseRefusals.count) vidéoRetiréePendantLecture=\(violations.count) échecsDits=\(failureLines.count)")
        for f in Set(failureLines) { print("CHAOS message vu :", f) }
        for o in stuck { print("CHAOS bloquée :", o.name, o.finalPhase) }
        for v in violations { print("CHAOS retirée :", v) }
        XCTAssertEqual(falseRefusals.count, 0, "aucun « refuse cette vidéo » sans refus réel")
        XCTAssertEqual(violations, [], "aucune vidéo retirée pendant que la télé la lit")
        XCTAssertEqual(stuck.count, 0, "aucune séance bloquée")
    }
}
