import Foundation
import Vision
import CoreGraphics
import CRemux
import StrapontinCore

/// Sous-titres en image (PGS des Blu-ray, VobSub des DVD, DVB) changés en texte sur le Mac (reconnaissance de texte
/// d'Apple, sans rien envoyer en ligne), temps conservés : un SRT que la télé sait afficher.
public enum ImageSubtitleOCR {
    /// « fre » → « fr-FR » : la langue de la piste, pour une meilleure reconnaissance (accents, mots).
    static func visionLanguage(_ code: String?) -> [String] {
        switch code?.lowercased() {
        case "fre", "fra", "fr": return ["fr-FR"]
        case "eng", "en": return ["en-US"]
        case "ita", "it": return ["it-IT"]
        case "ger", "deu", "de": return ["de-DE"]
        case "spa", "es": return ["es-ES"]
        case "por", "pt": return ["pt-BR"]
        case "dut", "nld", "nl": return ["nl-NL"]
        default: return ["fr-FR", "en-US"]
        }
    }

    /// Le texte d'une image (lignes de haut en bas), ou nil si rien n'est lisible.
    static func recognize(_ gray: UnsafePointer<UInt8>, width: Int, height: Int, languages: [String]) -> String? {
        guard let provider = CGDataProvider(data: Data(bytes: gray, count: width * height) as CFData),
              let image = CGImage(width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 8, bytesPerRow: width,
                                  space: CGColorSpaceCreateDeviceGray(), bitmapInfo: CGBitmapInfo(rawValue: 0),
                                  provider: provider, decode: nil, shouldInterpolate: false, intent: .defaultIntent) else { return nil }
        let request = VNRecognizeTextRequest()
        request.recognitionLevel = .accurate
        request.usesLanguageCorrection = true
        request.recognitionLanguages = languages
        request.minimumTextHeight = 0
        try? VNImageRequestHandler(cgImage: image).perform([request])
        let lines = (request.results ?? [])
            .sorted { $0.boundingBox.midY > $1.boundingBox.midY }   // Vision : origine en bas
            .compactMap { $0.topCandidates(1).first?.string.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
        return lines.isEmpty ? nil : lines.joined(separator: "\n")
    }

    /// Change la piste `index` de `file` en SRT. `progress` (0…1) est appelé au fil de la lecture du fichier.
    public static func srt(file: URL, index: Int, language: String?,
                           progress: @escaping @Sendable (Double) -> Void = { _ in }) async throws -> Data {
        final class State: @unchecked Sendable {
            var cues: [SubtitleCue] = []
            // adresses stables pour le C (lues et écrites pendant l'extraction)
            let progress = UnsafeMutablePointer<Int32>.allocate(capacity: 1)
            let cancel = UnsafeMutablePointer<Int32>.allocate(capacity: 1)
            let languages: [String]
            init(_ l: [String]) { languages = l; progress.pointee = 0; cancel.pointee = 0 }
            deinit { progress.deallocate(); cancel.deallocate() }
        }
        let st = State(visionLanguage(language))
        let path = file.path
        let ticker = Task.detached {
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 500_000_000)
                progress(Double(st.progress.pointee) / 1000)
            }
        }
        defer { ticker.cancel() }
        try await withTaskCancellationHandler {
            try await FFmpegPipeline.onThread {
                var err = [CChar](repeating: 0, count: 256)
                let opaque = Unmanaged.passUnretained(st).toOpaque()
                let r = cr_extract_bitmaps(path, Int32(index), { o, start, end, w, h, gray in
                    guard let o, let gray else { return 0 }
                    let s = Unmanaged<State>.fromOpaque(o).takeUnretainedValue()
                    if let text = ImageSubtitleOCR.recognize(gray, width: Int(w), height: Int(h), languages: s.languages) {
                        s.cues.append(SubtitleCue(start: Double(start) / 1000, end: Double(end) / 1000, text: text))
                    }
                    return 0
                }, opaque, st.progress, st.cancel, &err, Int32(err.count))
                if r != 0 { throw FFmpegPipeline.Failure(message: String(cString: err)) }
            }
        } onCancel: { st.cancel.pointee = 1 }
        progress(1)
        guard !st.cues.isEmpty else { throw FFmpegPipeline.Failure(message: "aucun texte reconnu dans ces sous-titres") }
        return Data(SRT.write(st.cues).utf8)
    }
}
