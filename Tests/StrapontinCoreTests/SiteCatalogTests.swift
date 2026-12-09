import XCTest
@testable import StrapontinCore

final class SiteCatalogTests: XCTestCase {
    func testHeaderReadsTopLevelKeysOnly() {
        let y = """
        ---
        id: exemple-site
        name: Exemple
        description: "Un site \\"public\\" de films" # commentaire
        type: public
        language: fr-FR
        links:
          - https://exemple.test/
        settings:
          - name: type
            type: text
        """
        let e = SiteCatalog.header(id: "fichier", yaml: y)
        XCTAssertEqual(e, .init(id: "exemple-site", name: "Exemple", description: "Un site \"public\" de films", language: "fr-FR", type: "public"))
        XCTAssertNil(SiteCatalog.header(id: "x", yaml: "links:\n  - a"))
    }

    func testSortAndFilter() {
        let l = [SiteCatalog.Entry(id: "b", name: "Bravo", description: "Séries", language: "en-US", type: "public"),
                 .init(id: "z", name: "Zoulou", description: "Films", language: "fr-FR", type: "public"),
                 .init(id: "a", name: "alpha", description: "Animés", language: "en-US", type: "public")]
        XCTAssertEqual(SiteCatalog.sort(l, preferredLanguage: "fr").map(\.id), ["z", "a", "b"])
        XCTAssertEqual(SiteCatalog.filter(l, "series").map(\.id), ["b"])
        XCTAssertEqual(SiteCatalog.filter(l, "FR-fr").map(\.id), ["z"])
    }
}
