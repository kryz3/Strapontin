import XCTest
@testable import StrapontinCore

/// Messages d'erreur : la vraie cause, en clair, avec quoi faire.
final class ErrorTextTests: XCTestCase {
    func testTransmissionErrorsAreTranslated() {
        let dir = "/Volumes/Disque/Films"
        XCTAssertEqual(DownloadProblem.transmission(code: 3, text: "No space left on device (28)", downloadDir: dir),
                       "Disque plein (/Volumes/Disque/Films) : libère de la place, puis Réessayer.")
        XCTAssertTrue(DownloadProblem.transmission(code: 3, text: "No data found! Ensure your drives are connected or use \"Set Location\".",
                                                   downloadDir: dir)!.hasPrefix("Fichiers introuvables"))
        XCTAssertTrue(DownloadProblem.transmission(code: 3, text: "Permission denied (13)", downloadDir: dir)!.hasPrefix("Pas le droit d'écrire"))
        XCTAssertTrue(DownloadProblem.transmission(code: 2, text: "Unregistered torrent", downloadDir: dir)!.contains("ne connaît plus ce torrent"))
        XCTAssertEqual(DownloadProblem.transmission(code: 2, text: "Truc", downloadDir: dir), "Le tracker refuse ce torrent : Truc")
        // un avertissement du tracker n'arrête rien
        XCTAssertNil(DownloadProblem.transmission(code: 1, text: "Tracker gave HTTP response code 0", downloadDir: dir))
        XCTAssertNil(DownloadProblem.transmission(code: 0, text: "", downloadDir: dir))
        XCTAssertTrue(DownloadProblem.qbittorrent(state: "missingFiles", savePath: dir)!.hasPrefix("Fichiers introuvables"))
        XCTAssertNil(DownloadProblem.qbittorrent(state: "downloading", savePath: dir))
        // erreur du tracker : le torrent est bien vu en erreur
        XCTAssertEqual(TransmissionClient.state(status: 4, progress: 0.2, rate: 0, error: 2), "error")
        XCTAssertNotEqual(TransmissionClient.state(status: 4, progress: 0.2, rate: 0, error: 1), "error")
    }

    func testTorznabSaysTheRealCauseWithoutTheAddress() {
        let e = TorznabError.unreachable("indexeur.test", reason: NetworkReason.describe(URLError(.cannotFindHost)))
        XCTAssertEqual(e.localizedDescription,
                       "L'indexeur indexeur.test ne répond pas : nom de domaine introuvable (le site a changé d'adresse, ou ton FAI / tes DNS le bloquent).")
        XCTAssertEqual(TorznabError.http(503).localizedDescription, "L'indexeur répond 503 (le site est en panne de son côté).")
    }

    func testHTTPCodesAndSystemErrorsInPlainWords() {
        XCTAssertEqual(TMDbError.http(404).localizedDescription, "TMDb répond 404 (page introuvable).")
        XCTAssertEqual(NetworkReason.message(URLError(.notConnectedToInternet)), "Connexion impossible : pas de connexion Internet.")
        XCTAssertEqual(NetworkReason.message(TMDbError.badKey), "Clé TMDb refusée : vérifie-la dans les réglages.")
        XCTAssertTrue(TMDbError.badKey.isLasting)
        XCTAssertTrue(TMDbError.unreachable("pas de réponse à temps").isLasting)
        XCTAssertTrue(TMDbError.http(502).isLasting)
        XCTAssertFalse(TMDbError.http(404).isLasting)
        XCTAssertFalse(TMDbError.rateLimited.isLasting)
    }
}
