import XCTest
import CoreText
import CoreGraphics
import StrapontinCore
@testable import StrapontinMedia

/// Sous-titres en image changés en texte (pour la télé) : VobSub fabriqué par ffmpeg, et un vrai fichier si fourni.
final class ImageSubtitleOCRTests: XCTestCase {
    /// Une image de sous-titre comme celles décodées (texte sombre sur fond blanc) : le texte est relu, accents compris.
    func testRecognizesRenderedSubtitleImage() throws {
        let w = 900, h = 120
        var buf = [UInt8](repeating: 255, count: w * h)
        let ctx = CGContext(data: &buf, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w,
                            space: CGColorSpaceCreateDeviceGray(), bitmapInfo: 0)!
        ctx.setFillColor(gray: 0, alpha: 1)
        let font = CTFontCreateWithName("Helvetica-Bold" as CFString, 44, nil)
        let line = CTLineCreateWithAttributedString(NSAttributedString(string: "Où est passé le général ?",
                                                    attributes: [.init(kCTFontAttributeName as String): font,
                                                                 .init(kCTForegroundColorFromContextAttributeName as String): true]))
        ctx.textPosition = CGPoint(x: 20, y: 40)
        CTLineDraw(line, ctx)
        let text = buf.withUnsafeBufferPointer { ImageSubtitleOCR.recognize($0.baseAddress!, width: w, height: h, languages: ["fr-FR"]) }
        XCTAssertEqual(text?.lowercased(), "où est passé le général ?")
    }

    /// Vrai fichier Blu-ray (hors dépôt), si fourni : temps et premières répliques.
    func testRealPGSIfPresent() async throws {
        let env = ProcessInfo.processInfo.environment
        guard let path = env["STRAPONTIN_PGS_FILE"], let idx = env["STRAPONTIN_PGS_INDEX"].flatMap(Int.init) else { throw XCTSkip("pas de fichier") }
        let t0 = Date()
        let data = try await ImageSubtitleOCR.srt(file: URL(fileURLWithPath: path), index: idx, language: env["STRAPONTIN_PGS_LANG"])
        let cues = SRT.parse(String(decoding: data, as: UTF8.self))
        print("ESSAI OCR \(cues.count) répliques en \(Int(Date().timeIntervalSince(t0))) s ; exemples :",
              cues.dropFirst(20).prefix(6).map { "[\(Int($0.start))s] \($0.text.replacingOccurrences(of: "\n", with: " / "))" })
        XCTAssertGreaterThan(cues.count, 100)
    }
}
