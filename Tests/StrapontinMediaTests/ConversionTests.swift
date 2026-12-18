import XCTest
import StrapontinCore
@testable import StrapontinMedia

/// Recoupage pour la télé, sur de vrais fichiers fabriqués par ffmpeg (si ffmpeg est installé ; sinon ignoré).
final class ConversionTests: XCTestCase {
    static let ffmpeg = ["/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg"].first { FileManager.default.isExecutableFile(atPath: $0) }
    static let ffprobe = ["/opt/homebrew/bin/ffprobe", "/usr/local/bin/ffprobe"].first { FileManager.default.isExecutableFile(atPath: $0) }
    static var dir: URL = FileManager.default.temporaryDirectory.appendingPathComponent("strapontin-cast-tests", isDirectory: true)

    @discardableResult
    static func run(_ exe: String, _ args: [String]) throws -> String {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: exe)
        p.arguments = args
        let out = Pipe()
        p.standardOutput = out
        p.standardError = Pipe()
        try p.run()
        let d = out.fileHandleForReading.readDataToEndOfFile()
        p.waitUntilExit()
        return String(decoding: d, as: UTF8.self)
    }

    /// Une vidéo H.264 de 20 s avec un son DTS : ce que les Samsung ne lisent pas.
    func fixture(_ name: String, audio: String, video: [String] = ["-c:v", "libx264", "-g", "50", "-pix_fmt", "yuv420p"]) throws -> URL {
        guard let ff = Self.ffmpeg else { throw XCTSkip("ffmpeg absent") }
        try FileManager.default.createDirectory(at: Self.dir, withIntermediateDirectories: true)
        let url = Self.dir.appendingPathComponent(name)
        if !FileManager.default.fileExists(atPath: url.path) {
            try Self.run(ff, ["-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=25",
                              "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-ac", "6", "-t", "20",
                              ] + video + ["-c:a", audio, "-strict", "-2", url.path])
        }
        return url
    }

    func codecs(_ file: URL) throws -> [String] {
        guard let fp = Self.ffprobe else { throw XCTSkip("ffprobe absent") }
        return try Self.run(fp, ["-v", "error", "-show_entries", "stream=codec_name", "-of", "csv=p=0", file.path])
            .split(separator: "\n").map(String.init).reduce(into: [String]()) { if !$0.contains($1) { $0.append($1) } }
    }

    func duration(_ file: URL) throws -> Double {
        guard let fp = Self.ffprobe else { throw XCTSkip("ffprobe absent") }
        return Double(try Self.run(fp, ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", file.path])
            .trimmingCharacters(in: .whitespacesAndNewlines)) ?? 0
    }

    final class Collect: StreamSink, @unchecked Sendable {
        var data = Data()
        let lock = NSLock()
        func write(_ d: Data) async throws { lock.lock(); data.append(d); lock.unlock() }
    }

    func testProbeReadsContainerAndCodecs() async throws {
        let f = try fixture("dts.mkv", audio: "dca")
        let m = try await FFmpegPipeline().probe(.file(f), audioIndex: nil)
        XCTAssertEqual(m.container, "matroska")
        XCTAssertEqual(m.videoCodec, "h264")
        XCTAssertEqual(m.audioCodec, "dts")
        XCTAssertEqual(m.duration ?? 0, 20, accuracy: 0.5)
        // et le planificateur choisit : vidéo recopiée, son converti en AC3, pour une Samsung
        var media = CastMedia(source: .file(f), title: "Essai")
        media.format = m
        let plan = try CastPlanner.plan(media, for: .samsung(year: 2020)).get()
        XCTAssertEqual(plan.route, .convert(audio: .toAC3, video: .copy))
        XCTAssertEqual(plan.reason, "son DTS converti en AC3")
    }

    func testDTSBecomesAC3InMPEGTSWithVideoCopied() async throws {
        let f = try fixture("dts.mkv", audio: "dca")
        let sink = Collect()
        try await FFmpegPipeline().convert(.file(f), start: 0, audio: .toAC3, video: .copy, audioIndex: nil, into: sink)
        let out = Self.dir.appendingPathComponent("out-ac3.ts")
        try sink.data.write(to: out)
        XCTAssertEqual(sink.data.first, 0x47, "MPEG-TS")
        XCTAssertEqual(try codecs(out), ["h264", "ac3"])
        XCTAssertEqual(try duration(out), 20, accuracy: 1)
    }

    func testStartingLaterGivesTheRestFromZero() async throws {
        let f = try fixture("ac3.mkv", audio: "ac3")
        let sink = Collect()
        try await FFmpegPipeline().convert(.file(f), start: 12, audio: .copy, video: .copy, audioIndex: nil, into: sink)
        let out = Self.dir.appendingPathComponent("out-12.ts")
        try sink.data.write(to: out)
        XCTAssertEqual(try codecs(out), ["h264", "ac3"])
        // départ à l'image clé qui précède 12 s (toutes les 2 s) : il reste ~8 s
        XCTAssertEqual(try duration(out), 8, accuracy: 1.5)
    }

    /// Une image que la télé ne lit pas (ici MPEG-4 Part 2, comme un vieux XviD) : réencodée en H.264 par la puce du Mac.
    func testUnreadableImageIsReencodedToH264() async throws {
        let f = try fixture("mpeg4.mkv", audio: "ac3", video: ["-c:v", "mpeg4", "-q:v", "5"])
        let sink = Collect()
        let t0 = Date()
        try await FFmpegPipeline().convert(.file(f), start: 0, audio: .copy, video: .toH264, audioIndex: nil, into: sink)
        let out = Self.dir.appendingPathComponent("out-h264.ts")
        try sink.data.write(to: out)
        XCTAssertEqual(try codecs(out), ["h264", "ac3"])
        XCTAssertEqual(try duration(out), 20, accuracy: 1.5)
        XCTAssertLessThan(Date().timeIntervalSince(t0), 20, "plus vite que le temps réel")
        // et ça se décode sans erreur
        guard let ff = Self.ffmpeg else { return }
        let errors = try Self.run(ff, ["-v", "error", "-i", out.path, "-f", "null", "-"])
        XCTAssertEqual(errors.trimmingCharacters(in: .whitespacesAndNewlines), "")
    }

    func testTVHangingUpStopsTheConversion() async throws {
        let f = try fixture("dts.mkv", audio: "dca")
        final class HangUp: StreamSink, @unchecked Sendable {
            var n = 0
            struct Gone: Error {}
            func write(_ d: Data) async throws { n += 1; if n > 3 { throw Gone() } }
        }
        let t0 = Date()
        try await FFmpegPipeline().convert(.file(f), start: 0, audio: .toAC3, video: .copy, audioIndex: nil, into: HangUp())
        XCTAssertLessThan(Date().timeIntervalSince(t0), 2)
    }
}
