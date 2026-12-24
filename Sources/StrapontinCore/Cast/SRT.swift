import Foundation

extension SRT {
    /// Décale tous les temps de `delta` secondes (sans passer sous 0), en gardant l'encodage lisible (UTF-8).
    public static func shift(_ data: Data, by delta: Double) -> Data {
        guard let text = decode(data) else { return data }
        let cues = parse(text)
        guard !cues.isEmpty else { return data }
        return Data(write(retime(cues, offset: delta, ratio: 1)).utf8)
    }
}
