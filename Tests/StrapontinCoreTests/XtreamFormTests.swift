import XCTest
@testable import StrapontinCore

/// Le formulaire « Compte » IPTV : un retour à la ligne collé ne grise plus « Enregistrer », et ce qui manque est dit.
final class XtreamFormTests: XCTestCase {
    func testPastedNewlineIsIgnored() throws {
        let r = try XtreamForm.source(server: "http://exemple:8080\n", username: "moi\n", password: " secret ").get()
        XCTAssertEqual(r, "http://exemple:8080/get.php?username=moi&password=secret&type=m3u_plus&output=ts")
    }

    func testWhatIsMissingIsSaid() {
        XCTAssertEqual(XtreamForm.source(server: "exemple:8080", username: "", password: "").map { _ in "" },
                       .failure(.missing(["l'identifiant", "le mot de passe"])))
        XCTAssertEqual(XtreamForm.Problem.missing(["l'identifiant", "le mot de passe"]).text, "Il manque l'identifiant et le mot de passe.")
        XCTAssertEqual(XtreamForm.Problem.missing(["l'adresse du serveur", "l'identifiant", "le mot de passe"]).text,
                       "Il manque l'adresse du serveur, l'identifiant et le mot de passe.")
        XCTAssertEqual(XtreamForm.source(server: "http://", username: "a", password: "b").map { _ in "" }, .failure(.badServer))
    }

    /// 24/12 : pj, « c'est quand il y a un "." dans le champ Serveur que ça grise ».
    func testDottedServersAreAccepted() throws {
        for (server, base) in [("tv.exemple.com", "http://tv.exemple.com"), ("http://tv.exemple.com:8080", "http://tv.exemple.com:8080"),
                               ("https://a.b.c.exemple.net:2095/", "https://a.b.c.exemple.net:2095"), ("192.168.1.20:8000", "http://192.168.1.20:8000"),
                               ("http://10.0.0.5", "http://10.0.0.5"), ("tv.exemple.com:8080\n", "http://tv.exemple.com:8080"),
                               ("\u{00A0}tv.exemple.com\u{00A0}", "http://tv.exemple.com")] {
            let r = try XtreamForm.source(server: server, username: "moi", password: "p.a.s.s").get()
            XCTAssertEqual(r, base + "/get.php?username=moi&password=p.a.s.s&type=m3u_plus&output=ts", server)
        }
    }

    func testFullAddressPastedInServerIsSplit() throws {
        let x = try XCTUnwrap(XtreamForm.split("http://exemple:8080/get.php?username=moi&password=secret&type=m3u_plus\n"))
        XCTAssertEqual(x.server, "http://exemple:8080")
        XCTAssertEqual(x.username, "moi")
        XCTAssertEqual(x.password, "secret")
        XCTAssertNil(XtreamForm.split("http://exemple:8080"))
    }
}
