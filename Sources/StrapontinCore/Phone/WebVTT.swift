import Foundation

/// Sous-titres au format des navigateurs (WebVTT), à partir de répliques SRT déjà recalées.
public enum WebVTT {
    public static func write(_ cues: [SubtitleCue]) -> String {
        var out = "WEBVTT\n\n"
        for c in cues where c.end > 0 {
            // une ligne vide couperait la réplique ; « --> » dans le texte casserait le format
            let text = c.text.replacingOccurrences(of: "\r", with: "")
                .split(separator: "\n", omittingEmptySubsequences: true).joined(separator: "\n")
                .replacingOccurrences(of: "-->", with: "->")
            guard !text.isEmpty else { continue }
            out += "\(time(max(0, c.start))) --> \(time(max(0, c.end)))\n\(text)\n\n"
        }
        return out
    }

    /// 01:02:03.456
    static func time(_ t: Double) -> String {
        let ms = Int((t * 1000).rounded())
        return String(format: "%02d:%02d:%02d.%03d", ms / 3_600_000, ms / 60_000 % 60, ms / 1000 % 60, ms % 1000)
    }
}
