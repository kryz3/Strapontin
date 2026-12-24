import XCTest
@testable import StrapontinCore

/// Programmes d'En direct quel que soit le fournisseur : rapprochement par nom quand les tvg-id ne correspondent pas.
final class GuideNameTests: XCTestCase {
    func testNamesAreNormalized() {
        for raw in ["TF1", "TF1 HD", "FR| TF1", "FR: TF1 FHD", "|FR| TF1 ᴴᴰ", "[FR] TF1 (1080p)", "tf1 hevc"] {
            XCTAssertEqual(ProgramGuide.normalizedName(raw), "tf1", raw)
        }
        XCTAssertEqual(ProgramGuide.normalizedName("FR| France 2 HD"), ProgramGuide.normalizedName("France 2"))
        XCTAssertEqual(ProgramGuide.normalizedName("Canal+ HD"), ProgramGuide.normalizedName("Canal+"))
        XCTAssertNotEqual(ProgramGuide.normalizedName("Canal+ Sport"), ProgramGuide.normalizedName("Canal+"))
        XCTAssertEqual(ProgramGuide.normalizedName("FR| La Chaîne l'Équipe"), ProgramGuide.normalizedName("La chaine l’Équipe"))
        XCTAssertEqual(ProgramGuide.normalizedName("FR| franceinfo HD"), ProgramGuide.normalizedName("franceinfo:"))
    }

    func testProgramsFoundByNameWhenIdsDiffer() {
        let f = DateFormatter(); f.locale = Locale(identifier: "en_US_POSIX"); f.dateFormat = "yyyyMMddHHmmss Z"
        let now = Date()
        let xml = """
        <tv><channel id="TF1.fr"><display-name>TF1</display-name></channel>
        <channel id="France2.fr"><display-name>France 2</display-name></channel>
        <programme channel="TF1.fr" start="\(f.string(from: now - 600))" stop="\(f.string(from: now + 600))"><title>Le journal</title></programme>
        <programme channel="France2.fr" start="\(f.string(from: now - 600))" stop="\(f.string(from: now + 600))"><title>Météo</title></programme>
        </tv>
        """
        let g = ProgramGuide.parse(Data(xml.utf8))
        XCTAssertEqual(g.nowNext(id: "tf1.provider.xyz", name: "FR| TF1 FHD").now?.title, "Le journal")
        XCTAssertEqual(g.nowNext(id: nil, name: "France 2 HD").now?.title, "Météo")
        XCTAssertEqual(g.nowNext(id: "TF1.fr", name: "autre").now?.title, "Le journal")
        XCTAssertNil(g.nowNext(id: nil, name: "M6").now)
        XCTAssertEqual(g.coverage([(id: nil, name: "TF1 HD"), (id: nil, name: "M6")]), 0.5)
        let merged = ProgramGuide().merged(with: g)
        XCTAssertEqual(merged.nowNext(id: nil, name: "TF1").now?.title, "Le journal")
    }
}
