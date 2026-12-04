import Foundation
import StrapontinCore

/// Le son du début et de la fin d'un épisode, en mono 8 kHz, décodé par le libmpv embarqué (sortie « pcm » :
/// bien plus vite que le temps réel, rien ne sort des haut-parleurs). Aucune dépendance de plus.
enum AudioExtractor {
    /// Version du calcul : la changer refait les empreintes.
    static let version = 1

    struct Result: Codable {
        var duration: Double
        var head: Data
        var tail: Data
    }

    static func fingerprints(path: String, audioLanguages: String, cancelled: @escaping () -> Bool = { false }) -> Result? {
        // durée inconnue tant que le fichier n'est pas ouvert : on décode 10 min puis on recoupe
        guard let (first, duration) = pcm(path: path, start: 0, length: 600, languages: audioLanguages, cancelled: cancelled),
              duration >= 60 else { return nil }
        let headCount = min(first.count, Int(SeasonAudioDetector.headLength(duration: duration)) * AudioFingerprint.sampleRate)
        let from = max(0, duration - SeasonAudioDetector.tailLength(duration: duration))
        guard let (last, _) = pcm(path: path, start: from, length: nil, languages: audioLanguages, cancelled: cancelled) else { return nil }
        return Result(duration: duration,
                      head: AudioFingerprint(samples: Array(first.prefix(headCount))).data,
                      tail: AudioFingerprint(samples: last).data)
    }

    private static func pcm(path: String, start: Double, length: Double?, languages: String,
                            cancelled: () -> Bool) -> ([Float], duration: Double)? {
        let out = FileManager.default.temporaryDirectory.appendingPathComponent("lecteur-son-\(UUID().uuidString).raw")
        defer { try? FileManager.default.removeItem(at: out) }
        var options: [(String, String)] = [
            ("vid", "no"), ("ao", "pcm"), ("ao-pcm-waveheader", "no"), ("ao-pcm-file", out.path),
            ("audio-format", "s16"), ("audio-samplerate", String(AudioFingerprint.sampleRate)), ("audio-channels", "mono"),
            ("alang", languages), ("volume", "100"), ("hr-seek", "yes"), ("start", String(format: "%.3f", start)),
        ]
        if let length { options.append(("length", String(format: "%.3f", length))) }

        var duration = 0.0
        do {
            guard let mpv = HeadlessMPV(options: options) else { return nil }
            mpv.command(["loadfile", path, "replace"])
            guard mpv.wait(for: [.loaded], timeout: 30, cancelled: cancelled) == .loaded else { return nil }
            duration = mpv.get("duration").flatMap(Double.init) ?? 0
            guard mpv.wait(for: [.ended], timeout: 180, cancelled: cancelled) == .ended else { return nil }
        }   // mpv détruit ici : le fichier est complet

        guard duration > 0, let data = try? Data(contentsOf: out), data.count >= 2 else { return nil }
        let samples = data.withUnsafeBytes { raw in raw.bindMemory(to: Int16.self).map { Float(Int16(littleEndian: $0)) / 32768 } }
        return (samples, duration)
    }

    /// Énergie de la piste audio choisie, par tranches de 10 ms, pour caler les sous-titres sur les voix. Fichier sur le
    /// disque : tout le film (quelques dizaines de secondes). Flux réseau : seulement `windows` extraits de 40 s
    /// répartis sur la durée, pour ne lire qu'une petite partie du flux. Chaque morceau : (début en secondes, énergies).
    static func energies(path: String, audioTrack: Int?, userAgent: String?, duration: Double, windows: Int?,
                         progress: @escaping (Int, Int) -> Void = { _, _ in },
                         cancelled: @escaping () -> Bool = { false }) -> [(start: Double, energies: [Float])]? {
        var spans: [(start: Double, length: Double?)] = [(0, nil)]
        if let n = windows, n > 0, duration > Double(n) * 120 {
            let length = 40.0
            spans = (0..<n).map { i in
                // de 15 % à 85 % de la durée : loin des génériques, assez écartés pour mesurer un écart de vitesse
                let centre = duration * (0.15 + 0.7 * Double(i) / Double(max(1, n - 1)))
                return (max(0, centre - length / 2), length)
            }
        }
        var out: [(start: Double, energies: [Float])] = []
        for (i, span) in spans.enumerated() {
            if cancelled() { return nil }
            if spans.count > 1 { progress(i + 1, spans.count) }
            if let e = energies(path: path, start: span.start, length: span.length, audioTrack: audioTrack,
                                userAgent: userAgent, cancelled: cancelled), !e.isEmpty {
                out.append((span.start, e))
            }
        }
        return out.isEmpty ? nil : out
    }

    private static func energies(path: String, start: Double, length: Double?, audioTrack: Int?, userAgent: String?,
                                 cancelled: @escaping () -> Bool) -> [Float]? {
        let out = FileManager.default.temporaryDirectory.appendingPathComponent("strapontin-synchro-\(UUID().uuidString).raw")
        defer { try? FileManager.default.removeItem(at: out) }
        var options: [(String, String)] = [
            ("vid", "no"), ("ao", "pcm"), ("ao-pcm-waveheader", "no"), ("ao-pcm-file", out.path),
            ("audio-format", "s16"), ("audio-samplerate", String(AudioFingerprint.sampleRate)), ("audio-channels", "mono"),
            ("volume", "100"), ("aid", audioTrack.map(String.init) ?? "auto"), ("hr-seek", "yes"),
            ("start", String(format: "%.3f", start)),
        ]
        if let length { options.append(("length", String(format: "%.3f", length))) }
        if let userAgent { options.append(("user-agent", userAgent)) }
        do {
            guard let mpv = HeadlessMPV(options: options) else { return nil }
            mpv.command(["loadfile", path, "replace"])
            guard mpv.wait(for: [.loaded], timeout: 30, cancelled: cancelled) == .loaded else { return nil }
            guard mpv.wait(for: [.ended], timeout: length == nil ? 1800 : 90, cancelled: cancelled) == .ended else { return nil }
        }   // mpv détruit ici : le fichier est complet
        guard let fh = try? FileHandle(forReadingFrom: out) else { return nil }
        defer { try? fh.close() }
        let frame = AudioFingerprint.sampleRate / 100
        var result: [Float] = []
        var pending: [Int16] = []
        var previous: Float = 0
        while let chunk = try? fh.read(upToCount: 1 << 20), !chunk.isEmpty {
            if cancelled() { return nil }
            pending += chunk.withUnsafeBytes { raw in raw.bindMemory(to: Int16.self).map { Int16(littleEndian: $0) } }
            var i = 0
            while i + frame <= pending.count {
                var sum: Float = 0
                for k in i..<(i + frame) {
                    // pré-accentuation : atténue les basses (musique, explosions) au profit des voix
                    let x = Float(pending[k]), y = (x - 0.95 * previous) / 32768
                    previous = x
                    sum += y * y
                }
                result.append(sum / Float(frame))
                i += frame
            }
            pending.removeFirst(i)
        }
        return result
    }
}
