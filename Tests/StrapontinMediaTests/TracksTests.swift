import XCTest
import StrapontinCore
@testable import StrapontinMedia

/// La télécommande : pistes lues dans le fichier, sous-titres intégrés envoyables à la télé en SRT.
final class TracksTests: XCTestCase {
    func fixture() throws -> URL {
        guard let ff = ConversionTests.ffmpeg else { throw XCTSkip("ffmpeg absent") }
        let dir = ConversionTests.dir
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let srt = dir.appendingPathComponent("st.srt"), ass = dir.appendingPathComponent("st.ass")
        try "1\n00:00:01,000 --> 00:00:03,000\nBonjour à tous\n\n2\n00:00:05,500 --> 00:00:07,000\nDeuxième réplique\n".write(to: srt, atomically: true, encoding: .utf8)
        try ConversionTests.run(ff, ["-loglevel", "error", "-y", "-i", srt.path, ass.path])
        let url = dir.appendingPathComponent("pistes.mkv")
        try? FileManager.default.removeItem(at: url)
        try ConversionTests.run(ff, ["-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25",
                                     "-f", "lavfi", "-i", "sine=frequency=440", "-f", "lavfi", "-i", "sine=frequency=880",
                                     "-i", srt.path, "-i", ass.path, "-t", "10",
                                     "-map", "0", "-map", "1", "-map", "2", "-map", "3", "-map", "4",
                                     "-c:v", "libx264", "-c:a:0", "aac", "-c:a:1", "ac3", "-ac:a:1", "6", "-c:s:0", "srt", "-c:s:1", "ass",
                                     "-metadata:s:a:0", "language=fre", "-metadata:s:a:1", "language=eng",
                                     "-metadata:s:s:0", "language=fre", "-metadata:s:s:1", "language=eng", url.path])
        return url
    }

    func testTracksAreListed() async throws {
        let t = try await FFmpegPipeline().tracks(.file(try fixture()))
        XCTAssertEqual(t.filter { $0.kind == .audio }.map(\.codec), ["aac", "ac3"])
        XCTAssertEqual(t.filter { $0.kind == .audio }.map(\.language), ["fre", "eng"])
        XCTAssertEqual(t.filter { $0.kind == .subtitle }.map(\.codec), ["subrip", "ass"])
        XCTAssertTrue(t.filter { $0.kind == .subtitle }.allSatisfy(\.isText))
        XCTAssertEqual(t.first { $0.kind == .audio && $0.codec == "ac3" }?.channels, 6)
    }

    func testEmbeddedSubtitlesBecomeSRT() async throws {
        let f = try fixture()
        let p = FFmpegPipeline()
        let subs = try await p.tracks(.file(f)).filter { $0.kind == .subtitle }
        for s in subs {
            let text = String(decoding: try await p.subtitleSRT(.file(f), index: s.index), as: UTF8.self)
            XCTAssertTrue(text.contains("Bonjour à tous"), "\(s.codec): \(text.debugDescription)")
            XCTAssertTrue(text.contains("00:00:01,000 --> 00:00:03,000"), "\(s.codec): \(text)")
            XCTAssertTrue(text.contains("00:00:05,500"), "\(s.codec): \(text)")
            XCTAssertFalse(text.contains("{\\"), "balises ASS restées : \(text)")
        }
        let shifted = String(decoding: SRT.shift(try await p.subtitleSRT(.file(f), index: subs[0].index), by: 1.5), as: UTF8.self)
        XCTAssertTrue(shifted.contains("00:00:02,500 --> 00:00:04,500"), shifted)
    }
}
