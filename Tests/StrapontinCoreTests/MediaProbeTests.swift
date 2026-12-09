import XCTest
@testable import StrapontinCore

final class MediaProbeTests: XCTestCase {
    /// Élément EBML : identifiant + taille sur 1 octet (ou 8 si `long`) + contenu.
    private func el(_ id: [UInt8], _ body: [UInt8]) -> [UInt8] {
        precondition(body.count < 127)
        return id + [0x80 | UInt8(body.count)] + body
    }
    private func elLong(_ id: [UInt8], _ body: [UInt8]) -> [UInt8] {
        var size = [UInt8](repeating: 0, count: 8); size[0] = 0x01
        var n = body.count
        for i in stride(from: 7, to: 0, by: -1) { size[i] = UInt8(n & 0xFF); n >>= 8 }
        return id + size + body
    }
    private func track(type: UInt8, lang: String?, name: String? = nil) -> [UInt8] {
        var b = el([0x83], [type])
        if let lang { b += el([0x22, 0xB5, 0x9C], Array(lang.utf8)) }
        if let name { b += el([0x53, 0x6E], Array(name.utf8)) }
        return el([0xAE], b)
    }
    private func mkv(_ tracks: [[UInt8]], cut: Int? = nil) -> Data {
        let header = el([0x1A, 0x45, 0xDF, 0xA3], el([0x42, 0x82], Array("matroska".utf8)))
        let info = el([0x15, 0x49, 0xA9, 0x66], [0x2A, 0xD7, 0xB1, 0x83, 0x0F, 0x42, 0x40])
        let tr = elLong([0x16, 0x54, 0xAE, 0x6B], tracks.flatMap { $0 })
        let cluster = elLong([0x1F, 0x43, 0xB6, 0x75], [UInt8](repeating: 0, count: 64))
        // segment de taille inconnue, comme beaucoup d'encodeurs
        let all = header + [0x18, 0x53, 0x80, 0x67, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF] + info + tr + cluster
        return Data(all.prefix(cut ?? all.count))
    }

    func testMatroskaTracks() {
        let d = mkv([track(type: 1, lang: nil), track(type: 2, lang: "fre", name: "VFF"), track(type: 2, lang: nil),
                     track(type: 17, lang: "fre", name: "Français forcés"), track(type: 17, lang: "eng")])
        guard case .tracks(let m) = MediaProbe.read(d) else { return XCTFail() }
        XCTAssertEqual(m.audio.map(\.language), ["fre", "eng"])   // sans langue : anglais, par défaut en Matroska
        XCTAssertEqual(m.subtitles.map(\.forced), [true, false])
        XCTAssertEqual(m.summary, "Son : français, anglais · Sous-titres : français (forcés), anglais")
        XCTAssertEqual(m.has("fr").audio, true)
        XCTAssertEqual(m.has("fr").subtitles, false)   // forcés seulement
    }

    func testEnglishOnly() {
        guard case .tracks(let m) = MediaProbe.read(mkv([track(type: 1, lang: nil), track(type: 2, lang: "eng")])) else { return XCTFail() }
        XCTAssertEqual(m.summary, "Son : anglais · Sous-titres : aucun")
        XCTAssertFalse(m.has("fre").audio || m.has("fre").subtitles)
    }

    func testTruncatedNeedsMore() {
        let full = mkv([track(type: 2, lang: "eng")])
        XCTAssertEqual(MediaProbe.read(full.prefix(40)), .needMore)
        XCTAssertEqual(MediaProbe.read(Data(count: 4096)), .needMore)   // fichier pas encore écrit
        XCTAssertEqual(MediaProbe.read(Data("hello world, not a video".utf8)), .unsupported)
    }

    func testHasStartUsesPieces() {
        // 2 fichiers de 300 octets, morceaux de 100 : le 2e commence au morceau 3
        let files = [TorrentContent.File(name: "a/Notes.txt", length: 300, done: 300),
                     TorrentContent.File(name: "a/S01E01.mkv", length: 300, done: 100)]
        let c = TorrentContent(files: files, pieces: Data([0b1111_0000]), pieceSize: 100, downloadDir: "/x", sequential: true, progress: 0.6)
        XCTAssertEqual(c.firstVideo, 1)
        XCTAssertTrue(c.hasStart(of: 1, bytes: 100))
        XCTAssertFalse(c.hasStart(of: 1, bytes: 150))
    }
}
