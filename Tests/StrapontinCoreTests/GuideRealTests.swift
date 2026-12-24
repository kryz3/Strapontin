import XCTest
@testable import StrapontinCore

final class GuideRealTests: XCTestCase {
    /// Chaînes réelles (hors dépôt) contre le guide public, si fournis.
    func testRealCoverageIfPresent() throws {
        let env = ProcessInfo.processInfo.environment
        guard let n = env["STRAPONTIN_NOMS"], let x = env["STRAPONTIN_GUIDE"] else { throw XCTSkip("pas d'échantillon") }
        let names = try String(contentsOfFile: n, encoding: .utf8).split(separator: "\n").map(String.init)
        let g = ProgramGuide.parse(try Data(contentsOf: URL(fileURLWithPath: x)))
        let hits = names.filter { let r = g.nowNext(id: nil, name: $0); return r.now != nil || r.next != nil }
        let distinct = Set(hits.map(ProgramGuide.normalizedName))
        print("ESSAI guide public : \(g.programs.count) chaînes ; \(hits.count)/\(names.count) entrées françaises couvertes ; \(distinct.count) chaînes distinctes : \(distinct.sorted().joined(separator: " "))")
    }
}
