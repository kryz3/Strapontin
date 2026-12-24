import Foundation

/// Pourquoi un téléchargement est arrêté, en clair, d'après ce que dit le moteur (Transmission ou qBittorrent) :
/// disque plein, dossier disparu, droits, tracker qui refuse… avec ce qu'il faut faire.
public enum DownloadProblem {
    /// Transmission : `error` (0 rien, 1 avertissement du tracker, 2 erreur du tracker, 3 erreur locale) et `errorString`.
    public static func transmission(code: Int, text: String, downloadDir: String) -> String? {
        switch code {
        case 3: return local(text, folder: downloadDir)
        case 2: return tracker(text)
        default: return nil   // un avertissement du tracker n'arrête pas le téléchargement
        }
    }

    /// qBittorrent ne donne que l'état : « missingFiles » ou « error ».
    public static func qbittorrent(state: String, savePath: String) -> String? {
        switch state {
        case "missingFiles": return local("No data found", folder: savePath)
        case "error": return "qBittorrent a arrêté ce téléchargement : ouvre qBittorrent pour voir la raison (disque plein, dossier, droits…)."
        default: return nil
        }
    }

    static func local(_ text: String, folder: String) -> String {
        let t = text.lowercased()
        let where_ = folder.isEmpty ? "" : " (\((folder as NSString).abbreviatingWithTildeInPath))"
        if t.contains("no space") || t.contains("disk full") || t.contains("enospc") {
            return "Disque plein\(where_) : libère de la place, puis Réessayer."
        }
        if t.contains("no data found") || t.contains("no such file") || t.contains("not found") {
            return "Fichiers introuvables\(where_) : le dossier a été déplacé ou le disque externe est débranché. Rebranche-le, puis Réessayer."
        }
        if t.contains("permission denied") || t.contains("operation not permitted") || t.contains("read-only") {
            return "Pas le droit d'écrire dans le dossier de téléchargement\(where_) : choisis un autre dossier dans les réglages."
        }
        if t.contains("too many open files") { return "Trop de fichiers ouverts : redémarre Strapontin." }
        return text.isEmpty ? "Erreur du moteur de téléchargement sur ce Mac." : "Erreur sur ce Mac : \(text)"
    }

    static func tracker(_ text: String) -> String {
        let t = text.lowercased()
        if t.contains("unregistered") || t.contains("not registered") || t.contains("torrent not found") {
            return "Le tracker ne connaît plus ce torrent (retiré ou remplacé) : choisis une autre version."
        }
        if t.contains("passkey") || t.contains("not authorized") || t.contains("unauthorized") || t.contains("forbidden") {
            return "Le tracker refuse ton compte pour ce torrent (passkey ou droits) : vérifie ton compte sur le tracker."
        }
        return text.isEmpty ? "Le tracker refuse ce torrent." : "Le tracker refuse ce torrent : \(text)"
    }
}
